using System.Text;
using ICompare.Core.Diff;
using ICompare.Core.Text;

namespace ICompare.Core;

/// <summary>A line prepared for drawing: tabs are expanded and control characters are visible.</summary>
/// <param name="Highlights">Ranges of <paramref name="Text"/> that differ from the other side.</param>
/// <param name="IsUniform">True if every character is one cell wide in a monospaced font.</param>
public sealed record DisplayLine(string Text, IReadOnlyList<TextSpan> Highlights, bool IsUniform);

/// <summary>One row of the side-by-side view. A side is null where the other side has an extra line.</summary>
public sealed record DisplayRow(DiffRow Row, DisplayLine? Left, DisplayLine? Right);

/// <summary>Loads and caches the rows that are on screen. Create a new instance when the session changes.</summary>
public sealed class DisplayRows(TextCompareSession session)
{
    /// <summary>Only this much of a line is shown, so a file with a single gigantic line stays usable.</summary>
    public const int MaxLineBytes = 32 * 1024;

    private const int TabWidth = 4;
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
            string? left = GetText(session.Left, row.LeftLine);
            string? right = GetText(session.Right, row.RightLine);
            var (leftSpans, rightSpans) = row.Kind == RowKind.Changed
                ? InlineDiff.Compare(left!, right!, session.Options)
                : ([], []);
            return new DisplayRow(row, Prepare(left, leftSpans), Prepare(right, rightSpans));
        }
        catch (IOException e)
        {
            // Drawing must not fail because a network drive went away.
            var message = new DisplayLine($"[{e.Message}]", [], false);
            return new DisplayRow(row, row.LeftLine < 0 ? null : message, row.RightLine < 0 ? null : message);
        }
    }

    private static string? GetText(TextDocument document, int line)
    {
        if (line < 0) return null;
        string text = document.GetLineText(line, MaxLineBytes);
        return document.GetLineLength(line) > MaxLineBytes ? text + " …" : text;
    }

    internal static DisplayLine? Prepare(string? text, IReadOnlyList<TextSpan> highlights)
    {
        if (text is null) return null;

        var output = new StringBuilder(text.Length);
        var columns = highlights.Count == 0 ? null : new int[text.Length + 1];
        bool uniform = true;
        for (int i = 0; i < text.Length; i++)
        {
            if (columns is not null) columns[i] = output.Length;
            char c = text[i];
            if (c == '\t')
            {
                output.Append(' ', TabWidth - output.Length % TabWidth);
            }
            else if (c < ' ')
            {
                output.Append((char)('\u2400' + c));
                uniform = false;
            }
            else
            {
                output.Append(c);

                // Past Latin Extended-A, common programming fonts fall back to fonts with other widths.
                if (c >= 0x180 || c is >= '\x7F' and < '\xA0' or '\xAD') uniform = false;
            }
        }

        if (columns is not null) columns[^1] = output.Length;
        return new DisplayLine(
            output.ToString(),
            highlights.Select(span => new TextSpan(columns![span.Start], columns[span.End] - columns[span.Start])).ToArray(),
            uniform);
    }
}
