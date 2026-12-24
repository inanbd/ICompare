using Microsoft.Win32.SafeHandles;

namespace ICompare.Core.Archives;

/// <summary>
/// An unpacked file in the folder for temporary files. Windows deletes it when it is closed, even if the program
/// crashes. Those who have opened it can go on reading.
/// </summary>
internal sealed class Copy : IDisposable
{
    private readonly SafeFileHandle _handle;

    private Copy(Archive archive, ArchiveNode file, string path, SafeFileHandle handle) => (Archive, File, Path, _handle) = (archive, file, path, handle);

    public Archive Archive { get; }

    public ArchiveNode File { get; }

    public string Path { get; }

    /// <summary>True if the copy was opened as an archive, which needs it until the end.</summary>
    public bool IsArchive { get; set; }

    public static Copy Create(Archive archive, ArchiveNode file, CancellationToken cancellationToken)
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"icompare-{Guid.NewGuid():N}.tmp");
        using var contents = archive.OpenRead(file, cancellationToken);
        var handle = System.IO.File.OpenHandle(
            path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, FileOptions.DeleteOnClose, Unpacker.GetPreallocationSize(file.Details.Size));
        try
        {
            Unpacker.Write(contents, handle, null, cancellationToken);
            Unpacker.CopyOrigin(archive.FilePath, path);
            System.IO.File.SetLastWriteTimeUtc(handle, file.Details.ModifiedUtc);
            return new Copy(archive, file, path, handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public void Dispose() => _handle.Dispose();
}
