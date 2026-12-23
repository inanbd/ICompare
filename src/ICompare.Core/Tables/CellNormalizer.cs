using System.Globalization;
using System.IO.Hashing;
using System.Runtime.InteropServices;

namespace ICompare.Core.Tables;

/// <summary>Brings cells that count as equal into the same form. Each thread needs its own instance.</summary>
internal sealed class CellNormalizer(TableOptions options, bool hasDecimalCommas)
{
    private const int MaxNumberLength = 64;

    private readonly char[] _number = new char[MaxNumberLength];
    private char[] _buffer = new char[256];

    public static bool IsNumber(ReadOnlySpan<char> cell) =>
        double.TryParse(cell, NumberStyles.Float, CultureInfo.InvariantCulture, out _)
        || double.TryParse(cell, NumberStyles.Float, CultureInfo.GetCultureInfo("de-DE"), out _);

    /// <summary>The hash of some cells of a row.</summary>
    public ulong Hash(CellList cells, int[] columns)
    {
        int length = 0;
        foreach (int column in columns)
        {
            var cell = Normalize(cells[column], ref length);

            // Cells must not be able to pass text on to their neighbours.
            _buffer[length++] = (char)cell;
            _buffer[length++] = (char)(cell >> 16);
        }

        return XxHash3.HashToUInt64(MemoryMarshal.AsBytes(_buffer.AsSpan(0, length)));
    }

    public string Normalize(string cell)
    {
        int length = 0;
        Normalize(cell, ref length);
        return new string(_buffer, 0, length);
    }

    /// <summary>Adds a cell to the buffer, with space for two more characters. Returns its length.</summary>
    private int Normalize(ReadOnlySpan<char> cell, ref int length)
    {
        int needed = length + Math.Max(cell.Length, MaxNumberLength) + 2;
        if (_buffer.Length < needed) Array.Resize(ref _buffer, needed * 2);
        var output = _buffer.AsSpan(length);
        int written;
        if (options.ComparesNumbersByValue && TryNormalizeNumber(cell, output, out written))
        {
        }
        else if (options.IgnoreCase)
        {
            written = cell.ToUpperInvariant(output);
        }
        else
        {
            cell.CopyTo(output);
            written = cell.Length;
        }

        length += written;
        return written;
    }

    private bool TryNormalizeNumber(ReadOnlySpan<char> cell, Span<char> output, out int written)
    {
        written = 0;
        cell = cell.Trim();
        if (cell.Length is 0 or > MaxNumberLength || !(char.IsAsciiDigit(cell[0]) || cell[0] is '-' or '+' or '.' or ',')) return false;
        if (hasDecimalCommas && cell.Count(',') == 1 && !cell.Contains('.'))
        {
            cell.CopyTo(_number);
            var copy = _number.AsSpan(0, cell.Length);
            copy.Replace(',', '.');
            cell = copy;
        }

        // Dividing by a one with many zeros drops the zeros at the end.
        if (decimal.TryParse(cell, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out decimal value))
            return (value / 1.0000000000000000000000000000m).TryFormat(output, out written, default, CultureInfo.InvariantCulture);
        return double.TryParse(cell, NumberStyles.Float, CultureInfo.InvariantCulture, out double large)
            && double.IsFinite(large) && large.TryFormat(output, out written, default, CultureInfo.InvariantCulture);
    }
}
