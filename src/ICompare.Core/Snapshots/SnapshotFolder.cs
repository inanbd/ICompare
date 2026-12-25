using ICompare.Core.Archives;
using ICompare.Core.Folders;

namespace ICompare.Core.Snapshots;

/// <summary>A side of a comparison that is a snapshot, or a folder in one.</summary>
/// <param name="root">The folder that is compared.</param>
internal sealed class SnapshotFolder(CompareSide side, string path, Snapshot snapshot, SnapshotNode root) : FolderSource(side, path, root.Details)
{
    public override string Description =>
        $"Snapshot from {snapshot.CreatedUtc.ToLocalTime():g}{(snapshot.HasContents ? "" : ", only sizes and dates")}{(snapshot.Filter.Length > 0 ? $", only {snapshot.Filter}" : "")}";

    public override string? ArchiveOnDisk { get; } = AnyPath.GetOuterPath(path);

    public override string Filter => snapshot.Filter;

    public override bool CanOpen => false;

    public override IEnumerable<FolderEntry> List(FolderNode folder, NameFilter filter, CancellationToken cancellationToken)
    {
        var node = Find(folder);
        if (node.Problem is not null) throw new IOException($"It could not be read when the snapshot was made. {node.Problem}");
        return node.Children.Where(child => filter.Matches(child.Name, child.IsFolder)).Select(child => new FolderEntry(child.Name, child.Details, child.IsFolder, child.IsFolder ? null : child.Problem));
    }

    public override FileDetails? ReadDetails(FolderItem file, CancellationToken cancellationToken) => file.GetDetails(Side);

    public override string? GetLinkTarget(FolderItem link, CancellationToken cancellationToken) => Find(link).LinkTarget;

    public override byte[]? GetHash(FolderItem file) => Find(file).Hash;

    public override Stream Open(FolderItem file, CancellationToken cancellationToken) => throw new NotSupportedException(Snapshot.NoContents);

    private SnapshotNode Find(FolderItem item) => (SnapshotNode)FindAny(item);

    private ArchiveNode FindAny(FolderItem item) =>
        item.Parent is null ? root : FindAny(item.Parent).Find(item.GetName(Side)!, item is FolderNode) ?? throw new FileNotFoundException($"'{item.Name}' is not in the snapshot.");
}
