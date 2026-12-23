using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Runtime.ExceptionServices;

namespace ICompare.Core.Folders;

/// <summary>Reads two folder trees at the same time and pairs their items by name.</summary>
internal static class FolderScanner
{
    // Mostly waits for the disk or the network, so more workers than processors pay off.
    private const int Workers = 16;

    private static readonly EnumerationOptions EveryEntry = new() { AttributesToSkip = 0, IgnoreInaccessible = false };

    private readonly record struct Entry(string Name, FileDetails Details, bool IsFolder, string? Problem);

    /// <param name="progress">Receives the number of items found so far.</param>
    public static FolderNode Scan(
        string left, string right, FolderCompareOptions options, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        var root = new FolderNode(null, left, right);
        root.Set(CompareSide.Left, left, ReadRoot(left));
        root.Set(CompareSide.Right, right, ReadRoot(right));

        Fill(root, options, progress, cancellationToken);
        if (root.Problem is { } problem) throw new IOException(problem);
        return root;
    }

    /// <summary>Reads everything below a folder.</summary>
    public static void Fill(FolderNode root, FolderCompareOptions options, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        var filter = new NameFilter(options.Filter);
        var visited = new ConcurrentQueue<FolderNode>();
        using var open = new BlockingCollection<FolderNode>(new ConcurrentStack<FolderNode>());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        open.Add(root, CancellationToken.None);
        int remaining = 1, found = 0;

        var workers = Enumerable.Range(0, Workers).Select(_ => Task.Factory.StartNew(() =>
        {
            try
            {
                foreach (var folder in open.GetConsumingEnumerable(stop.Token))
                {
                    stop.Token.ThrowIfCancellationRequested();
                    Visit(folder, options, filter);
                    visited.Enqueue(folder); // Always before its subfolders.
                    foreach (var child in folder.Children)
                    {
                        if (child is not FolderNode subfolder) break; // Folders come first.
                        Interlocked.Increment(ref remaining);
                        open.Add(subfolder, CancellationToken.None);
                    }

                    progress?.Report(Interlocked.Add(ref found, folder.Children.Count));
                    if (Interlocked.Decrement(ref remaining) == 0) open.CompleteAdding();
                }
            }
            catch
            {
                stop.Cancel();
                throw;
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

        try
        {
            Task.WaitAll(workers, CancellationToken.None);
        }
        catch (AggregateException e)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var errors = e.Flatten().InnerExceptions;
            ExceptionDispatchInfo.Throw(errors.FirstOrDefault(error => error is not OperationCanceledException) ?? errors[0]);
        }

        Summarize(visited, filter.HasIncludes);
    }

    /// <summary>Counts the statuses below every folder, from the inside out.</summary>
    /// <param name="folders">Every folder after the one that contains it.</param>
    /// <param name="dropEmpty">Leave out folders in which nothing was found.</param>
    public static void Summarize(IEnumerable<FolderNode> folders, bool dropEmpty)
    {
        foreach (var folder in folders.Reverse())
        {
            folder.ClearCounts();
            if (dropEmpty && folder.Children.Any(IsEmpty)) folder.Children = folder.Children.Where(child => !IsEmpty(child)).ToArray();
            if (folder.Problem is not null) folder.Add(ItemStatus.Unreadable, 1);
            foreach (var child in folder.Children)
            {
                if (child is FolderNode subfolder)
                {
                    for (var status = ItemStatus.Pending; status <= ItemStatus.Unreadable; status++)
                    {
                        folder.Add(status, subfolder.GetCount(status));
                    }

                    if (subfolder.LeftName is null || subfolder.RightName is null) folder.Add(subfolder.Status, 1);
                }
                else
                {
                    folder.Add(child.Status, 1);
                }
            }
        }

        static bool IsEmpty(FolderItem item) => item is FolderNode { Children.Count: 0, Problem: null };
    }

    private static FileDetails ReadRoot(string path) =>
        Directory.Exists(path)
            ? FileDetails.From(new DirectoryInfo(path))
            : throw new DirectoryNotFoundException($"The folder '{path}' does not exist.");

    private static void Visit(FolderNode folder, FolderCompareOptions options, NameFilter filter)
    {
        var left = ReadEntries(folder, CompareSide.Left, filter);
        var right = ReadEntries(folder, CompareSide.Right, filter);

        // Without one of the sides, the other side's items would all look as if they existed only there.
        if (folder.Problem is null) folder.Children = Pair(folder, left, right, options);
    }

    private static List<Entry> ReadEntries(FolderNode folder, CompareSide side, NameFilter filter)
    {
        if (!folder.Exists(side)) return [];
        string path = folder.GetPath(side);
        try
        {
            var entries = new List<Entry>(new FileSystemEnumerable<Entry>(path, Read, EveryEntry)
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) => filter.Matches(entry.FileName, entry.IsDirectory),
            });
            entries.Sort((a, b) => a.IsFolder != b.IsFolder ? (a.IsFolder ? -1 : 1) : CompareNames(a.Name, b.Name));
            return entries;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            folder.Problem ??= e.Message;
            return [];
        }
    }

    private static Entry Read(ref FileSystemEntry entry)
    {
        string name = entry.FileName.ToString();
        try
        {
            // On Windows this is already known from the listing. Only links need a closer look.
            if (!entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                long size = entry.IsDirectory ? 0 : entry.Length;
                return new Entry(name, new FileDetails(size, entry.LastWriteTimeUtc.UtcTicks, entry.Attributes), entry.IsDirectory, null);
            }

            var details = FileDetails.From(entry.ToFileSystemInfo());

            // Never look into linked folders, because they can lead back to where the search came from.
            return new Entry(name, details, entry.IsDirectory && !details.IsLink, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new Entry(name, default, false, e.Message);
        }
    }

    private static int CompareNames(string a, string b)
    {
        int result = string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        return result != 0 ? result : string.CompareOrdinal(a, b);
    }

    private static FolderItem[] Pair(FolderNode parent, List<Entry> left, List<Entry> right, FolderCompareOptions options)
    {
        var items = new List<FolderItem>(Math.Max(left.Count, right.Count));
        int l = 0, r = 0;
        while (l < left.Count || r < right.Count)
        {
            int order = l == left.Count ? 1 : r == right.Count ? -1
                : left[l].IsFolder != right[r].IsFolder ? (left[l].IsFolder ? -1 : 1)
                : string.Compare(left[l].Name, right[r].Name, StringComparison.OrdinalIgnoreCase);
            if (order < 0) items.Add(Create(parent, left[l++], null, options));
            else if (order > 0) items.Add(Create(parent, null, right[r++], options));
            else PairSimilar(NextGroup(left, ref l), NextGroup(right, ref r));
        }

        return [.. items];

        // Folders can be case-sensitive, and then hold several names that differ only in case.
        void PairSimilar(List<Entry> lefts, List<Entry> rights)
        {
            var partners = new Entry?[lefts.Count];
            for (int i = 0; i < lefts.Count; i++)
            {
                int exact = rights.FindIndex(entry => entry.Name == lefts[i].Name);
                if (exact < 0) continue;
                partners[i] = rights[exact];
                rights.RemoveAt(exact);
            }

            for (int i = 0; i < lefts.Count; i++)
            {
                if (partners[i] is null && rights.Count > 0)
                {
                    partners[i] = rights[0];
                    rights.RemoveAt(0);
                }

                items.Add(Create(parent, lefts[i], partners[i], options));
            }

            foreach (var entry in rights) items.Add(Create(parent, null, entry, options));
        }

        static List<Entry> NextGroup(List<Entry> entries, ref int index)
        {
            var group = new List<Entry>(1) { entries[index++] };
            while (index < entries.Count && entries[index].IsFolder == group[0].IsFolder
                && string.Equals(entries[index].Name, group[0].Name, StringComparison.OrdinalIgnoreCase))
            {
                group.Add(entries[index++]);
            }

            return group;
        }
    }

    private static FolderItem Create(FolderNode parent, Entry? left, Entry? right, FolderCompareOptions options)
    {
        // Equal names share one string, because there can be millions.
        string? leftName = left?.Name, rightName = right?.Name == leftName ? leftName : right?.Name;
        bool isFolder = (left ?? right)!.Value.IsFolder;
        var item = isFolder ? new FolderNode(parent, leftName, rightName) : new FolderItem(parent, leftName, rightName);
        if (left is { } l) item.Left = l.Details;
        if (right is { } r) item.Right = r.Details;
        item.Problem = left?.Problem ?? right?.Problem;
        if (!isFolder) item.Status = JudgeFile(item, options);
        return item;
    }

    /// <summary>The status of a file as far as it can be told without reading it.</summary>
    public static ItemStatus JudgeFile(FolderItem item, FolderCompareOptions options)
    {
        if (item.Problem is not null) return ItemStatus.Unreadable;
        if (item.LeftName is null) return ItemStatus.RightOnly;
        if (item.RightName is null) return ItemStatus.LeftOnly;
        if (!item.IsLink) return options.Judge(item.Left, item.Right);

        try
        {
            bool isSame = item.Left.IsLink && item.Right.IsLink
                && new FileInfo(item.GetPath(CompareSide.Left)).LinkTarget == new FileInfo(item.GetPath(CompareSide.Right)).LinkTarget;
            return isSame ? ItemStatus.Same : ItemStatus.Different;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            item.Problem = e.Message;
            return ItemStatus.Unreadable;
        }
    }
}
