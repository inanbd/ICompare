using ICompare.Core.Text;
using Microsoft.Win32.SafeHandles;

namespace ICompare.Core.Archives;

/// <summary>
/// Finds files by path, also those in archives: C:\a.zip\folder\file.txt is a file in the archive C:\a.zip, and
/// C:\a.zip\b.7z\file.txt is one in an archive in an archive.
/// </summary>
public static class ArchivePath
{
    // Finding out how to show a file and opening it are separate steps, and unpacking the file each time would be slow.
    private const int MaxCopies = 16;
    private const int MinCopies = 3;
    private const long MaxCopiedBytes = 1024L * 1024 * 1024;

    private static readonly char[] Separators = ['\\', '/'];
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, WeakReference<Archive>> Archives = new(StringComparer.OrdinalIgnoreCase);

    // The latest one comes first. Each keeps its archive alive.
    private static readonly List<Copy> Copies = [];

    /// <summary>True if a path leads to something in an archive. That can be read, but not changed.</summary>
    public static bool IsInside(string path) => Split(path) is not null;

    /// <summary>The file or folder that Explorer can show: the path itself, or the archive that it leads into.</summary>
    public static string GetPathOnDisk(string path) => Split(path)?.Archive ?? path;

    /// <summary>True if a path leads to a folder, on disk or in an archive.</summary>
    public static bool IsFolder(string path)
    {
        if (Directory.Exists(path)) return true;
        try
        {
            return Split(path) is { } inside && Find(inside, default).Item.IsFolder;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>True if a path leads to a file, on disk or in an archive.</summary>
    public static bool IsFile(string path)
    {
        if (File.Exists(path)) return true;
        try
        {
            return Split(path) is { } inside && !Find(inside, default).Item.IsFolder;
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

    /// <summary>Opens a file for reading. One from an archive is a temporary copy that vanishes when it is closed.</summary>
    /// <exception cref="IOException">There is no such file, or it cannot be unpacked.</exception>
    public static SafeFileHandle OpenFile(string path, CancellationToken cancellationToken = default)
    {
        if (Split(path) is not { } inside) return OpenOnDisk(path);
        try
        {
            var (archive, file) = Find(inside, cancellationToken);
            if (file.IsFolder) throw new IOException($"'{path}' is a folder.");
            return GetCopy(archive, file, cancellationToken).Handle;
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
        if (Split(path) is not { } inside)
        {
            var opened = OpenArchive(path, cancellationToken);
            return (opened, opened.Root);
        }

        var (archive, item) = Find(inside, cancellationToken);
        return item.IsFolder ? (archive, item) : Enter(archive, item, cancellationToken);
    }

    /// <summary>Tells when a file in an archive has another version. Returns null if there is no such file.</summary>
    internal static FileStamp? ReadStamp(string path)
    {
        try
        {
            if (Split(path) is not { } inside) return null;
            var file = Find(inside, default).Item;
            return file.IsFolder ? null : new FileStamp(file.Details.Size, file.Details.ModifiedUtc);
        }
        catch (Exception e) when (e is NotSupportedException or FileNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Splits a path after the first archive, or returns null if it does not lead into one.</summary>
    private static (string Archive, string Inside)? Split(string path)
    {
        if (path.Length == 0 || NoFile.Is(path) || path.Contains('\0') || Path.Exists(path)) return null;
        if (!Path.IsPathFullyQualified(path)) path = Path.GetFullPath(path);
        for (string? parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent))
        {
            if (File.Exists(parent)) return (parent, path[parent.Length..]);
            if (Directory.Exists(parent)) return null;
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
        var (handle, copy) = GetCopy(outer, file, cancellationToken);
        handle.Dispose();
        try
        {
            var archive = OpenArchive(copy.Path, cancellationToken);
            archive.Copy = copy;
            return (archive, archive.Root);
        }
        catch (NotSupportedException e)
        {
            throw new NotSupportedException(e.Message.Replace(Path.GetFileName(copy.Path), file.Name, StringComparison.Ordinal), e);
        }
    }

    private static Archive OpenArchive(string path, CancellationToken cancellationToken)
    {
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

    private static (SafeFileHandle Handle, Copy Copy) GetCopy(Archive archive, ArchiveNode file, CancellationToken cancellationToken)
    {
        lock (Gate)
        {
            int index = Copies.FindIndex(copy => copy.File == file);
            if (index >= 0)
            {
                var known = Copies[index];
                Copies.RemoveAt(index);
                Copies.Insert(0, known);
                return (OpenOnDisk(known.Path), known);
            }
        }

        var created = Copy.Create(archive, file, cancellationToken);
        lock (Gate)
        {
            Copies.Insert(0, created);
            while (Copies.Count > MaxCopies || (Copies.Count > MinCopies && Copies.Sum(copy => copy.File.Details.Size) > MaxCopiedBytes))
            {
                // An archive in an archive still needs its copy, and lets go of it at its own end.
                var oldest = Copies[^1];
                Copies.RemoveAt(Copies.Count - 1);
                if (!oldest.IsArchive) oldest.Dispose();
            }

            return (OpenOnDisk(created.Path), created);
        }
    }

    private static SafeFileHandle OpenOnDisk(string path) =>
        File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
}
