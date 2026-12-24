using ICompare.Core.Servers;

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
        if (ServerPath.Is(path)) return AnyPath.ReadStamp(path);

        // A link has a size and date of its own, but it is the file behind it that is read and saved.
        var info = new FileInfo(path);
        if (info.LinkTarget is not null) info = new FileInfo(info.ResolveLinkTarget(returnFinalTarget: true)!.FullName);
        return info.Exists ? new FileStamp(info.Length, info.LastWriteTimeUtc) : AnyPath.ReadStamp(path);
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
/// Reads a file. Small files are loaded and closed at once, so other programs can replace them freely.
/// Large files stay open and are read on demand.
/// </summary>
/// <remarks>
/// Large files are not memory mapped on purpose: a dropped network drive would then crash the process
/// instead of raising an IOException.
/// </remarks>
public sealed class FileByteSource : ByteSource
{
    /// <summary>
    /// Files up to this size are held in memory. While a file is open, Windows does not let other programs
    /// rename a new version over it, which would get in the way of editors and Git.
    /// </summary>
    internal const int MaxLoadedSize = 16 * 1024 * 1024;

    private readonly Microsoft.Win32.SafeHandles.SafeFileHandle _handle;
    private readonly byte[]? _content;

    /// <param name="path">Can lead into an archive or to a server.</param>
    /// <param name="cancellationToken">Unpacking or downloading a large file can take a while.</param>
    public FileByteSource(string path, CancellationToken cancellationToken = default)
    {
        Path = AnyPath.GetFullPath(path);
        _handle = AnyPath.OpenFile(Path, cancellationToken);
        try
        {
            Length = RandomAccess.GetLength(_handle);
            Stamp = new FileStamp(Length, File.GetLastWriteTimeUtc(_handle));
            if (Length > MaxLoadedSize) return;

            var content = new byte[Length];
            ReadFile(0, content);
            if (!IsIntact) throw new SourceChangedException($"'{Path}' was modified while it was being read.");
            _content = content;
            _handle.Dispose();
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

    /// <remarks>
    /// This asks the open handle, not the path. Programs that save by swapping in a new file leave the
    /// opened version readable, while programs that rewrite the file in place do not.
    /// </remarks>
    public override bool IsIntact =>
        _content is not null
        || (RandomAccess.GetLength(_handle) == Stamp.Length && File.GetLastWriteTimeUtc(_handle) == Stamp.ModifiedUtc);

    public override void Read(long offset, Span<byte> buffer)
    {
        if (_content is null) ReadFile(offset, buffer);
        else _content.AsSpan((int)offset, buffer.Length).CopyTo(buffer);
    }

    public override void Dispose() => _handle.Dispose();

    private void ReadFile(long offset, Span<byte> buffer)
    {
        while (!buffer.IsEmpty)
        {
            int read = RandomAccess.Read(_handle, buffer, offset);
            if (read == 0) throw new SourceChangedException($"'{Path}' became shorter while it was being read.");
            offset += read;
            buffer = buffer[read..];
        }
    }
}

/// <summary>Bytes held in memory.</summary>
public sealed class MemoryByteSource(ReadOnlyMemory<byte> data) : ByteSource
{
    public override long Length => data.Length;

    public override void Read(long offset, Span<byte> buffer) =>
        data.Span.Slice(checked((int)offset), buffer.Length).CopyTo(buffer);
}
