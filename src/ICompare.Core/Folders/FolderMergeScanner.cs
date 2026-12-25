using System.Collections.Concurrent;
using ICompare.Core.Merge;

namespace ICompare.Core.Folders;

/// <summary>Two versions of a folder and what both started from. The base is there twice, because every pair needs it on another side.</summary>
internal sealed record MergeSources(FolderSource Left, FolderSource BaseAsRight, FolderSource BaseAsLeft, FolderSource Right);

/// <summary>Reads three folder trees at the same time, and finds out who changed what.</summary>
internal static class FolderMergeScanner
{
    private const int Workers = 16;

    /// <param name="progress">Receives the number of items found so far.</param>
    public static FolderMergeItem Scan(MergeSources sources, FolderCompareOptions options, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        var (left, baseAsRight, baseAsLeft, right) = sources;
        var root = new FolderMergeItem(
            null, true,
            new FolderNode(null, left.Path, baseAsRight.Path) { Left = left.Details, Right = baseAsRight.Details },
            new FolderNode(null, baseAsLeft.Path, right.Path) { Left = baseAsLeft.Details, Right = right.Details });
        var filter = options.CreateNameFilter();
        int found = 0;
        var queue = new WorkQueue(Math.Min(ThreadCount.Get(left, baseAsRight, Workers), ThreadCount.Get(baseAsLeft, right, Workers)), cancellationToken);
        queue.Add(() => Read(root));
        queue.Run();
        if (root.Problem is { } problem) throw new IOException(problem);
        return root;

        void Read(FolderMergeItem folder)
        {
            Fill(folder, sources, options, filter, cancellationToken);
            foreach (var child in folder.Children)
            {
                if (!child.IsFolder) break; // Folders come first.
                queue.Add(() => Read(child));
            }

            progress?.Report(Interlocked.Add(ref found, folder.Children.Count));
        }
    }

    private static void Fill(FolderMergeItem folder, MergeSources sources, FolderCompareOptions options, NameFilter filter, CancellationToken cancellationToken)
    {
        var (left, baseAsRight, baseAsLeft, right) = sources;
        var (leftNode, rightNode) = ((FolderNode?)folder.LeftPair, (FolderNode?)folder.RightPair);
        var entries = new List<(CompareSide Side, FolderEntry Entry)>();
        Read(leftNode, left, CompareSide.Left);
        Read(leftNode, baseAsRight, CompareSide.Base);
        Read(rightNode, right, CompareSide.Right);

        // Without one of the three, everything in it would look as if it had been deleted there.
        if (folder.Problem is not null) return;

        folder.Children = [.. entries
            .GroupBy(entry => (entry.Entry.IsFolder, entry.Entry.Name), SameName.Instance)
            .SelectMany(Split)
            .Select(Create)
            .OrderBy(item => !item.IsFolder).ThenBy(item => item.Name, Comparer<string>.Create(FolderScanner.CompareNames))];

        void Read(FolderNode? node, FolderSource source, CompareSide side)
        {
            if (node is null) return;
            foreach (var entry in FolderScanner.ReadEntries(node, source, filter, cancellationToken)) entries.Add((side, entry));
        }

        FolderMergeItem Create(IEnumerable<(CompareSide Side, FolderEntry Entry)> group)
        {
            FolderEntry? l = null, b = null, r = null;
            foreach (var (side, entry) in group)
            {
                if (side == CompareSide.Left) l = entry;
                else if (side == CompareSide.Base) b = entry;
                else r = entry;
            }

            // What a version contains is always in a folder that this version has, so there is a node for it.
            var leftPair = l is null && b is null ? null : FolderScanner.Create(leftNode!, l, b, left, baseAsRight, options, cancellationToken);
            var rightPair = b is null && r is null ? null : FolderScanner.Create(rightNode!, b, r, baseAsLeft, right, options, cancellationToken);
            return new FolderMergeItem(folder, (l ?? b ?? r)!.Value.IsFolder, leftPair, rightPair);
        }
    }

    /// <summary>Folders can be case-sensitive. If a version has several names that differ only in case, only equal names belong together.</summary>
    private static IEnumerable<IEnumerable<(CompareSide Side, FolderEntry Entry)>> Split(IEnumerable<(CompareSide Side, FolderEntry Entry)> group)
    {
        var all = group.ToList();
        return all.DistinctBy(entry => entry.Side).Count() == all.Count ? [all] : all.GroupBy(entry => entry.Entry.Name, StringComparer.Ordinal);
    }

    private sealed class SameName : IEqualityComparer<(bool IsFolder, string Name)>
    {
        public static SameName Instance { get; } = new();

        public bool Equals((bool IsFolder, string Name) one, (bool IsFolder, string Name) other) =>
            one.IsFolder == other.IsFolder && string.Equals(one.Name, other.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((bool IsFolder, string Name) item) => HashCode.Combine(item.IsFolder, StringComparer.OrdinalIgnoreCase.GetHashCode(item.Name));
    }

    /// <summary>What a version did to an item, as soon as its contents have been compared with those of the base.</summary>
    private static VersionChange Judge(FolderMergeItem item, CompareSide side)
    {
        bool isInBase = item.Exists(CompareSide.Base), isInVersion = item.Exists(side);
        if (!isInBase) return isInVersion ? VersionChange.Added : VersionChange.None;
        if (!isInVersion) return VersionChange.Deleted;
        var pair = (side == CompareSide.Left ? item.LeftPair : item.RightPair)!;
        return item.IsFolder || pair.Status == ItemStatus.Same ? VersionChange.None : VersionChange.Changed;
    }

    /// <summary>Finds out who changed an item. Files that both sides have are the same only if that is known already.</summary>
    /// <param name="hasBase">False if nobody knows what the versions started from. What is the same in both was not changed then.</param>
    public static void Judge(FolderMergeItem item, bool hasBase)
    {
        if (!hasBase && item.Exists(CompareSide.Left) && item.Exists(CompareSide.Right) && (item.IsFolder || item.BothPair?.Status == ItemStatus.Same))
        {
            (item.LeftChange, item.RightChange, item.Kind) = (VersionChange.None, VersionChange.None, MergeKind.Unchanged);
            return;
        }

        (item.LeftChange, item.RightChange) = (Judge(item, CompareSide.Left), Judge(item, CompareSide.Right));
        item.Kind = (item.LeftChange, item.RightChange) switch
        {
            (VersionChange.None, VersionChange.None) => MergeKind.Unchanged,
            (_, VersionChange.None) => MergeKind.Left,
            (VersionChange.None, _) => MergeKind.Right,
            (VersionChange.Deleted, VersionChange.Deleted) => MergeKind.Both,
            _ => item.IsFolder || item.BothPair?.Status == ItemStatus.Same ? MergeKind.Both : MergeKind.Conflict,
        };
    }

    /// <summary>The two versions of an item as a pair.</summary>
    public static FolderItem Pair(FolderMergeItem item, MergeSources sources, FolderCompareOptions options, CancellationToken cancellationToken)
    {
        if (item.BothPair is { } known) return known;
        if (item.Parent is null)
        {
            return item.BothPair = new FolderNode(null, sources.Left.Path, sources.Right.Path) { Left = sources.Left.Details, Right = sources.Right.Details };
        }

        var parent = (FolderNode)Pair(item.Parent, sources, options, cancellationToken);
        return item.BothPair = FolderScanner.Create(parent, GetEntry(CompareSide.Left), GetEntry(CompareSide.Right), sources.Left, sources.Right, options, cancellationToken);

        FolderEntry? GetEntry(CompareSide side) => item.GetName(side) is { } name ? new FolderEntry(name, item.GetDetails(side), item.IsFolder, null) : null;
    }
}
