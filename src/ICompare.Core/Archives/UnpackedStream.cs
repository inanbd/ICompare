using System.IO.Hashing;

namespace ICompare.Core.Archives;

/// <summary>
/// The contents of a file in an archive. Every error becomes an <see cref="IOException"/> that says what is wrong, and
/// the end is only reached if size and checksum are as promised.
/// </summary>
internal sealed class UnpackedStream : ReadStream
{
    private const int SkipSize = 64 * 1024;

    private readonly ArchiveNode _file;
    private readonly Stream _unpacked;
    private readonly Crc32? _checksum;
    private IOException? _problem;
    private long _position;

    /// <param name="unpacked">Can go on after the end of the file.</param>
    public UnpackedStream(ArchiveNode file, Stream unpacked)
    {
        (_file, _unpacked) = (file, unpacked);
        if (file.Details.Checksum is not null) _checksum = new Crc32();
    }

    /// <summary>Makes a stream that fails as soon as it is read.</summary>
    public UnpackedStream(ArchiveNode file, IOException problem)
        : this(file, Null) => _problem = problem;

    /// <summary>What to close together with this stream, in this order.</summary>
    public IReadOnlyList<IDisposable> Owned { get; set; } = [];

    public override long Length => _file.Details.Size;

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override int Read(Span<byte> buffer) => Read(buffer.Length, buffer, null, 0);

    // Most decoders work with arrays, and would have to copy everything otherwise.
    public override int Read(byte[] buffer, int offset, int count) => Read(count, buffer.AsSpan(offset, count), buffer, offset);

    /// <summary>Unpacks what was not read, because the next file comes after it.</summary>
    /// <returns>Null, or why this was not possible.</returns>
    public IOException? Finish(CancellationToken cancellationToken)
    {
        var buffer = new byte[Math.Min(SkipSize, Length - _position)];
        try
        {
            do cancellationToken.ThrowIfCancellationRequested();
            while (_position < Length && Read(buffer, 0, buffer.Length) > 0);
            return null;
        }
        catch (IOException e)
        {
            return e;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var owned in Owned) owned.Dispose();
        }

        base.Dispose(disposing);
    }

    private int Read(int count, Span<byte> buffer, byte[]? array, int offset)
    {
        if (_problem is not null) throw new IOException(_problem.Message, _problem);
        count = (int)Math.Min(count, Length - _position);
        if (count == 0) return 0;
        try
        {
            int read = array is null ? _unpacked.Read(buffer[..count]) : _unpacked.Read(array, offset, count);
            if (read <= 0) throw new EndOfStreamException();
            _checksum?.Append(buffer[..read]);
            _position += read;
            if (_position == Length && _checksum is not null && _checksum.GetCurrentHashAsUInt32() != _file.Details.Checksum) throw new InvalidDataException();
            return read;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _problem = Archive.Explain(e);
            throw _problem;
        }
    }
}
