using System.Buffers;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using ICompare.Core.Text;

namespace ICompare.Core.Diff;

/// <summary>
/// Reads the lines of one source in roughly ascending order through a sliding window.
/// Not thread-safe: each worker uses its own instance.
/// </summary>
internal sealed class LineReader : IDisposable
{
    internal const int WindowSize = 1024 * 1024;

    private readonly TextSource _source;
    private readonly LineNormalizer _normalizer;
    private readonly byte[] _window = ArrayPool<byte>.Shared.Rent(WindowSize);
    private readonly char[] _chars;
    private long _windowStart;
    private int _windowLength;

    public LineReader(TextSource source, CompareOptions options)
    {
        _source = source;
        _normalizer = new LineNormalizer(options);
        _chars = ArrayPool<char>.Shared.Rent(source.Format.Encoding.GetMaxCharCount(WindowSize));
    }

    /// <summary>No bytes past this offset are needed, so do not read ahead further than that.</summary>
    public long ReadLimit { get; set; } = long.MaxValue;

    /// <summary>True if the line is small enough for <see cref="GetBytes"/> and <see cref="GetNormalized"/>.</summary>
    public static bool FitsWindow(in LineBounds line) => line.Length <= WindowSize;

    /// <summary>The line's raw bytes, valid until the next call.</summary>
    public ReadOnlySpan<byte> GetBytes(in LineBounds line) => GetBytes(line.Start, (int)line.Length);

    /// <summary>The line's characters, valid until the next call.</summary>
    public ReadOnlySpan<char> GetChars(in LineBounds line) =>
        _chars.AsSpan(0, _source.Format.Encoding.GetChars(GetBytes(line), _chars));

    /// <summary>The line's significant characters, valid until the next call.</summary>
    public ReadOnlySpan<char> GetNormalized(in LineBounds line)
    {
        _normalizer.Reset();
        _normalizer.Append(GetChars(line));
        return _normalizer.Committed;
    }

    /// <summary>Feeds a line of any length to a hash, either as raw bytes or as significant characters.</summary>
    public void AppendTo(NonCryptographicHashAlgorithm hash, in LineBounds line, bool raw)
    {
        var decoder = raw ? null : _source.Format.Encoding.GetDecoder();
        _normalizer.Reset();
        for (long position = line.Start; position < line.End;)
        {
            int size = (int)Math.Min(WindowSize, line.End - position);
            var bytes = GetBytes(position, size);
            position += size;
            if (decoder is null)
            {
                hash.Append(bytes);
                continue;
            }

            int count = decoder.GetChars(bytes, _chars, flush: position == line.End);
            _normalizer.Append(_chars.AsSpan(0, count));
            hash.Append(MemoryMarshal.AsBytes(_normalizer.Committed));
            _normalizer.DropCommitted();
        }
    }

    public ReadOnlySpan<byte> GetBytes(long start, int length)
    {
        if (start < _windowStart || start + length > _windowStart + _windowLength)
        {
            _windowLength = 0;
            int size = (int)Math.Min(WindowSize, Math.Max(length, Math.Min(ReadLimit, _source.Bytes.Length) - start));
            _source.Bytes.Read(start, _window.AsSpan(0, size));
            _windowStart = start;
            _windowLength = size;
        }

        return _window.AsSpan((int)(start - _windowStart), length);
    }

    public void Dispose()
    {
        ArrayPool<byte>.Shared.Return(_window);
        ArrayPool<char>.Shared.Return(_chars);
    }
}
