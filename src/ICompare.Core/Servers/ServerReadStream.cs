using System.Buffers;
using Tmds.Ssh;

namespace ICompare.Core.Servers;

/// <summary>
/// Reads a file on a server from start to end. Several parts are requested ahead of time, because every answer takes a
/// while to arrive, however fast the connection is.
/// </summary>
internal sealed class ServerReadStream : Stream
{
    /// <summary>Servers answer with at most 32 KB at a time, and a bit of that is not for the contents.</summary>
    internal const int BlockSize = 32_000;

    /// <summary>How many blocks are on their way at the same time. At 100 ms per answer that still makes 40 MB a second.</summary>
    internal const int MaxPending = 128;

    private readonly SftpFile _file;
    private readonly Func<Exception, Exception> _explain;
    private readonly CancellationToken _cancellationToken;
    private readonly Queue<(Task<int> Read, byte[] Buffer, long End)> _pending = new();
    private long _length;
    private byte[]? _current;
    private int _offset;
    private int _count;
    private long _next;
    private long _position;
    private int _window = 4;
    private bool _isDisposed;

    private ServerReadStream(SftpFile file, Func<Exception, Exception> explain, CancellationToken cancellationToken) =>
        (_file, _explain, _cancellationToken) = (file, explain, cancellationToken);

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    /// <summary>The length when the file was opened.</summary>
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    /// <summary>Takes an open file, and closes it at the end.</summary>
    /// <param name="explain">Makes errors understandable.</param>
    public static async Task<ServerReadStream> OpenAsync(SftpFile file, Func<Exception, Exception> explain, CancellationToken cancellationToken)
    {
        var stream = new ServerReadStream(file, explain, cancellationToken);
        try
        {
            // Most files are small, so ask for the first block without knowing the length yet.
            stream.Request(BlockSize);
            stream._length = (await file.GetAttributesAsync(cancellationToken).ConfigureAwait(false)).Length;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty || (_offset == _count && !Advance())) return 0;
        int count = Math.Min(buffer.Length, _count - _offset);
        _current.AsSpan(_offset, count).CopyTo(buffer);
        _offset += count;
        _position += count;
        return count;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (!disposing || _isDisposed) return;
        _isDisposed = true;

        // Blocks that are still on their way are not returned to the pool, because they will be written to.
        if (_current is not null) ArrayPool<byte>.Shared.Return(_current);
        _current = null;
        _file.Dispose();
    }

    /// <summary>Goes to the next block. Returns false at the end of the file.</summary>
    private bool Advance()
    {
        while (_pending.Count < _window && _next < _length) Request((int)Math.Min(BlockSize, _length - _next));

        // Many files are different right at the start, and small ones need no more anyway.
        _window = Math.Min(_window * 2, MaxPending);
        if (!_pending.TryDequeue(out var block)) return false;
        try
        {
            _count = block.Read.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            _cancellationToken.ThrowIfCancellationRequested(); // With the right token.
            throw;
        }
        catch (Exception e)
        {
            throw _explain(e);
        }

        _offset = 0;
        if (_current is not null) ArrayPool<byte>.Shared.Return(_current);
        _current = block.Buffer;
        if (_position + _count < Math.Min(block.End, _length)) throw new IOException("The file became shorter while it was being read.");
        return _count > 0;
    }

    private void Request(int size)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BlockSize);
        _pending.Enqueue((ReadBlockAsync(buffer, _next, size), buffer, _next + size));
        _next += size;
    }

    /// <summary>Servers may answer with less than what was asked for.</summary>
    private async Task<int> ReadBlockAsync(byte[] buffer, long offset, int size)
    {
        int total = 0;
        while (total < size)
        {
            int count = await _file.ReadAtAsync(buffer.AsMemory(total, size - total), offset + total, _cancellationToken).ConfigureAwait(false);
            if (count == 0) break;
            total += count;
        }

        return total;
    }
}
