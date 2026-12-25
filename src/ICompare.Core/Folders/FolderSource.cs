using System.Collections.Concurrent;
using ICompare.Core.Archives;
using ICompare.Core.Servers;
using ICompare.Core.Snapshots;
using ICompare.Core.Text;

namespace ICompare.Core.Folders;

/// <summary>An item as it is in a folder.</summary>
internal readonly record struct FolderEntry(string Name, FileDetails Details, bool IsFolder, string? Problem);

/// <summary>How many threads should work at the same time.</summary>
internal static class ThreadCount
{
    /// <summary>As many as the slower of two servers likes, or another number if both sides are on this computer.</summary>
    public static int Get(FolderSource left, FolderSource right, int local) => (left.ParallelCalls, right.ParallelCalls) switch
    {
        ({ } one, { } other) => Math.Min(one, other),
        var (one, other) => one ?? other ?? local,
    };
}

/// <summary>One side of a comparison: a folder on disk, on a server or in an archive, or no folder at all.</summary>
/// <param name="path">The full path, which can lead into an archive.</param>
internal abstract class FolderSource(CompareSide side, string path, FileDetails details)
{
    public CompareSide Side => side;

    public string Path => path;

    public FileDetails Details => details;

    /// <summary>What kind of folder it is, for people. Empty for a normal one.</summary>
    public virtual string Description => "";

    /// <summary>True if many files should be read with <see cref="OpenEach"/>, because one by one takes much longer.</summary>
    public virtual bool ReadsInOrder => false;

    /// <summary>The archive that all of this comes from, or null.</summary>
    public virtual string? ArchiveOnDisk => null;

    /// <summary>True if every step takes a while, and many at the same time are faster.</summary>
    public virtual bool IsRemote => false;

    /// <summary>How many threads should use a server at the same time, or null if this is not on a server.</summary>
    public virtual int? ParallelCalls => null;

    /// <summary>False if only the names and details of files are known, so that <see cref="Open(FolderItem, CancellationToken)"/> does not work.</summary>
    public virtual bool CanOpen => true;

    /// <summary>Which names this side knows at all, see <see cref="NameFilter"/>. Empty for all.</summary>
    public virtual string Filter => "";

    /// <summary>The SHA-256 of a file if it is known without reading the file, or null.</summary>
    public virtual byte[]? GetHash(FolderItem file) => null;

    /// <summary>Where Windows finds a file of this side, or null if only this program can read it.</summary>
    public virtual string? GetPathOnDisk(FolderItem file) => null;

    /// <summary>Opens a folder, an archive, or a folder in an archive. Without a path (<see cref="NoFile"/>) it is empty.</summary>
    /// <exception cref="NotSupportedException">The path leads to a file that is not an archive.</exception>
    public static FolderSource Open(CompareSide side, string path, CancellationToken cancellationToken)
    {
        if (NoFile.Is(path)) return new NoFolder(side);
        if (ServerPath.Is(path)) return OpenOnServer(side, ServerPath.Parse(path), cancellationToken);
        path = AnyPath.GetFullPath(path);
        AnyPath.ConnectTo(path, cancellationToken);
        if (Directory.Exists(path)) return new DiskFolder(side, path);
        return OpenArchive(side, path, cancellationToken);
    }

    private static FolderSource OpenArchive(CompareSide side, string path, CancellationToken cancellationToken)
    {
        if (Snapshot.Locate(path, cancellationToken) is { } place)
        {
            var snapshot = Snapshot.Open(place.File, cancellationToken);
            var root = snapshot.Find(place.Inside) ?? throw new DirectoryNotFoundException($"The folder '{place.Inside}' is not in the snapshot.");
            return new SnapshotFolder(side, path, snapshot, root);
        }

        if (!AnyPath.IsFile(path, cancellationToken) && !AnyPath.IsFolder(path, cancellationToken)) throw new DirectoryNotFoundException($"The folder '{path}' does not exist.");
        var (archive, folder) = AnyPath.OpenFolder(path, cancellationToken);
        return new ArchiveFolder(side, path, archive, folder);
    }

    private static FolderSource OpenOnServer(CompareSide side, ServerPath path, CancellationToken cancellationToken)
    {
        var connection = ServerPool.Connect(path, true, cancellationToken);
        if (ServerFolder.Open(side, connection, connection.Resolve(path.Path, cancellationToken), cancellationToken) is { } onServer) return onServer;
        return OpenArchive(side, path.ToString(), cancellationToken);
    }

    /// <summary>The wanted items in a folder, in any order.</summary>
    public abstract IEnumerable<FolderEntry> List(FolderNode folder, NameFilter filter, CancellationToken cancellationToken);

    /// <summary>The current details of a file, or null if it is gone.</summary>
    public abstract FileDetails? ReadDetails(FolderItem file, CancellationToken cancellationToken);

    /// <summary>Where a link leads to.</summary>
    public abstract string? GetLinkTarget(FolderItem link, CancellationToken cancellationToken);

    public abstract Stream Open(FolderItem file, CancellationToken cancellationToken);

    /// <summary>Opens many files one after the other, in the order that is best for the archive.</summary>
    /// <param name="read">Gets a stream that fails if the file cannot be read.</param>
    public virtual void OpenEach(IEnumerable<FolderItem> files, Action<FolderItem, Stream> read, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}

/// <summary>Stands for a side that does not exist, so that everything is only on the other one.</summary>
internal sealed class NoFolder(CompareSide side) : FolderSource(side, NoFile.Path, default)
{
    public override IEnumerable<FolderEntry> List(FolderNode folder, NameFilter filter, CancellationToken cancellationToken) => [];

    public override FileDetails? ReadDetails(FolderItem file, CancellationToken cancellationToken) => null;

    public override string? GetLinkTarget(FolderItem link, CancellationToken cancellationToken) => null;

    public override Stream Open(FolderItem file, CancellationToken cancellationToken) => throw new NotSupportedException();
}

/// <summary>Items that the user picked in a comparison, as if they were all in one folder. This way they can be compared with another one.</summary>
internal sealed class PickedItems : FolderSource
{
    private readonly Dictionary<string, FolderItem> _items = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<FolderItem, ILookup<(bool IsFolder, string? Name), FolderItem>> _children = new();

    /// <exception cref="IOException">Two of the items have the same name.</exception>
    public PickedItems(FolderSource source, IEnumerable<FolderItem> items)
        : base(CompareSide.Left, source.Path, source.Details)
    {
        Source = source;
        foreach (var item in items)
        {
            string name = item.GetName(source.Side)!;
            if (!_items.TryAdd(name, item)) throw new IOException($"Two of the selected items have the name '{name}', so they cannot go to the same folder.");
        }
    }

    /// <summary>The side of the comparison that the items come from.</summary>
    public FolderSource Source { get; }

    public override bool ReadsInOrder => Source.ReadsInOrder;

    public override string? ArchiveOnDisk => Source.ArchiveOnDisk;

    public override bool IsRemote => Source.IsRemote;

    public override int? ParallelCalls => Source.ParallelCalls;

    public override bool CanOpen => Source.CanOpen;

    public override byte[]? GetHash(FolderItem file) => Source.GetHash(Find(file));

    /// <summary>The item in the comparison that an item here stands for.</summary>
    public FolderItem Find(FolderItem item)
    {
        string name = item.GetName(Side)!;
        if (item.Parent!.Parent is null) return _items[name];
        var folder = (FolderNode)Find(item.Parent);
        return _children.GetOrAdd(folder, _ => folder.Children.ToLookup(child => (child is FolderNode, child.GetName(Source.Side))))[(item is FolderNode, name)].First();
    }

    // Exactly what the user saw, and not what may have been added since.
    public override IEnumerable<FolderEntry> List(FolderNode folder, NameFilter filter, CancellationToken cancellationToken) =>
        (folder.Parent is null ? _items.Values : ((FolderNode)Find(folder)).Children.Where(child => child.Exists(Source.Side)))
            .Select(item => new FolderEntry(item.GetName(Source.Side)!, item.GetDetails(Source.Side), item is FolderNode, GetProblem(item)));

    public override FileDetails? ReadDetails(FolderItem file, CancellationToken cancellationToken) => Source.ReadDetails(Find(file), cancellationToken);

    public override string? GetLinkTarget(FolderItem link, CancellationToken cancellationToken) => Source.GetLinkTarget(Find(link), cancellationToken);

    public override Stream Open(FolderItem file, CancellationToken cancellationToken) => Source.Open(Find(file), cancellationToken);

    public override string? GetPathOnDisk(FolderItem file) => Source.GetPathOnDisk(Find(file));

    public override void OpenEach(IEnumerable<FolderItem> files, Action<FolderItem, Stream> read, CancellationToken cancellationToken)
    {
        var items = files.ToDictionary(Find);
        Source.OpenEach(items.Keys, (item, stream) => read(items[item], stream), cancellationToken);
    }

    // A file on both sides can have a problem only on the other one. If it is this one, copying will tell.
    private static string? GetProblem(FolderItem item) => item is FolderNode || item.LeftName is null || item.RightName is null ? item.Problem : null;
}

internal sealed class ArchiveFolder(CompareSide side, string path, Archive archive, ArchiveNode root) : FolderSource(side, path, root.Details)
{
    private const int MaxLinkLength = 32 * 1024;

    public override string Description => $"{archive.Description} archive";

    public override bool ReadsInOrder => archive.ReadsInOrder;

    public override string? ArchiveOnDisk { get; } = AnyPath.GetOuterPath(path);

    public override IEnumerable<FolderEntry> List(FolderNode folder, NameFilter filter, CancellationToken cancellationToken) => Find(folder).Children
        .Where(child => filter.Matches(child.Name, child.IsFolder))
        .Select(child => new FolderEntry(child.Name, child.Details, child.IsFolder, child.Problem));

    // Should another program change the archive, then reading it fails with a message.
    public override FileDetails? ReadDetails(FolderItem file, CancellationToken cancellationToken) => file.GetDetails(Side);

    public override string? GetLinkTarget(FolderItem link, CancellationToken cancellationToken)
    {
        if (link.GetDetails(Side).Size > MaxLinkLength) return null;
        using var reader = new StreamReader(Open(link, cancellationToken));
        return reader.ReadToEnd();
    }

    public override Stream Open(FolderItem file, CancellationToken cancellationToken) => archive.OpenRead(Find(file), cancellationToken);

    public override void OpenEach(IEnumerable<FolderItem> files, Action<FolderItem, Stream> read, CancellationToken cancellationToken)
    {
        var items = files.ToDictionary(Find);
        archive.ReadEach(items.Keys, (node, stream) => read(items[node], stream), cancellationToken);
    }

    private ArchiveNode Find(FolderItem item) =>
        item.Parent is null ? root
        : Find(item.Parent).Find(item.GetName(Side)!, item is FolderNode) ?? throw new FileNotFoundException($"'{item.Name}' is not in the archive.");
}
