using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace ICompare.Core.Folders;

/// <summary>Reads two folder trees at the same time and pairs their items by name.</summary>
internal static class FolderScanner
{
    // Mostly waits for the disk or the network, so more workers than processors pay off.
    private const int Workers = 16;

    /// <param name="progress">Receives the number of items found so far.</param>
    public static FolderNode Scan(
        FolderSource left, FolderSource right, FolderCompareOptions options, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        var root = new FolderNode(null, left.Path, right.Path) { Left = left.Details, Right = right.Details };
        Fill(root, left, right, options, progress, cancellationToken);
        if (root.Problem is { } problem) throw new IOException(problem);
        return root;
    }

    /// <summary>Reads everything below a folder.</summary>
    private static void Fill(
        FolderNode root, FolderSource left, FolderSource right, FolderCompareOptions options, IProgress<int>? progress, CancellationToken cancellationToken)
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
                    Visit(folder, left, right, options, filter);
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

    private static void Visit(FolderNode folder, FolderSource left, FolderSource right, FolderCompareOptions options, NameFilter filter)
    {
        var leftEntries = ReadEntries(folder, left, filter);
        var rightEntries = ReadEntries(folder, right, filter);

        // Without one of the sides, the other side's items would all look as if they existed only there.
        if (folder.Problem is null) folder.Children = Pair(leftEntries, rightEntries, (l, r) => Create(folder, l, r, left, right, options));
    }

    private static List<FolderEntry> ReadEntries(FolderNode folder, FolderSource source, NameFilter filter)
    {
        if (!folder.Exists(source.Side)) return [];
        try
        {
            var entries = source.List(folder, filter).ToList();
            entries.Sort((a, b) => a.IsFolder != b.IsFolder ? (a.IsFolder ? -1 : 1) : CompareNames(a.Name, b.Name));
            return entries;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            folder.Problem ??= e.Message;
            return [];
        }
    }

    /// <summary>The order of names in a folder.</summary>
    internal static int CompareNames(string a, string b)
    {
        int result = string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        return result != 0 ? result : string.CompareOrdinal(a, b);
    }

    private static FolderItem[] Pair(List<FolderEntry> left, List<FolderEntry> right, Func<FolderEntry?, FolderEntry?, FolderItem> create)
    {
        var items = new List<FolderItem>(Math.Max(left.Count, right.Count));
        int l = 0, r = 0;
        while (l < left.Count || r < right.Count)
        {
            int order = l == left.Count ? 1 : r == right.Count ? -1
                : left[l].IsFolder != right[r].IsFolder ? (left[l].IsFolder ? -1 : 1)
                : string.Compare(left[l].Name, right[r].Name, StringComparison.OrdinalIgnoreCase);
            if (order < 0) items.Add(create(left[l++], null));
            else if (order > 0) items.Add(create(null, right[r++]));
            else PairSimilar(NextGroup(left, ref l), NextGroup(right, ref r));
        }

        return [.. items];

        // Folders can be case-sensitive, and then hold several names that differ only in case.
        void PairSimilar(List<FolderEntry> lefts, List<FolderEntry> rights)
        {
            var partners = new FolderEntry?[lefts.Count];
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

                items.Add(create(lefts[i], partners[i]));
            }

            foreach (var entry in rights) items.Add(create(null, entry));
        }

        static List<FolderEntry> NextGroup(List<FolderEntry> entries, ref int index)
        {
            var group = new List<FolderEntry>(1) { entries[index++] };
            while (index < entries.Count && entries[index].IsFolder == group[0].IsFolder
                && string.Equals(entries[index].Name, group[0].Name, StringComparison.OrdinalIgnoreCase))
            {
                group.Add(entries[index++]);
            }

            return group;
        }
    }

    private static FolderItem Create(
        FolderNode parent, FolderEntry? left, FolderEntry? right, FolderSource leftSource, FolderSource rightSource, FolderCompareOptions options)
    {
        // Equal names share one string, because there can be millions.
        string? leftName = left?.Name, rightName = right?.Name == leftName ? leftName : right?.Name;
        bool isFolder = (left ?? right)!.Value.IsFolder;
        var item = isFolder ? new FolderNode(parent, leftName, rightName) : new FolderItem(parent, leftName, rightName);
        if (left is { } l) item.Left = l.Details;
        if (right is { } r) item.Right = r.Details;
        item.Problem = left?.Problem ?? right?.Problem;
        if (!isFolder) item.Status = JudgeFile(item, leftSource, rightSource, options);
        return item;
    }

    /// <summary>The status of a file as far as it can be told without reading it.</summary>
    public static ItemStatus JudgeFile(FolderItem item, FolderSource left, FolderSource right, FolderCompareOptions options)
    {
        if (item.Problem is not null) return ItemStatus.Unreadable;
        if (item.LeftName is null) return ItemStatus.RightOnly;
        if (item.RightName is null) return ItemStatus.LeftOnly;
        if (!item.IsLink) return options.Judge(item.Left, item.Right);

        try
        {
            // Archives use the slashes of the system that they come from.
            bool isSame = item.Left.IsLink && item.Right.IsLink
                && left.GetLinkTarget(item) is { } leftTarget && right.GetLinkTarget(item) is { } rightTarget
                && leftTarget.Replace('\\', '/') == rightTarget.Replace('\\', '/');
            return isSame ? ItemStatus.Same : ItemStatus.Different;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            item.Problem = e.Message;
            return ItemStatus.Unreadable;
        }
    }
}
