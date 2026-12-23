namespace ICompare.Core.Tables;

/// <summary>Cuts a row into cells and removes the quotes. Can be used again for the next row.</summary>
/// <remarks>
/// A quote at the start of a cell protects separators and line breaks up to the next single quote. Quotes anywhere
/// else, as in <c>5" pipe</c>, have no meaning. This is what Excel does too.
/// </remarks>
internal sealed class CellList
{
    private char[] _text = new char[1024];
    private int[] _ends = new int[32];

    public int Count { get; private set; }

    /// <summary>All cells without anything between them.</summary>
    public ReadOnlySpan<char> Text => _text.AsSpan(0, Count == 0 ? 0 : _ends[Count - 1]);

    /// <summary>The text of a cell. Rows can be shorter than others, and what is missing is empty.</summary>
    public ReadOnlySpan<char> this[int index]
    {
        get
        {
            if (index >= Count) return default;
            int start = index == 0 ? 0 : _ends[index - 1];
            return _text.AsSpan(start, _ends[index] - start);
        }
    }

    public void Parse(ReadOnlySpan<char> row, char separator)
    {
        if (_text.Length < row.Length) _text = new char[row.Length * 2];
        Count = 0;
        int length = 0;
        while (true)
        {
            if (row is ['"', ..])
            {
                row = row[1..];
                while (true)
                {
                    int quote = row.IndexOf('"');
                    Append(quote < 0 ? row : row[..quote], ref length, isQuoted: true);
                    row = quote < 0 ? default : row[(quote + 1)..];
                    if (row is not ['"', ..]) break;

                    // Two quotes stand for one.
                    _text[length++] = '"';
                    row = row[1..];
                }
            }

            int end = row.IndexOf(separator);
            Append(end < 0 ? row : row[..end], ref length, isQuoted: false);
            if (Count == _ends.Length) Array.Resize(ref _ends, Count * 2);
            _ends[Count++] = length;
            if (end < 0) return;
            row = row[(end + 1)..];
        }
    }

    public string[] ToArray()
    {
        var cells = new string[Count];
        for (int i = 0; i < cells.Length; i++) cells[i] = this[i].ToString();
        return cells;
    }

    /// <summary>Tells if a line ends inside of a quoted cell, so that the row goes on in the next line.</summary>
    /// <typeparam name="T">Characters, or bytes of an encoding that has the same ones as ASCII.</typeparam>
    /// <param name="startsInQuotes">True if the line before ended like that.</param>
    public static bool EndsInQuotes<T>(ReadOnlySpan<T> line, T separator, T quote, bool startsInQuotes) where T : unmanaged, IEquatable<T>
    {
        if (!line.Contains(quote)) return startsInQuotes;
        bool isQuoted = startsInQuotes;
        if (!isQuoted && line[0].Equals(quote))
        {
            isQuoted = true;
            line = line[1..];
        }

        while (true)
        {
            if (isQuoted)
            {
                int end = line.IndexOf(quote);
                if (end < 0) return true;
                line = line[(end + 1)..];
                if (!line.IsEmpty && line[0].Equals(quote))
                {
                    line = line[1..];
                    continue;
                }

                isQuoted = false;
            }

            int next = line.IndexOf(separator);
            if (next < 0) return false;
            line = line[(next + 1)..];
            if (line.IsEmpty || !line[0].Equals(quote)) continue;
            isQuoted = true;
            line = line[1..];
        }
    }

    private void Append(ReadOnlySpan<char> part, ref int length, bool isQuoted)
    {
        var output = _text.AsSpan(length);
        if (isQuoted && part.Contains('\r'))
        {
            // Whether lines end like in Windows or in Unix is not a difference between cells.
            for (int i = 0, written = 0; i < part.Length; i++)
            {
                if (part[i] == '\r' && i + 1 < part.Length && part[i + 1] == '\n') continue;
                output[written++] = part[i];
                length++;
            }

            return;
        }

        part.CopyTo(output);
        length += part.Length;
    }
}
