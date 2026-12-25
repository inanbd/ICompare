using System.Collections.Concurrent;
using ICompare.Core.Folders;

namespace ICompare.Core.Servers;

/// <summary>
/// New files that wait on this computer. Some servers have no use for temporary files: a cloud keeps versions and shared
/// links only if a file is replaced directly, and others cannot rename at all. Such a file is sent in one go under its
/// real name, as soon as that is known.
/// </summary>
internal sealed class PendingFiles : IDisposable
{
    /// <summary>Files up to this size wait in memory.</summary>
    private const int SmallFile = 1024 * 1024;

    private readonly ConcurrentDictionary<string, PendingFile> _files = new(StringComparer.Ordinal);

    /// <summary>Keeps the contents of a file until its real name is known.</summary>
    public void Add(string path, Stream contents, long length, DateTime? modifiedUtc, Action<long>? written, CancellationToken cancellationToken)
    {
        Stream copy = length <= SmallFile ? new MemoryStream() : new FileStream(
            Path.Combine(Path.GetTempPath(), $"icompare-{Guid.NewGuid():N}.tmp"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, SmallFile, FileOptions.DeleteOnClose);
        try
        {
            byte[] buffer = new byte[128 * 1024];
            while (contents.Read(buffer) is > 0 and var count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                copy.Write(buffer, 0, count);
            }
        }
        catch
        {
            copy.Dispose();
            throw;
        }

        copy.Position = 0;
        _files[path] = new PendingFile(copy, modifiedUtc, written, cancellationToken);
    }

    /// <summary>Returns null if no such file waits.</summary>
    public FileDetails? Find(string path) =>
        _files.TryGetValue(path, out var file) ? new FileDetails(file.Contents.Length, (file.ModifiedUtc ?? DateTime.UtcNow).Ticks, FileAttributes.Normal) : null;

    /// <summary>Takes a file out to send it. Whoever gets it has to dispose it.</summary>
    public PendingFile? Take(string path) => _files.TryRemove(path, out var file) ? file : null;

    public void Dispose()
    {
        foreach (string path in _files.Keys) Take(path)?.Dispose();
    }
}

/// <param name="Written">Called while the file is sent.</param>
/// <param name="Token">Stops sending it.</param>
internal sealed record PendingFile(Stream Contents, DateTime? ModifiedUtc, Action<long>? Written, CancellationToken Token) : IDisposable
{
    public void Dispose() => Contents.Dispose();
}
