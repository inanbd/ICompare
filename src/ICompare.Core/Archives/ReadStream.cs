using Microsoft.Win32.SafeHandles;

namespace ICompare.Core.Archives;

/// <summary>What streams have in common that can only be read from start to end.</summary>
internal abstract class ReadStream : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public abstract override int Read(Span<byte> buffer);

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Flush()
    {
    }
}

/// <summary>A part of a file. Closes the file at the end.</summary>
internal sealed class FileSection(SafeFileHandle file, long start, long length) : ReadStream
{
    private long _offset;

    public override int Read(Span<byte> buffer)
    {
        long left = length - _offset;
        if (buffer.Length > left) buffer = buffer[..(int)left];
        if (buffer.IsEmpty) return 0;
        int count = RandomAccess.Read(file, buffer, start + _offset);
        _offset += count;
        return count;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) file.Dispose();
        base.Dispose(disposing);
    }
}
