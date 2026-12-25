using System.Collections.Concurrent;
using ICompare.Core.Servers;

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

    /// <summary>Lists a folder again, after something in it has changed.</summary>
    /// <param name="renewed">Items of which everything is read again. Otherwise only new items are.</param>
    /// <returns>The folder as it is now, and which of the items in it are the same pairs as before. Of those that are folders, the contents are missing.</returns>
    public static (FolderNode Folder, HashSet<FolderItem> Kept) Rescan(
        FolderNode folder, FolderSource left, FolderSource right, FolderCompareOptions options, IReadOnlySet<FolderItem> renewed, CancellationToken cancellationToken)
    {
        var fresh = new FolderNode(folder.Parent, folder.LeftName, folder.RightName) { Left = folder.Left, Right = folder.Right, IsIgnored = folder.IsIgnored };
        Visit(fresh, left, right, options, options.CreateNameFilter(), cancellationToken);
        var known = folder.Children.ToLookup(child => (child is FolderNode, child.LeftName, child.RightName));
        var kept = new HashSet<FolderItem>();
        foreach (var child in fresh.Children)
        {
            if (known[(child is FolderNode, child.LeftName, child.RightName)].FirstOrDefault() is { } old && !renewed.Contains(old)) kept.Add(child);
            else if (child is FolderNode subfolder) Fill(subfolder, left, right, options, null, cancellationToken);
        }

        return (fresh, kept);
    }

    /// <summary>Reads everything below a folder.</summary>
    private static void Fill(
        FolderNode root, FolderSource left, FolderSource right, FolderCompareOptions options, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        var filter = options.CreateNameFilter();
        var visited = new ConcurrentQueue<FolderNode>();
        int found = 0;
        var queue = new WorkQueue(ThreadCount.Get(left, right, Workers), cancellationToken);
        queue.Add(() => Read(root));
        queue.Run();
        Summarize(visited, options.WantsOnlySomeFiles);

        void Read(FolderNode folder)
        {
            Visit(folder, left, right, options, filter, cancellationToken);
            visited.Enqueue(folder); // Always before its subfolders.
            foreach (var child in folder.Children)
            {
                if (child is not FolderNode subfolder) break; // Folders come first.
                queue.Add(() => Read(subfolder));
            }

            progress?.Report(Interlocked.Add(ref found, folder.Children.Count));
        }
    }

    /// <summary>Counts the statuses and adds up the sizes below every folder, from the inside out.</summary>
    /// <param name="folders">Every folder after the one that contains it.</param>
    /// <param name="dropEmpty">Leave out folders in which nothing was found.</param>
    public static void Summarize(IEnumerable<FolderNode> folders, bool dropEmpty)
    {
        foreach (var folder in folders.Reverse())
        {
            folder.ClearCounts();
            if (dropEmpty && folder.Children.Any(IsEmpty)) folder.Children = folder.Children.Where(child => !IsEmpty(child)).ToArray();
            if (folder.Problem is not null) folder.Add(folder.IsIgnored ? ItemStatus.Ignored : ItemStatus.Unreadable, 1);
            foreach (var child in folder.Children)
            {
                folder.AddSizes(child);
                if (child is FolderNode subfolder)
                {
                    for (var status = ItemStatus.Pending; status <= ItemStatus.Ignored; status++)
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

    private static void Visit(
        FolderNode folder, FolderSource left, FolderSource right, FolderCompareOptions options, NameFilter filter, CancellationToken cancellationToken)
    {
        var leftEntries = ReadEntries(folder, left, filter, cancellationToken);
        var rightEntries = ReadEntries(folder, right, filter, cancellationToken);

        // Without one of the sides, the other side's items would all look as if they existed only there.
        if (folder.Problem is not null) return;
        if (options.SkipsRightOnly)
        {
            var wanted = leftEntries.Select(entry => entry.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            rightEntries.RemoveAll(entry => !wanted.Contains(entry.Name));
        }

        var aligned = new List<FolderItem>();
        foreach (var (leftName, rightName) in options.GetAligned(folder))
        {
            int l = leftEntries.FindIndex(entry => entry.Name == leftName), r = rightEntries.FindIndex(entry => entry.Name == rightName);
            if (l < 0 || r < 0 || leftEntries[l].IsFolder != rightEntries[r].IsFolder) continue;
            aligned.Add(CreateItem(leftEntries[l], rightEntries[r]));
            leftEntries.RemoveAt(l);
            rightEntries.RemoveAt(r);
        }

        folder.Children = Pair(leftEntries, rightEntries, CreateItem);
        if (aligned.Count > 0) folder.Children = [.. folder.Children.Concat(aligned).OrderBy(item => item is not FolderNode).ThenBy(item => item.Name, Comparer<string>.Create(CompareNames))];
        if (options.Details.IsEmpty) return;

        // Only now it is known which files belong together.
        var check = options.Details.Resolve();
        folder.Children = [.. folder.Children.Where(item => item is FolderNode || check.Matches(item))];

        FolderItem CreateItem(FolderEntry? l, FolderEntry? r) => Create(folder, l, r, left, right, options, cancellationToken);
    }

    /// <summary>The wanted items in a folder of a side, sorted. If it cannot be read, the folder gets a problem.</summary>
    internal static List<FolderEntry> ReadEntries(FolderNode folder, FolderSource source, NameFilter filter, CancellationToken cancellationToken)
    {
        if (!folder.Exists(source.Side)) return [];
        try
        {
            var entries = source.List(folder, filter, cancellationToken).ToList();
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

    /// <summary>An item with the status that it has without reading any file.</summary>
    internal static FolderItem Create(
        FolderNode parent, FolderEntry? left, FolderEntry? right, FolderSource leftSource, FolderSource rightSource,
        FolderCompareOptions options, CancellationToken cancellationToken)
    {
        // Equal names share one string, because there can be millions.
        string? leftName = left?.Name, rightName = right?.Name == leftName ? leftName : right?.Name;
        bool isFolder = (left ?? right)!.Value.IsFolder;
        var item = isFolder ? new FolderNode(parent, leftName, rightName) : new FolderItem(parent, leftName, rightName);
        if (left is { } l) item.Left = l.Details;
        if (right is { } r) item.Right = r.Details;
        item.Problem = left?.Problem ?? right?.Problem;
        item.IsIgnored = parent.IsIgnored || options.Ignores(item);
        if (!isFolder) item.Status = JudgeFile(item, leftSource, rightSource, options, cancellationToken);
        return item;
    }

    /// <summary>The status of a file as far as it can be told without reading it.</summary>
    public static ItemStatus JudgeFile(FolderItem item, FolderSource left, FolderSource right, FolderCompareOptions options, CancellationToken cancellationToken)
    {
        if (item.IsIgnored) return ItemStatus.Ignored;
        if (item.Problem is not null) return ItemStatus.Unreadable;
        if (item.LeftName is null) return ItemStatus.RightOnly;
        if (item.RightName is null) return ItemStatus.LeftOnly;
        if (!item.IsLink) return options.Judge(item.Left, item.Right);

        try
        {
            // Archives use the slashes of the system that they come from.
            bool isSame = item.Left.IsLink && item.Right.IsLink
                && left.GetLinkTarget(item, cancellationToken) is { } leftTarget && right.GetLinkTarget(item, cancellationToken) is { } rightTarget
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
