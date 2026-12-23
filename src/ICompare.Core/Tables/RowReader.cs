using System.Buffers;
using ICompare.Core.Text;

namespace ICompare.Core.Tables;

/// <summary>
/// Reads the rows of a table. Fast in ascending order, because it reads ahead. Not thread-safe: each worker uses its
/// own instance.
/// </summary>
internal sealed class RowReader(TextSource source, char separator) : IDisposable
{
    private const int WindowSize = 1024 * 1024;

    /// <summary>A file with longer rows is not a table, but for example a program on a single line.</summary>
    private const int MaxRowSize = 64 * WindowSize;

    private byte[] _window = ArrayPool<byte>.Shared.Rent(WindowSize);
    private char[] _chars = ArrayPool<char>.Shared.Rent(4096);
    private long _windowStart;
    private int _windowLength;

    /// <summary>The cells of the row that was read last.</summary>
    public CellList Cells { get; } = new();

    /// <summary>Reads a row into <see cref="Cells"/>.</summary>
    /// <param name="end">Where the last row of interest ends, so that nothing after it is read.</param>
    public void Read((long Start, long End) row, long end = long.MaxValue) => Cells.Parse(GetChars(row.Start, row.End, end), separator);

    public bool EndsInQuotes(in LineBounds line, bool startsInQuotes) => source.Format.CodeUnitSize == 1
        ? CellList.EndsInQuotes(GetBytes(line.Start, line.End), (byte)separator, (byte)'"', startsInQuotes)
        : CellList.EndsInQuotes(GetChars(line.Start, line.End), separator, '"', startsInQuotes);

    /// <summary>True if there is a quote between two places in the file.</summary>
    public bool HasQuotes(long start, long end)
    {
        for (; start < end; start += WindowSize)
        {
            if (GetBytes(start, Math.Min(end, start + WindowSize)).Contains((byte)'"')) return true;
        }

        return false;
    }

    public void Dispose()
    {
        ArrayPool<byte>.Shared.Return(_window);
        ArrayPool<char>.Shared.Return(_chars);
    }

    private ReadOnlySpan<char> GetChars(long start, long end, long readLimit = long.MaxValue)
    {
        var bytes = GetBytes(start, end, readLimit);
        int size = source.Format.Encoding.GetMaxCharCount(bytes.Length);
        if (_chars.Length < size)
        {
            ArrayPool<char>.Shared.Return(_chars);
            _chars = ArrayPool<char>.Shared.Rent(size);
        }

        return _chars.AsSpan(0, source.Format.Encoding.GetChars(bytes, _chars));
    }

    private ReadOnlySpan<byte> GetBytes(long start, long end, long readLimit = long.MaxValue)
    {
        if (end - start > MaxRowSize) throw new NotSupportedException("The rows are too long for a table.");
        int length = (int)(end - start);
        if (start < _windowStart || end > _windowStart + _windowLength)
        {
            _windowLength = 0;
            if (_window.Length < length)
            {
                ArrayPool<byte>.Shared.Return(_window);
                _window = ArrayPool<byte>.Shared.Rent(length);
            }

            int size = (int)Math.Min(Math.Max(length, WindowSize), Math.Max(end, Math.Min(readLimit, source.Bytes.Length)) - start);
            source.Bytes.Read(start, _window.AsSpan(0, size));
            _windowStart = start;
            _windowLength = size;
        }

        return _window.AsSpan((int)(start - _windowStart), length);
    }
}
