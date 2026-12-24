using ICompare.Core.Archives;
using Microsoft.Win32.SafeHandles;

namespace ICompare.Core;

/// <summary>
/// A file from an archive or a server in the folder for temporary files. Windows deletes it when it is closed, even if
/// the program crashes. Those who have opened it can go on reading.
/// </summary>
internal sealed class TemporaryCopy : IDisposable
{
    private readonly SafeFileHandle _handle;

    private TemporaryCopy(object origin, string path, long size, SafeFileHandle handle) => (Origin, Path, Size, _handle) = (origin, path, size, handle);

    /// <summary>What this is a copy of. Another version of the same file is not equal.</summary>
    public object Origin { get; }

    public string Path { get; }

    public long Size { get; }

    /// <summary>True if the copy was opened as an archive, which needs it until the end.</summary>
    public bool IsArchive { get; set; }

    /// <param name="origin">Must have a value for equality that changes together with the file.</param>
    /// <param name="modifiedUtc">The date of the original, which the copy gets too.</param>
    /// <param name="archivePath">The archive on disk that the file comes from, or null.</param>
    /// <param name="written">Called with the number of bytes written since the last call.</param>
    public static TemporaryCopy Create(
        object origin, Stream contents, long size, DateTime modifiedUtc, string? archivePath, Action<long>? written, CancellationToken cancellationToken)
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"icompare-{Guid.NewGuid():N}.tmp");
        var handle = File.OpenHandle(
            path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, FileOptions.DeleteOnClose, Unpacker.GetPreallocationSize(size));
        try
        {
            Unpacker.Write(contents, handle, written, cancellationToken);
            Unpacker.CopyOrigin(archivePath, path);
            File.SetLastWriteTimeUtc(handle, modifiedUtc);
            return new TemporaryCopy(origin, path, size, handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public void Dispose() => _handle.Dispose();
}
