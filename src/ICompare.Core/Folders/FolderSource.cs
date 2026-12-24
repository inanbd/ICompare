using System.IO.Enumeration;
using ICompare.Core.Archives;
using ICompare.Core.Text;

namespace ICompare.Core.Folders;

/// <summary>An item as it is in a folder.</summary>
internal readonly record struct FolderEntry(string Name, FileDetails Details, bool IsFolder, string? Problem);

/// <summary>One side of a comparison: a folder on disk or in an archive, or no folder at all.</summary>
/// <param name="path">The full path, which can lead into an archive.</param>
internal abstract class FolderSource(CompareSide side, string path, FileDetails details)
{
    public CompareSide Side => side;

    public string Path => path;

    public FileDetails Details => details;

    /// <summary>What kind of folder it is, for people. Empty for a normal one.</summary>
    public virtual string Description => "";

    /// <summary>True if files can be created, replaced and deleted.</summary>
    public virtual bool CanChange => false;

    /// <summary>True if many files should be read with <see cref="OpenEach"/>, because one by one takes much longer.</summary>
    public virtual bool ReadsInOrder => false;

    /// <summary>The archive that all of this comes from, or null.</summary>
    public virtual string? ArchiveOnDisk => null;

    /// <summary>Opens a folder, an archive, or a folder in an archive. Without a path (<see cref="NoFile"/>) it is empty.</summary>
    /// <exception cref="NotSupportedException">The path leads to a file that is not an archive.</exception>
    public static FolderSource Open(CompareSide side, string path, CancellationToken cancellationToken)
    {
        if (NoFile.Is(path)) return new NoFolder(side);
        path = System.IO.Path.GetFullPath(path);
        if (Directory.Exists(path)) return new DiskFolder(side, path);
        if (!ArchivePath.IsFile(path) && !ArchivePath.IsFolder(path)) throw new DirectoryNotFoundException($"The folder '{path}' does not exist.");
        var (archive, folder) = ArchivePath.OpenFolder(path, cancellationToken);
        return new ArchiveFolder(side, path, archive, folder);
    }

    /// <summary>The wanted items in a folder, in any order.</summary>
    public abstract IEnumerable<FolderEntry> List(FolderNode folder, NameFilter filter);

    /// <summary>The current details of a file, or null if it is gone.</summary>
    public abstract FileDetails? ReadDetails(FolderItem file);

    /// <summary>Where a link leads to.</summary>
    public abstract string? GetLinkTarget(FolderItem link);

    public abstract Stream Open(FolderItem file, CancellationToken cancellationToken);

    /// <summary>Opens many files one after the other, in the order that is best for the archive.</summary>
    /// <param name="read">Gets a stream that fails if the file cannot be read.</param>
    public virtual void OpenEach(IEnumerable<FolderItem> files, Action<FolderItem, Stream> read, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    /// <summary>Copies a file to a new one on disk.</summary>
    /// <param name="copied">Called with the number of bytes copied since the last call.</param>
    public abstract void Copy(FolderItem file, string target, Action<long> copied, CancellationToken cancellationToken);
}

/// <summary>Stands for a side that does not exist, so that everything is only on the other one.</summary>
internal sealed class NoFolder(CompareSide side) : FolderSource(side, NoFile.Path, default)
{
    public override IEnumerable<FolderEntry> List(FolderNode folder, NameFilter filter) => [];

    public override FileDetails? ReadDetails(FolderItem file) => null;

    public override string? GetLinkTarget(FolderItem link) => null;

    public override Stream Open(FolderItem file, CancellationToken cancellationToken) => throw new NotSupportedException();

    public override void Copy(FolderItem file, string target, Action<long> copied, CancellationToken cancellationToken) => throw new NotSupportedException();
}

internal sealed class DiskFolder(CompareSide side, string path) : FolderSource(side, path, FileDetails.From(new DirectoryInfo(path)))
{
    private static readonly EnumerationOptions EveryEntry = new() { AttributesToSkip = 0, IgnoreInaccessible = false };

    public override bool CanChange => true;

    public override IEnumerable<FolderEntry> List(FolderNode folder, NameFilter filter) =>
        new FileSystemEnumerable<FolderEntry>(folder.GetPath(Side), Read, EveryEntry)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) => filter.Matches(entry.FileName, entry.IsDirectory),
        };

    public override FileDetails? ReadDetails(FolderItem file) => FileDetails.Read(file.GetPath(Side));

    public override string? GetLinkTarget(FolderItem link) => new FileInfo(link.GetPath(Side)).LinkTarget;

    public override Stream Open(FolderItem file, CancellationToken cancellationToken) =>
        new FileStream(file.GetPath(Side), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0, FileOptions.SequentialScan);

    public override void Copy(FolderItem file, string target, Action<long> copied, CancellationToken cancellationToken) =>
        FileCopier.Copy(file.GetPath(Side), target, copied, cancellationToken);

    private static FolderEntry Read(ref FileSystemEntry entry)
    {
        string name = entry.FileName.ToString();
        try
        {
            // On Windows this is already known from the listing. Only links need a closer look.
            if (!entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                long size = entry.IsDirectory ? 0 : entry.Length;
                return new FolderEntry(name, new FileDetails(size, entry.LastWriteTimeUtc.UtcTicks, entry.Attributes), entry.IsDirectory, null);
            }

            var details = FileDetails.From(entry.ToFileSystemInfo());

            // Never look into linked folders, because they can lead back to where the search came from.
            return new FolderEntry(name, details, entry.IsDirectory && !details.IsLink, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new FolderEntry(name, default, false, e.Message);
        }
    }
}

internal sealed class ArchiveFolder(CompareSide side, string path, Archive archive, ArchiveNode root) : FolderSource(side, path, root.Details)
{
    private const int MaxLinkLength = 32 * 1024;

    public override string Description => $"{archive.Description} archive";

    public override bool ReadsInOrder => archive.ReadsInOrder;

    public override string? ArchiveOnDisk { get; } = ArchivePath.GetPathOnDisk(path);

    public override IEnumerable<FolderEntry> List(FolderNode folder, NameFilter filter) => Find(folder).Children
        .Where(child => filter.Matches(child.Name, child.IsFolder))
        .Select(child => new FolderEntry(child.Name, child.Details, child.IsFolder, child.Problem));

    // Should another program change the archive, then reading it fails with a message.
    public override FileDetails? ReadDetails(FolderItem file) => file.GetDetails(Side);

    public override string? GetLinkTarget(FolderItem link)
    {
        if (link.GetDetails(Side).Size > MaxLinkLength) return null;
        using var reader = new StreamReader(Open(link, default));
        return reader.ReadToEnd();
    }

    public override Stream Open(FolderItem file, CancellationToken cancellationToken) => archive.OpenRead(Find(file), cancellationToken);

    public override void OpenEach(IEnumerable<FolderItem> files, Action<FolderItem, Stream> read, CancellationToken cancellationToken)
    {
        var items = files.ToDictionary(Find);
        archive.ReadEach(items.Keys, (node, stream) => read(items[node], stream), cancellationToken);
    }

    public override void Copy(FolderItem file, string target, Action<long> copied, CancellationToken cancellationToken)
    {
        using var stream = Open(file, cancellationToken);
        Copy(file, stream, target, copied, cancellationToken);
    }

    /// <summary>The same for a file that <see cref="OpenEach"/> has opened.</summary>
    public void Copy(FolderItem file, Stream contents, string target, Action<long> copied, CancellationToken cancellationToken) =>
        Unpacker.Unpack(contents, archive.FilePath, target, file.GetDetails(Side).ModifiedUtc, copied, cancellationToken);

    private ArchiveNode Find(FolderItem item) =>
        item.Parent is null ? root
        : Find(item.Parent).Find(item.GetName(Side)!, item is FolderNode) ?? throw new FileNotFoundException($"'{item.Name}' is not in the archive.");
}
