using System.IO.Enumeration;
using ICompare.Core.Archives;
using ICompare.Core.Servers;
using ICompare.Core.Text;

namespace ICompare.Core.Folders;

/// <summary>A folder in which files can be created, replaced and deleted. All paths are full ones, as items have them.</summary>
internal abstract class ChangeableFolder(CompareSide side, string path, FileDetails details) : FolderSource(side, path, details)
{
    /// <summary>True if deleted files should go to the Recycle Bin.</summary>
    public virtual bool HasRecycleBin => false;

    /// <summary>How many small files to copy at the same time.</summary>
    public abstract int ParallelCopies { get; }

    /// <summary>The current details of a file, folder or link, or null if there is none.</summary>
    public abstract FileDetails? ReadDetails(string path, CancellationToken cancellationToken);

    /// <summary>Everything in a folder as it is now.</summary>
    public abstract IEnumerable<FolderEntry> ListAll(string path, CancellationToken cancellationToken);

    /// <summary>Creates a folder, or takes an existing one.</summary>
    /// <exception cref="IOException">Something else has the name.</exception>
    public abstract FileDetails CreateFolder(string path, CancellationToken cancellationToken);

    /// <summary>A name for an unfinished file in the same folder as another one.</summary>
    public abstract string GetTemporaryPath(string path);

    /// <summary>Copies a file to a new one with its date. If this fails, an unfinished file can be left.</summary>
    /// <param name="contents">What to copy, if it is already open.</param>
    /// <param name="replaced">The existing file whose place the new one will take, or null.</param>
    /// <param name="copied">Called with the number of bytes copied since the last call.</param>
    public abstract void Write(
        FolderSource source, FolderItem file, Stream? contents, string path, string? replaced, Action<long> copied, CancellationToken cancellationToken);

    /// <summary>Gives a finished file its name. Fails if there is another one.</summary>
    public abstract void Move(string temporary, string path);

    /// <summary>Puts a finished file in the place of an existing one, even if that is read-only.</summary>
    /// <param name="kept">Where the old version goes, on the same drive. Null if it is not needed any more.</param>
    public abstract void Replace(string temporary, string path, string? kept);

    /// <summary>Copies a file to a new one on this computer, with its date.</summary>
    /// <param name="copied">Called with the number of bytes copied since the last call.</param>
    public abstract void Export(string path, FileDetails details, string target, Action<long> copied, CancellationToken cancellationToken);

    /// <summary>Copies a file on this computer to a new one in this folder. If this fails, an unfinished file can be left.</summary>
    /// <param name="replaced">The existing file whose place the new one will take, or null.</param>
    public abstract void Import(string file, long modifiedTicks, string path, string? replaced, Action<long> copied, CancellationToken cancellationToken);

    /// <summary>The permissions of a file or folder on a server, or null if there are none.</summary>
    public virtual int? ReadMode(string path, CancellationToken cancellationToken) => null;

    /// <summary>Gives a file or folder its former attributes or permissions, but not its date.</summary>
    public abstract void SetState(string path, UndoState state, CancellationToken cancellationToken);

    /// <summary>Gives a file, a folder or a link another name in the same folder. Fails if there is something with that name.</summary>
    public abstract void Rename(string path, string newPath, FileDetails details);

    /// <summary>Changes the date of a file or folder.</summary>
    public abstract void SetModified(string path, DateTime modifiedUtc, FileDetails details, CancellationToken cancellationToken);

    /// <summary>Removes an unfinished file, if there is any and if that is possible.</summary>
    public abstract void DeleteTemporary(string path);

    /// <summary>Deletes a file for good, or a link but not what it leads to.</summary>
    public abstract void DeleteFile(string path, FileDetails details, CancellationToken cancellationToken);

    /// <summary>Deletes a folder. Fails if there is anything in it.</summary>
    public abstract void DeleteFolder(string path, CancellationToken cancellationToken);

    protected static IOException InTheWay(FileDetails existing) => new($"A {(existing.IsLink ? "link" : "file")} with the same name is in the way.");
}

internal sealed class DiskFolder(CompareSide side, string path) : ChangeableFolder(side, path, FileDetails.From(new DirectoryInfo(path)))
{
    private static readonly EnumerationOptions EveryEntry = new() { AttributesToSkip = 0, IgnoreInaccessible = false };

    public override bool HasRecycleBin => true;

    public override string? GetPathOnDisk(FolderItem file) => file.GetPath(Side);

    // Many small files are faster at the same time, but too many would only slow each other down.
    public override int ParallelCopies => 8;

    public override IEnumerable<FolderEntry> List(FolderNode folder, NameFilter filter, CancellationToken cancellationToken) =>
        new FileSystemEnumerable<FolderEntry>(folder.GetPath(Side), Read, EveryEntry)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) => filter.Matches(entry.FileName, entry.IsDirectory),
        };

    public override IEnumerable<FolderEntry> ListAll(string path, CancellationToken cancellationToken) =>
        new FileSystemEnumerable<FolderEntry>(path, Read, EveryEntry);

    public override FileDetails? ReadDetails(FolderItem file, CancellationToken cancellationToken) => FileDetails.Read(file.GetPath(Side));

    public override FileDetails? ReadDetails(string path, CancellationToken cancellationToken) => FileDetails.Read(path);

    public override string? GetLinkTarget(FolderItem link, CancellationToken cancellationToken) => new FileInfo(link.GetPath(Side)).LinkTarget;

    public override Stream Open(FolderItem file, CancellationToken cancellationToken) =>
        new FileStream(file.GetPath(Side), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0, FileOptions.SequentialScan);

    public override FileDetails CreateFolder(string path, CancellationToken cancellationToken)
    {
        // Going on through a link would write files to a place that the user has not seen.
        if (FileDetails.Read(path) is { } existing && (existing.IsLink || !existing.IsFolder())) throw InTheWay(existing);
        Directory.CreateDirectory(path);
        return FileDetails.From(new DirectoryInfo(path));
    }

    public override string GetTemporaryPath(string path) => System.IO.Path.Join(System.IO.Path.GetDirectoryName(path), $".icompare-{Guid.NewGuid():N}.tmp");

    public override void Write(
        FolderSource source, FolderItem file, Stream? contents, string path, string? replaced, Action<long> copied, CancellationToken cancellationToken)
    {
        if (source.GetPathOnDisk(file) is { } original)
        {
            FileCopier.Copy(original, path, copied, cancellationToken);
            return;
        }

        using var opened = contents is null ? source.Open(file, cancellationToken) : null;
        Unpacker.Unpack(contents ?? opened!, source.ArchiveOnDisk, path, file.GetDetails(source.Side).ModifiedUtc, copied, cancellationToken);
    }

    public override void Move(string temporary, string path) => File.Move(temporary, path, overwrite: false);

    public override void Replace(string temporary, string path, string? kept)
    {
        // The user has already agreed to replace a read-only file.
        var attributes = File.GetAttributes(path);
        bool isReadOnly = attributes.HasFlag(FileAttributes.ReadOnly);
        if (isReadOnly) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        try
        {
            FileReplacer.Replace(temporary, path, kept);
        }
        catch
        {
            if (isReadOnly && File.Exists(path)) File.SetAttributes(path, attributes);
            throw;
        }
    }

    public override void Rename(string path, string newPath, FileDetails details)
    {
        if (details.Attributes.HasFlag(FileAttributes.Directory)) Directory.Move(path, newPath);
        else File.Move(path, newPath, overwrite: false);
    }

    public override void SetModified(string path, DateTime modifiedUtc, FileDetails details, CancellationToken cancellationToken)
    {
        if (details.IsFolder()) Directory.SetLastWriteTimeUtc(path, modifiedUtc);
        else WhileWritable(path, details.Attributes, () => File.SetLastWriteTimeUtc(path, modifiedUtc));
    }

    /// <summary>Does something with a file that Windows would refuse if it is read-only.</summary>
    private static void WhileWritable(string path, FileAttributes attributes, Action change)
    {
        bool isReadOnly = attributes.HasFlag(FileAttributes.ReadOnly);
        if (isReadOnly) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        try
        {
            change();
        }
        finally
        {
            if (isReadOnly && File.Exists(path)) File.SetAttributes(path, attributes);
        }
    }

    public override void Export(string path, FileDetails details, string target, Action<long> copied, CancellationToken cancellationToken) =>
        FileCopier.Copy(path, target, copied, cancellationToken);

    public override void Import(string file, long modifiedTicks, string path, string? replaced, Action<long> copied, CancellationToken cancellationToken) =>
        FileCopier.Copy(file, path, copied, cancellationToken);

    public override void SetState(string path, UndoState state, CancellationToken cancellationToken)
    {
        // What comes from a server has none of its own.
        const FileAttributes Known = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive | FileAttributes.NotContentIndexed;
        if (state.Mode is not null) return;
        var now = File.GetAttributes(path);
        var wanted = (now & ~Known) | (state.Attributes & Known);
        if (wanted != now) File.SetAttributes(path, wanted);
    }

    public override void DeleteTemporary(string path) => TryDelete(path);

    /// <summary>Deletes a file on this computer if that is possible.</summary>
    public static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The first error is the one to report.
        }
    }

    public override void DeleteFile(string path, FileDetails details, CancellationToken cancellationToken)
    {
        if (details.Attributes.HasFlag(FileAttributes.Directory)) Directory.Delete(path, recursive: false);
        else if (details.IsLink) File.Delete(path);
        else WhileWritable(path, details.Attributes, () => File.Delete(path));
    }

    public override void DeleteFolder(string path, CancellationToken cancellationToken) => Directory.Delete(path, recursive: false);

    private static FolderEntry Read(ref FileSystemEntry entry)
    {
        string name = entry.FileName.ToString();
        try
        {
            // On Windows this is already known from the listing. Only links need a closer look.
            if (!entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                long size = entry.IsDirectory ? 0 : entry.Length;
                return new FolderEntry(name, new FileDetails(size, entry.LastWriteTimeUtc.UtcTicks, entry.Attributes, CreatedTicks: entry.CreationTimeUtc.UtcTicks), entry.IsDirectory, null);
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

/// <summary>A folder on a server. Every step takes a while there, so as many as possible happen at the same time.</summary>
internal sealed class ServerFolder : ChangeableFolder
{
    private readonly ServerConnection _connection;
    private readonly int _prefix;

    private ServerFolder(CompareSide side, ServerConnection connection, string path, string realPath, FileDetails details)
        : base(side, new ServerPath(connection.Address, path).ToString(), details)
    {
        _connection = connection;
        _prefix = connection.Address.ToString().Length;
        Location = (connection.Address with { User = "" }, realPath);
    }

    public override int ParallelCopies => _connection.ParallelCalls;

    public override int? ParallelCalls => _connection.ParallelCalls;

    public override bool IsRemote => true;

    /// <summary>The server and the real path of the folder, without links.</summary>
    public (ServerAddress Server, string Path) Location { get; }

    /// <summary>Returns null if the path does not lead to a folder.</summary>
    /// <param name="path">Without a short form for the home folder.</param>
    public static ServerFolder? Open(CompareSide side, ServerConnection connection, string path, CancellationToken cancellationToken) =>
        connection.ReadDetails(path, true, cancellationToken) is { } details && details.Attributes.HasFlag(FileAttributes.Directory)
            ? new ServerFolder(side, connection, path, connection.GetRealPath(path, cancellationToken), details)
            : null;

    /// <summary>Everything on a server, to do something with files whose paths are known.</summary>
    public static ServerFolder OpenRoot(ServerConnection connection) => new(CompareSide.Left, connection, "/", "/", default);

    public override IEnumerable<FolderEntry> List(FolderNode folder, NameFilter filter, CancellationToken cancellationToken) =>
        _connection.List(OnServer(folder), filter, cancellationToken);

    public override IEnumerable<FolderEntry> ListAll(string path, CancellationToken cancellationToken) => _connection.List(OnServer(path), null, cancellationToken);

    public override FileDetails? ReadDetails(FolderItem file, CancellationToken cancellationToken) => _connection.ReadDetails(OnServer(file), false, cancellationToken);

    public override FileDetails? ReadDetails(string path, CancellationToken cancellationToken) => _connection.ReadDetails(OnServer(path), false, cancellationToken);

    public override string? GetLinkTarget(FolderItem link, CancellationToken cancellationToken) => _connection.GetLinkTarget(OnServer(link), cancellationToken);

    public override Stream Open(FolderItem file, CancellationToken cancellationToken) => _connection.OpenRead(OnServer(file), cancellationToken);

    public override FileDetails CreateFolder(string path, CancellationToken cancellationToken)
    {
        IOException? error = null;
        try
        {
            _connection.CreateFolder(OnServer(path), cancellationToken);
        }
        catch (IOException e)
        {
            error = e; // Servers do not say if there is a folder already.
        }

        if (ReadDetails(path, cancellationToken) is not { } details) throw error ?? new IOException("The server did not create the folder.");
        return details.Attributes.HasFlag(FileAttributes.Directory) ? details : throw InTheWay(details);
    }

    public override string GetTemporaryPath(string path) => path[.._prefix] + _connection.GetTemporaryPath(OnServer(path));

    public override void Write(
        FolderSource source, FolderItem file, Stream? contents, string path, string? replaced, Action<long> copied, CancellationToken cancellationToken)
    {
        using var opened = contents is null ? source.Open(file, cancellationToken) : null;
        var details = file.GetDetails(source.Side);
        _connection.Create(OnServer(path), contents ?? opened!, details.Size, replaced is null ? null : OnServer(replaced), details.ModifiedUtc, copied, cancellationToken);
    }

    // Once it has begun, this must not be interrupted, because then nobody would know which file is there.
    public override void Move(string temporary, string path) => _connection.Move(OnServer(temporary), OnServer(path), CancellationToken.None);

    public override void Replace(string temporary, string path, string? kept) => _connection.Replace(OnServer(temporary), OnServer(path), CancellationToken.None);

    public override void Export(string path, FileDetails details, string target, Action<long> copied, CancellationToken cancellationToken)
    {
        using var contents = _connection.OpenRead(OnServer(path), cancellationToken);
        Unpacker.Unpack(contents, null, target, details.ModifiedUtc, copied, cancellationToken);
    }

    public override void Import(string file, long modifiedTicks, string path, string? replaced, Action<long> copied, CancellationToken cancellationToken)
    {
        using var contents = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0, FileOptions.SequentialScan);
        var modified = new DateTime(modifiedTicks, DateTimeKind.Utc);
        _connection.Create(OnServer(path), contents, contents.Length, replaced is null ? null : OnServer(replaced), modified, copied, cancellationToken);
    }

    public override int? ReadMode(string path, CancellationToken cancellationToken) => _connection.ReadMode(OnServer(path), cancellationToken);

    public override void SetState(string path, UndoState state, CancellationToken cancellationToken)
    {
        if (state.Mode is { } mode) _connection.SetMode(OnServer(path), mode, cancellationToken);
    }

    public override void Rename(string path, string newPath, FileDetails details) => Move(path, newPath);

    public override void SetModified(string path, DateTime modifiedUtc, FileDetails details, CancellationToken cancellationToken) =>
        _connection.SetModified(OnServer(path), modifiedUtc, cancellationToken);

    public override void DeleteTemporary(string path) => _connection.TryDeleteFile(OnServer(path));

    public override void DeleteFile(string path, FileDetails details, CancellationToken cancellationToken) => _connection.DeleteFile(OnServer(path), cancellationToken);

    public override void DeleteFolder(string path, CancellationToken cancellationToken) => _connection.DeleteFolder(OnServer(path), cancellationToken);

    private string OnServer(FolderItem item) => OnServer(item.GetPath(Side));

    private string OnServer(string path) => path[_prefix..];
}
