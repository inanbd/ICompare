namespace ICompare.Core.Text;

/// <summary>Thrown when a file is modified by another program while it is being compared.</summary>
public sealed class SourceChangedException(string message, bool canOverwrite = false) : IOException(message)
{
    /// <summary>
    /// True if the opened version is still intact, so saving over the newer file is safe. False if the bytes
    /// were changed in place; the comparison then no longer describes the file and must be reloaded.
    /// </summary>
    public bool CanOverwrite { get; } = canOverwrite;
}

/// <summary>Size and modification time, used to notice that another program changed a file.</summary>
public readonly record struct FileStamp(long Length, DateTime ModifiedUtc)
{
    /// <summary>Returns null if the file does not exist.</summary>
    public static FileStamp? Read(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? new FileStamp(info.Length, info.LastWriteTimeUtc) : null;
    }
}

/// <summary>Random access to an immutable run of bytes. Implementations are safe for concurrent reads.</summary>
public abstract class ByteSource : IDisposable
{
    public abstract long Length { get; }

    /// <summary>Fills <paramref name="buffer"/> completely, starting at <paramref name="offset"/>.</summary>
    public abstract void Read(long offset, Span<byte> buffer);

    /// <summary>False if the bytes that were opened have since been modified in place.</summary>
    public virtual bool IsIntact => true;

    public virtual void Dispose() { }
}

/// <summary>
/// Reads a file with positional reads. Memory mapping is avoided on purpose: a dropped network drive
/// would then crash the process instead of raising an IOException, and a mapped file cannot be saved
/// by other programs while it is open here.
/// </summary>
public sealed class FileByteSource : ByteSource
{
    private readonly Microsoft.Win32.SafeHandles.SafeFileHandle _handle;

    public FileByteSource(string path)
    {
        Path = System.IO.Path.GetFullPath(path);
        _handle = File.OpenHandle(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            Length = RandomAccess.GetLength(_handle);
            Stamp = new FileStamp(Length, File.GetLastWriteTimeUtc(_handle));
        }
        catch
        {
            _handle.Dispose();
            throw;
        }
    }

    public string Path { get; }

    public override long Length { get; }

    public FileStamp Stamp { get; }

    public override void Read(long offset, Span<byte> buffer)
    {
        while (!buffer.IsEmpty)
        {
            int read = RandomAccess.Read(_handle, buffer, offset);
            if (read == 0)
            {
                throw new SourceChangedException($"'{Path}' became shorter while it was being read.");
            }

            offset += read;
            buffer = buffer[read..];
        }
    }

    /// <remarks>
    /// This asks the open handle, not the path. Programs that save by swapping in a new file leave the
    /// opened version readable, while programs that rewrite the file in place do not.
    /// </remarks>
    public override bool IsIntact =>
        RandomAccess.GetLength(_handle) == Stamp.Length && File.GetLastWriteTimeUtc(_handle) == Stamp.ModifiedUtc;

    public override void Dispose() => _handle.Dispose();
}

/// <summary>Bytes held in memory.</summary>
public sealed class MemoryByteSource(ReadOnlyMemory<byte> data) : ByteSource
{
    public override long Length => data.Length;

    public override void Read(long offset, Span<byte> buffer) =>
        data.Span.Slice(checked((int)offset), buffer.Length).CopyTo(buffer);
}
