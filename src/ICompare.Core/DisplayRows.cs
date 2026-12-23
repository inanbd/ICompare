using System.Text;
using ICompare.Core.Diff;
using ICompare.Core.Text;

namespace ICompare.Core;

/// <summary>A line prepared for drawing: tabs are expanded and control characters are visible.</summary>
public sealed class DisplayLine
{
    private const int TabWidth = 4;

    private readonly int[]? _columns; // Column of each character and of the end. Null if it equals the index.

    /// <param name="text">The original line, or its beginning.</param>
    /// <param name="highlights">Ranges of <paramref name="text"/> that differ from the other side.</param>
    /// <param name="isCut">True if the line goes on after <paramref name="text"/>.</param>
    public DisplayLine(string text, IReadOnlyList<TextSpan> highlights, bool isCut = false)
    {
        Length = text.Length;
        IsUniform = true;
        var output = new StringBuilder(text.Length + 2);
        if (text.Contains('\t')) _columns = new int[text.Length + 1];
        for (int i = 0; i < text.Length; i++)
        {
            if (_columns is not null) _columns[i] = output.Length;
            char c = text[i];
            if (c == '\t')
            {
                output.Append(' ', TabWidth - output.Length % TabWidth);
            }
            else if (c < ' ')
            {
                output.Append((char)('\u2400' + c));
                IsUniform = false;
            }
            else
            {
                output.Append(c);

                // Past Latin Extended-A, common programming fonts fall back to fonts with other widths.
                if (c >= 0x180 || c is >= '\x7F' and < '\xA0' or '\xAD') IsUniform = false;
            }
        }

        if (_columns is not null) _columns[^1] = output.Length;
        if (isCut) output.Append(" …");
        Text = output.ToString();
        Highlights = highlights.Select(ToColumns).ToArray();
    }

    /// <summary>What to draw. Positions in it are called columns.</summary>
    public string Text { get; }

    /// <summary>Number of characters in the original text.</summary>
    public int Length { get; }

    /// <summary>Ranges of <see cref="Text"/> that differ from the other side.</summary>
    public IReadOnlyList<TextSpan> Highlights { get; }

    /// <summary>True if every character is one cell wide in a monospaced font.</summary>
    public bool IsUniform { get; }

    public int ToColumn(int index) => _columns is null ? Math.Min(index, Length) : _columns[Math.Min(index, Length)];

    /// <summary>The character boundary closest to a column.</summary>
    public int ToIndex(int column)
    {
        if (_columns is null) return Math.Clamp(column, 0, Length);
        int index = Array.BinarySearch(_columns, column);
        if (index >= 0) return index;
        index = ~index;
        if (index > Length) return Length;
        return index > 0 && column - _columns[index - 1] < _columns[index] - column ? index - 1 : index;
    }

    public TextSpan ToColumns(TextSpan span) => new(ToColumn(span.Start), ToColumn(span.End) - ToColumn(span.Start));
}

/// <summary>One row of the side-by-side view. A side is null where only the other side has a line.</summary>
public sealed record DisplayRow(DiffRow Row, DisplayLine? Left, DisplayLine? Right)
{
    public DisplayLine? GetLine(CompareSide side) => side == CompareSide.Left ? Left : Right;
}

/// <summary>Loads and caches the rows that are on screen. Create a new instance when the session changes.</summary>
public sealed class DisplayRows(TextCompareSession session)
{
    /// <summary>Only this much of a line is shown, so a file with a single gigantic line stays usable.</summary>
    public const int MaxLineBytes = 32 * 1024;

    private const int MaxCachedRows = 1000;

    private readonly Dictionary<long, DisplayRow> _cache = [];

    public DisplayRow this[long index]
    {
        get
        {
            if (_cache.TryGetValue(index, out var cached)) return cached;
            if (_cache.Count >= MaxCachedRows) _cache.Clear();
            return _cache[index] = Load(session.Rows[index]);
        }
    }

    private DisplayRow Load(DiffRow row)
    {
        try
        {
            string? left = GetText(session.Left, row.LeftLine, out bool leftIsCut);
            string? right = GetText(session.Right, row.RightLine, out bool rightIsCut);
            var (leftSpans, rightSpans) = row.Kind == RowKind.Changed
                ? InlineDiff.Compare(left!, right!, session.Options)
                : ([], []);
            return new DisplayRow(
                row,
                left is null ? null : new DisplayLine(left, leftSpans, leftIsCut),
                right is null ? null : new DisplayLine(right, rightSpans, rightIsCut));
        }
        catch (IOException e)
        {
            // Drawing must not fail because a network drive went away.
            var message = new DisplayLine($"[{e.Message}]", []);
            return new DisplayRow(row, row.LeftLine < 0 ? null : message, row.RightLine < 0 ? null : message);
        }
    }

    private static string? GetText(TextDocument document, int line, out bool isCut)
    {
        isCut = line >= 0 && document.GetLineLength(line) > MaxLineBytes;
        return line < 0 ? null : document.GetLineText(line, MaxLineBytes);
    }
}
