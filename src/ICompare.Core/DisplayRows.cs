using System.Text;
using ICompare.Core.Diff;
using ICompare.Core.Text;

namespace ICompare.Core;

/// <summary>A line prepared for drawing: tabs are expanded and control characters are visible.</summary>
public sealed class DisplayLine
{
    private const int TabWidth = 4;
    private const string CellBorder = " │ ";

    private readonly int[]? _columns; // Column of each character and of the end. Null if it equals the index.
    private (int Width, TextSpan[] Parts)? _parts;

    /// <param name="text">The original line, or its beginning.</param>
    /// <param name="highlights">Ranges of <paramref name="text"/> that differ from the other side.</param>
    /// <param name="isCut">True if the line goes on after <paramref name="text"/>.</param>
    /// <param name="hasCells">True if tabs separate the cells of a table.</param>
    /// <param name="paleHighlights">Ranges that differ, but do not count.</param>
    public DisplayLine(
        string text, IReadOnlyList<TextSpan> highlights, bool isCut = false, bool hasCells = false, IReadOnlyList<TextSpan>? paleHighlights = null)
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
                if (hasCells) output.Append(CellBorder);
                else output.Append(' ', TabWidth - output.Length % TabWidth);
            }
            else if (c < ' ')
            {
                output.Append((char)('\u2400' + c));
                IsUniform = false;
            }
            else
            {
                output.Append(c);
                if (c >= '\x7F' && !IsUsual(c)) IsUniform = false;
            }
        }

        if (_columns is not null) _columns[^1] = output.Length;
        if (isCut) output.Append(" …");
        Text = output.ToString();
        Highlights = highlights.Select(ToColumns).ToArray();
        PaleHighlights = paleHighlights?.Select(ToColumns).ToArray() ?? [];
    }

    /// <summary>What to draw. Positions in it are called columns.</summary>
    public string Text { get; }

    /// <summary>Number of characters in the original text.</summary>
    public int Length { get; }

    /// <summary>Ranges of <see cref="Text"/> that differ from the other side.</summary>
    public IReadOnlyList<TextSpan> Highlights { get; }

    /// <summary>Ranges of <see cref="Text"/> that differ from the other side, but do not count.</summary>
    public IReadOnlyList<TextSpan> PaleHighlights { get; }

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

    /// <summary>Breaks the text into parts that fit into a width, between words if possible.</summary>
    /// <param name="width">How many cells of a monospaced font fit into a row, or null for any number.</param>
    /// <returns>At least one part. Spaces at the end of a part may not fit.</returns>
    public IReadOnlyList<TextSpan> GetParts(int? width)
    {
        // Rows are drawn again and again with the same width.
        if (_parts is { } known && known.Width == (width ?? int.MaxValue)) return known.Parts;
        TextSpan[] parts = width is null || (IsUniform && Text.Length <= width) ? [new TextSpan(0, Text.Length)] : [.. Break(width.Value)];
        _parts = (width ?? int.MaxValue, parts);
        return parts;
    }

    private IEnumerable<TextSpan> Break(int width)
    {
        // Where the part begins, where it could end, and how much room everything until there needs.
        int start = 0, end = 0, used = 0, usedAtEnd = 0;
        for (int i = 0; i < Text.Length;)
        {
            int length = char.IsHighSurrogate(Text[i]) && i + 1 < Text.Length ? 2 : 1;
            int cells = GetCells(Text[i]);
            if (used + cells > width && Text[i] != ' ' && i > start)
            {
                // A word that is longer than a row has to be broken somewhere.
                if (end == start) (end, usedAtEnd) = (i, used);
                yield return new TextSpan(start, end - start);
                used -= usedAtEnd;
                (start, usedAtEnd) = (end, 0);
                continue;
            }

            used += cells;
            i += length;
            if (IsBreak(Text[i - 1]) || (i < Text.Length && IsWide(Text[i]) && IsWide(Text[i - 1]))) (end, usedAtEnd) = (i, used);
        }

        yield return new TextSpan(start, Text.Length - start);

        static bool IsBreak(char c) => c is ' ' or '-' or '/' or '—' or '│';
    }

    /// <summary>Which part has the character at a column. Between two parts, it is the one that follows.</summary>
    public int FindPart(int column, int? width)
    {
        var parts = GetParts(width);
        int part = parts.Count - 1;
        while (part > 0 && parts[part].Start > column) part--;
        return part;
    }

    /// <summary>True for characters that all common programming fonts have, with the usual width.</summary>
    private static bool IsUsual(char c) => c switch
    {
        '\x7F' or '\xAD' => false,
        < '\xA0' => c < '\x7F',
        < '\u0180' => true,

        // Greek and Cyrillic.
        >= '\u0386' and <= '\u03CE' or >= '\u0400' and <= '\u045F' => true,

        // Punctuation, symbols, arrows, lines and blocks.
        '–' or '—' or '‘' or '’' or '‚' or '“' or '”' or '„' or '†' or '‡' or '•' or '…' or '‰' or '‹' or '›' or '€' or '™' => true,
        '←' or '↑' or '→' or '↓' or '−' or '≠' or '≤' or '≥' or '≈' or '∞' or '│' or '─' => true,
        _ => false,
    };

    /// <summary>About how many cells a character needs, if it is not one of the usual ones.</summary>
    private static int GetCells(char c) => IsWide(c) || char.IsHighSurrogate(c) ? 2 : char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.NonSpacingMark ? 0 : 1;

    /// <summary>True for Chinese, Japanese and Korean characters, which can also be separated anywhere.</summary>
    private static bool IsWide(char c) =>
        c is >= '\u1100' and <= '\u115F' or >= '\u2E80' and <= '\uA4CF' or >= '\uAC00' and <= '\uD7A3' or >= '\uF900' and <= '\uFAFF' or >= '\uFF00' and <= '\uFF60';
}

/// <summary>One row of the side-by-side view. A side is null where it has no line.</summary>
/// <param name="IsUnimportant">True if the row differs only in something that does not count.</param>
public sealed record DisplayRow(
    DiffRow Row, DisplayLine? Left, DisplayLine? Right, DisplayLine? Base = null, DisplayLine? Result = null, bool IsUnimportant = false)
{
    public DisplayLine? GetLine(CompareSide side) => side switch
    {
        CompareSide.Left => Left,
        CompareSide.Right => Right,
        CompareSide.Base => Base,
        _ => Result,
    };
}

/// <summary>Loads and caches the rows that are on screen. Create a new instance when the session changes.</summary>
public sealed class DisplayRows(ITextSession session)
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

    /// <summary>Loads a line without what differs in it. Returns an empty one if it cannot be read.</summary>
    internal static DisplayLine LoadLine(ITextSession session, CompareSide side, int line)
    {
        try
        {
            var document = session.GetDocument(side);
            return new DisplayLine(document.GetLineText(line, MaxLineBytes), [], document.GetLineLength(line) > MaxLineBytes, session.HasCells);
        }
        catch (IOException)
        {
            return new DisplayLine("", []);
        }
    }

    private DisplayRow Load(DiffRow row)
    {
        try
        {
            var left = GetText(CompareSide.Left);
            var right = GetText(CompareSide.Right);
            var middle = GetText(CompareSide.Base);
            var (leftSpans, baseSpans, rightSpans) = session.FindHighlights(row, left.Text, middle.Text, right.Text);
            bool isUnimportant = session.IsUnimportant(row);
            return new DisplayRow(
                row, Prepare(left, leftSpans, CompareSide.Left), Prepare(right, rightSpans, CompareSide.Right), Prepare(middle, baseSpans, CompareSide.Base),
                Prepare(GetText(CompareSide.Result), [], CompareSide.Result), isUnimportant);

            DisplayLine? Prepare((string? Text, bool IsCut) line, IReadOnlyList<TextSpan> spans, CompareSide side)
            {
                if (line.Text is null) return null;
                var pale = spans.Count == 0 ? [] : isUnimportant ? spans : session.FindUnimportant(row, side, line.Text);
                if (pale.Count > 0) (spans, pale) = Divide(spans, pale);
                return new DisplayLine(line.Text, spans, line.IsCut, session.HasCells, pale);
            }
        }
        catch (IOException e)
        {
            // Drawing must not fail because a network drive went away.
            var message = new DisplayLine($"[{e.Message}]", []);
            return new DisplayRow(row, Show(CompareSide.Left), Show(CompareSide.Right), Show(CompareSide.Base), Show(CompareSide.Result));

            DisplayLine? Show(CompareSide side) => row.GetLine(side) < 0 ? null : message;
        }

        (string? Text, bool IsCut) GetText(CompareSide side)
        {
            int line = row.GetLine(side);
            if (line < 0) return default;
            var document = session.GetDocument(side);
            return (document.GetLineText(line, MaxLineBytes), document.GetLineLength(line) > MaxLineBytes);
        }
    }

    /// <summary>Divides spans into what is outside of others, and what is in them. All must be in ascending order.</summary>
    private static (IReadOnlyList<TextSpan> Outside, IReadOnlyList<TextSpan> Inside) Divide(IReadOnlyList<TextSpan> spans, IReadOnlyList<TextSpan> others)
    {
        List<TextSpan> outside = [], inside = [];
        foreach (var span in spans)
        {
            int position = span.Start;
            foreach (var other in others)
            {
                int start = Math.Max(position, other.Start), end = Math.Min(span.End, other.End);
                if (start >= end) continue;
                if (start > position) outside.Add(new TextSpan(position, start - position));
                inside.Add(new TextSpan(start, end - start));
                position = end;
            }

            if (position < span.End) outside.Add(new TextSpan(position, span.End - position));
        }

        return (outside, inside);
    }
}
