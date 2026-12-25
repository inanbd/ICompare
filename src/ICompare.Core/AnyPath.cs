using ICompare.Core.Archives;
using ICompare.Core.Folders;
using ICompare.Core.Servers;
using ICompare.Core.Snapshots;
using ICompare.Core.Text;
using Microsoft.Win32.SafeHandles;

namespace ICompare.Core;

/// <summary>
/// Finds files by path, wherever they are. C:\a.zip\folder\file.txt is a file in the archive C:\a.zip, C:\a.zip\b.7z\file.txt
/// is one in an archive in an archive, and sftp://me@server/a.zip/file.txt is one in an archive on a server.
/// </summary>
public static class AnyPath
{
    // Finding out how to show a file and opening it are separate steps, and getting the file each time would be slow.
    private const int MaxCopies = 16;
    private const int MinCopies = 3;
    private const long MaxCopiedBytes = 1024L * 1024 * 1024;

    private static readonly char[] Separators = ['\\', '/'];
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, WeakReference<Archive>> Archives = new(StringComparer.OrdinalIgnoreCase);

    // The latest one comes first. Each keeps its archive alive.
    private static readonly List<TemporaryCopy> Copies = [];

    private enum Kind
    {
        Nothing,
        File,
        Folder,
    }

    /// <summary>A version of a file on a server.</summary>
    private sealed record ServerFile(ServerPath Path, FileStamp Stamp);

    /// <summary>Makes a path complete and simple, without looking at the disk or a server.</summary>
    /// <exception cref="IOException">The address of a server is not valid.</exception>
    public static string GetFullPath(string path) => ServerPath.Is(path) ? ServerPath.Parse(path).ToString() : Path.GetFullPath(WindowsShare.ToPath(path));

    /// <summary>True if both paths lead to the same file, as far as it can be told without looking.</summary>
    public static bool AreEqual(string a, string b) =>
        GetFullPath(a).Equals(GetFullPath(b), ServerPath.Is(a) ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    /// <summary>True if a path leads to something in an archive. That can be read, but not changed.</summary>
    public static bool IsInArchive(string path) => Split(path, default) is not null;

    /// <summary>The path itself, or the one of the archive or snapshot that it leads into.</summary>
    public static string GetOuterPath(string path) => Split(path, default)?.Archive ?? path;

    /// <summary>True if a path leads to a folder, also in an archive or on a server.</summary>
    /// <exception cref="IOException">There is no connection to the server.</exception>
    public static bool IsFolder(string path, CancellationToken cancellationToken = default)
    {
        ConnectTo(path, cancellationToken);
        try
        {
            if (GetKind(path, cancellationToken) == Kind.Folder) return true;
            if (Snapshot.Locate(path, cancellationToken) is { } place) return place.Inside.Length > 0 && Snapshot.Open(place.File, cancellationToken).Find(place.Inside) is not null;
            return Split(path, cancellationToken) is { } inside && Find(inside, cancellationToken).Item.IsFolder;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>True if a path leads to a file, also in an archive or on a server.</summary>
    /// <exception cref="IOException">There is no connection to the server.</exception>
    public static bool IsFile(string path, CancellationToken cancellationToken = default)
    {
        ConnectTo(path, cancellationToken);
        try
        {
            if (GetKind(path, cancellationToken) == Kind.File) return true;
            return Split(path, cancellationToken) is { } inside && !Find(inside, cancellationToken).Item.IsFolder;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>True if a path leads to a file that can be opened like a folder.</summary>
    public static bool IsArchive(string path, CancellationToken cancellationToken = default)
    {
        try
        {
            if (Snapshot.Is(path, cancellationToken)) return true;
            using (var file = OpenFile(path, cancellationToken))
            {
                if (Archive.IsArchive(file)) return true;
            }

            // An archive that unpacks itself starts with a program.
            OpenFolder(path, cancellationToken);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Opens a file for reading. One from an archive or a server is a temporary copy that vanishes when it is closed.
    /// </summary>
    /// <exception cref="IOException">There is no such file, or it cannot be unpacked or downloaded.</exception>
    public static SafeFileHandle OpenFile(string path, CancellationToken cancellationToken = default)
    {
        if (Split(path, cancellationToken) is not { } inside) return ServerPath.Is(path) ? GetCopy(ServerPath.Parse(path), cancellationToken).Handle : OpenOnDisk(path);
        try
        {
            var (archive, file) = Find(inside, cancellationToken);
            if (file.IsFolder) throw new IOException($"'{path}' is a folder.");
            return GetCopy(archive, file, cancellationToken).Handle;
        }
        catch (NotSupportedException) when (Snapshot.Is(path, cancellationToken))
        {
            throw new IOException(Snapshot.NoContents);
        }
        catch (NotSupportedException e)
        {
            // Not a file in an archive after all.
            throw new FileNotFoundException(e.Message, path, e);
        }
        catch (IOException e) when (e.GetType() == typeof(IOException))
        {
            throw new IOException($"'{Path.GetFileName(path)}' cannot be opened. {e.Message}", e);
        }
    }

    /// <summary>Opens an archive, or a folder in one.</summary>
    internal static (Archive Archive, ArchiveNode Folder) OpenFolder(string path, CancellationToken cancellationToken)
    {
        if (Split(path, cancellationToken) is not { } inside)
        {
            var opened = OpenArchive(path, cancellationToken);
            return (opened, opened.Root);
        }

        var (archive, item) = Find(inside, cancellationToken);
        return item.IsFolder ? (archive, item) : Enter(archive, item, cancellationToken);
    }

    /// <summary>
    /// Tells when a file on a server or in an archive has another version. Returns null if there is no such file.
    /// Never asks the user to sign in, because it is called without the user doing anything.
    /// </summary>
    internal static FileStamp? ReadStamp(string path)
    {
        try
        {
            if (ServerPath.Is(path) && Describe(ServerPath.Parse(path), false, default) is { } details) return details.IsFolder() ? null : details.GetStamp();
            if (Split(path, default) is not { } inside) return null;
            var file = Find(inside, default).Item;
            return file.IsFolder ? null : file.Details.GetStamp();
        }
        catch (Exception e) when (e is NotSupportedException or FileNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Forgets the copies of files on a server, because one of them was changed.</summary>
    /// <remarks>Servers count only full seconds, so a change can leave a file with the same date.</remarks>
    internal static void ForgetCopies(ServerAddress server)
    {
        lock (Gate)
        {
            for (int i = Copies.Count - 1; i >= 0; i--)
            {
                if (Copies[i].Origin is ServerFile file && file.Path.Server == server) RemoveCopy(i);
            }
        }
    }

    /// <summary>Signs in to the server of a path, if it leads to one.</summary>
    /// <exception cref="OperationCanceledException">The user does not want to sign in.</exception>
    /// <exception cref="IOException">There is no connection.</exception>
    internal static void ConnectTo(string path, CancellationToken cancellationToken)
    {
        if (ServerPath.Is(path)) ServerPool.Connect(ServerPath.Parse(path), true, cancellationToken);
        else if (WindowsShare.Is(path)) WindowsShare.Connect(path);
    }

    private static FileDetails? Describe(ServerPath path, bool asks, CancellationToken cancellationToken)
    {
        var connection = ServerPool.Connect(path, asks, cancellationToken);
        return connection.ReadDetails(connection.Resolve(path.Path, cancellationToken), true, cancellationToken);
    }

    /// <summary>What is at a path itself, without looking into archives.</summary>
    private static Kind GetKind(string path, CancellationToken cancellationToken)
    {
        if (ServerPath.Is(path)) return Describe(ServerPath.Parse(path), true, cancellationToken) is not { } details ? Kind.Nothing : details.IsFolder() ? Kind.Folder : Kind.File;
        return File.Exists(path) ? Kind.File : Directory.Exists(path) ? Kind.Folder : Kind.Nothing;
    }

    private static string? GetParent(string path) => ServerPath.Is(path) ? ServerPath.Parse(path).GetParent()?.ToString() : Path.GetDirectoryName(path);

    /// <summary>Splits a path after the first archive, or returns null if it does not lead into one.</summary>
    private static (string Archive, string Inside)? Split(string path, CancellationToken cancellationToken)
    {
        if (path.Length == 0 || NoFile.Is(path) || path.Contains('\0') || GetKind(path, cancellationToken) != Kind.Nothing) return null;
        if (ServerPath.Is(path) || !Path.IsPathFullyQualified(path)) path = GetFullPath(path);
        for (string? parent = GetParent(path); parent is not null; parent = GetParent(parent))
        {
            var kind = GetKind(parent, cancellationToken);
            if (kind != Kind.Nothing) return kind == Kind.File ? (parent, path[parent.Length..]) : null;
        }

        return null;
    }

    private static (Archive Archive, ArchiveNode Item) Find((string Archive, string Inside) path, CancellationToken cancellationToken)
    {
        var archive = OpenArchive(path.Archive, cancellationToken);
        var item = archive.Root;
        foreach (string name in path.Inside.Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!item.IsFolder) (archive, item) = Enter(archive, item, cancellationToken);
            item = item.Find(name) ?? throw new FileNotFoundException($"'{name}' was not found in {Path.GetFileName(path.Archive)}.");
        }

        return (archive, item);
    }

    /// <summary>Opens an archive in an archive.</summary>
    private static (Archive, ArchiveNode) Enter(Archive outer, ArchiveNode file, CancellationToken cancellationToken)
    {
        var archive = OpenCopy(GetCopy(outer, file, cancellationToken), file.Name, cancellationToken);
        return (archive, archive.Root);
    }

    /// <param name="name">The real name of the archive.</param>
    private static Archive OpenCopy((SafeFileHandle Handle, TemporaryCopy Copy) file, string name, CancellationToken cancellationToken)
    {
        file.Handle.Dispose();
        try
        {
            var archive = OpenArchive(file.Copy.Path, cancellationToken);
            archive.Copy = file.Copy;
            return archive;
        }
        catch (NotSupportedException e)
        {
            throw new NotSupportedException(e.Message.Replace(Path.GetFileName(file.Copy.Path), name, StringComparison.Ordinal), e);
        }
    }

    private static string GetFileName(string path) => ServerPath.Is(path) ? path[(path.LastIndexOf('/') + 1)..] : Path.GetFileName(path);

    private static Archive OpenArchive(string path, CancellationToken cancellationToken)
    {
        if (ServerPath.Is(path)) return OpenCopy(GetCopy(ServerPath.Parse(path), cancellationToken), GetFileName(path), cancellationToken);
        lock (Gate)
        {
            if (Archives.TryGetValue(path, out var known) && known.TryGetTarget(out var archive) && FileStamp.Read(path) == archive.Stamp) return archive;
        }

        var opened = Archive.Open(path, cancellationToken);
        lock (Gate)
        {
            foreach (string gone in Archives.Where(entry => !entry.Value.TryGetTarget(out _)).Select(entry => entry.Key).ToList()) Archives.Remove(gone);
            Archives[path] = new WeakReference<Archive>(opened);
        }

        return opened;
    }

    private static (SafeFileHandle Handle, TemporaryCopy Copy) GetCopy(Archive archive, ArchiveNode file, CancellationToken cancellationToken) => GetCopy(file, () =>
    {
        using var contents = archive.OpenRead(file, cancellationToken);
        return TemporaryCopy.Create(file, contents, file.Details.Size, file.Details.ModifiedUtc, archive.FilePath, null, cancellationToken);
    });

    /// <summary>Downloads a file, or takes the copy that is here already if the server still has the same version.</summary>
    private static (SafeFileHandle Handle, TemporaryCopy Copy) GetCopy(ServerPath path, CancellationToken cancellationToken)
    {
        var connection = ServerPool.Connect(path, true, cancellationToken);
        string onServer = connection.Resolve(path.Path, cancellationToken);
        var details = connection.ReadDetails(onServer, true, cancellationToken) ?? throw new FileNotFoundException($"'{path}' does not exist.");
        if (details.IsFolder()) throw new IOException($"'{path}' is a folder.");
        var origin = new ServerFile(new ServerPath(connection.Address, onServer), details.GetStamp());
        return GetCopy(origin, () =>
        {
            using var transfer = Transfer.StartDownload(onServer, details.Size);
            using var contents = connection.OpenRead(onServer, cancellationToken);
            var copy = TemporaryCopy.Create(origin, contents, details.Size, details.ModifiedUtc, null, transfer.Add, cancellationToken);
            if (contents.Position == details.Size && connection.ReadDetails(onServer, true, cancellationToken) == details) return copy;
            copy.Dispose();
            throw new SourceChangedException($"'{path}' was modified while it was being read.");
        });
    }

    private static (SafeFileHandle Handle, TemporaryCopy Copy) GetCopy(object origin, Func<TemporaryCopy> create)
    {
        lock (Gate)
        {
            int index = Copies.FindIndex(copy => copy.Origin.Equals(origin));
            if (index >= 0)
            {
                var known = Copies[index];
                Copies.RemoveAt(index);
                Copies.Insert(0, known);
                return (OpenOnDisk(known.Path), known);
            }
        }

        var created = create();
        lock (Gate)
        {
            Copies.Insert(0, created);
            while (Copies.Count > MaxCopies || (Copies.Count > MinCopies && Copies.Sum(copy => copy.Size) > MaxCopiedBytes)) RemoveCopy(Copies.Count - 1);

            return (OpenOnDisk(created.Path), created);
        }
    }

    private static void RemoveCopy(int index)
    {
        // An archive that was opened still needs its copy, and lets go of it at its own end.
        var copy = Copies[index];
        Copies.RemoveAt(index);
        if (!copy.IsArchive) copy.Dispose();
    }

    private static SafeFileHandle OpenOnDisk(string path) =>
        File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
}
