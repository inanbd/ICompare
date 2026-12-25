using System.Collections.Concurrent;

namespace ICompare.Core.Folders;

/// <summary>What comes out of a folder merge, as if it were a folder already. This way it can be compared with a real one.</summary>
internal sealed class MergedFolder(MergeSources sources, FolderMergeItem root) : FolderSource(CompareSide.Left, FolderName, sources.Left.Details)
{
    private const string FolderName = "Merged folder";

    // Equal names in upper and lower case can only be in one folder if they are two items.
    private readonly ConcurrentDictionary<FolderMergeItem, Dictionary<(bool IsFolder, string Name), FolderMergeItem>> _children = new();

    public override bool ReadsInOrder => sources.Left.ReadsInOrder || sources.Right.ReadsInOrder || sources.BaseAsRight.ReadsInOrder;

    public override bool IsRemote => sources.Left.IsRemote || sources.Right.IsRemote;

    public override int? ParallelCalls => new[] { sources.Left.ParallelCalls, sources.Right.ParallelCalls }.Min();

    /// <summary>The item of the merge that an item here stands for.</summary>
    public FolderMergeItem Find(FolderItem item) => item.Parent is null ? root : GetChildren(Find(item.Parent))[(item is FolderNode, item.GetName(Side)!)];

    public override IEnumerable<FolderEntry> List(FolderNode folder, NameFilter filter, CancellationToken cancellationToken)
    {
        var found = Find(folder);
        if (found.Problem is { } problem) throw new IOException(problem);
        return GetChildren(found).Values.Select(item => new FolderEntry(item.Name, GetDetails(item), item.IsFolder, item.IsFolder ? null : item.Problem));
    }

    public override FileDetails? ReadDetails(FolderItem file, CancellationToken cancellationToken) =>
        Locate(file) is ({ } source, { } original) ? source.ReadDetails(original, cancellationToken) : FileDetails.Read(Find(file).MergedPath!);

    public override string? GetLinkTarget(FolderItem link, CancellationToken cancellationToken) =>
        Locate(link) is ({ } source, { } original) ? source.GetLinkTarget(original, cancellationToken) : null;

    public override Stream Open(FolderItem file, CancellationToken cancellationToken) =>
        Locate(file) is ({ } source, { } original) ? source.Open(original, cancellationToken) : File.OpenRead(Find(file).MergedPath!);

    public override string? GetPathOnDisk(FolderItem file) =>
        Locate(file) is ({ } source, { } original) ? source.GetPathOnDisk(original) : Find(file).MergedPath;

    public override void OpenEach(IEnumerable<FolderItem> files, Action<FolderItem, Stream> read, CancellationToken cancellationToken)
    {
        foreach (var part in files.GroupBy(file => Locate(file).Source))
        {
            if (part.Key is { ReadsInOrder: true } source)
            {
                var items = part.ToDictionary(file => Locate(file).Item!);
                source.OpenEach(items.Keys, (item, stream) => read(items[item], stream), cancellationToken);
                continue;
            }

            foreach (var file in part)
            {
                using var stream = Open(file, cancellationToken);
                read(file, stream);
            }
        }
    }

    private Dictionary<(bool IsFolder, string Name), FolderMergeItem> GetChildren(FolderMergeItem folder) =>
        _children.GetOrAdd(folder, _ => folder.Children.Where(child => child.IsInResult).ToDictionary(child => (child.IsFolder, child.Name)));

    /// <summary>Where the contents of a file come from. Nothing if it was merged.</summary>
    private (FolderSource? Source, FolderItem? Item) Locate(FolderItem file)
    {
        var item = Find(file);
        if (item.Choice == FolderMergeChoice.Merged) return default;
        var side = item.Exists(item.ChosenSide) ? item.ChosenSide : AnySide(item);
        return side switch
        {
            CompareSide.Left => (sources.Left, item.LeftPair),
            CompareSide.Right => (sources.Right, item.RightPair),
            _ => item.LeftPair is null ? (sources.BaseAsLeft, item.RightPair) : (sources.BaseAsRight, item.LeftPair),
        };
    }

    private static FileDetails GetDetails(FolderMergeItem item) =>
        item.IsFolder || item.Problem is not null ? item.GetDetails(AnySide(item))
        : item.Choice == FolderMergeChoice.Merged ? FileDetails.Read(item.MergedPath!) ?? default
        : item.GetDetails(item.ChosenSide);

    private static CompareSide AnySide(FolderMergeItem item) =>
        item.Exists(CompareSide.Left) ? CompareSide.Left : item.Exists(CompareSide.Right) ? CompareSide.Right : CompareSide.Base;
}
