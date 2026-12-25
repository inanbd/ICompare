using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Media;

namespace ICompare.App.Reports;

/// <summary>
/// Measures and draws text of one size. This is much faster than the layout of WPF, which only helps out with characters
/// that the font does not have, and with scripts in which the letters change each other.
/// </summary>
internal sealed class ReportFont
{
    private const int TabSize = 4;

    /// <summary>Most characters have a place in an array, because looking them up has to be fast.</summary>
    private const int DirectCount = 0x3000;

    private readonly Typeface _typeface;
    private readonly GlyphTypeface _main;
    private readonly Glyph?[] _direct = new Glyph?[DirectCount];
    private readonly Dictionary<int, Glyph> _others = [];

    public ReportFont(string families, double size, FontWeight weight)
    {
        var family = new FontFamily(families);
        _typeface = new Typeface(family, FontStyles.Normal, weight, FontStretches.Normal);
        if (!_typeface.TryGetGlyphTypeface(out _main)) throw new NotSupportedException("There is no font for the report.");
        Size = size;
        LineHeight = Math.Ceiling(family.LineSpacing * size);
        Baseline = (LineHeight - family.LineSpacing * size) / 2 + family.Baseline * size;
        DigitWidth = Find('0').Advance;
        TabWidth = Find(' ').Advance * TabSize;
    }

    /// <param name="Advance">The distance to the next character.</param>
    private readonly record struct Glyph(GlyphTypeface Typeface, ushort Index, double Advance);

    public double Size { get; }

    public double LineHeight { get; }

    /// <summary>The distance from the top of a line.</summary>
    public double Baseline { get; }

    public double DigitWidth { get; }

    private double TabWidth { get; }

    public double Measure(string text) => Measure(text, 0, text.Length);

    private double Measure(string text, int start, int end)
    {
        double x = 0;
        for (int i = start; i < end; i += GetLength(text, i)) x += GetAdvance(text, i, x);
        return x;
    }

    /// <summary>Finds out where lines have to begin so that they are not wider than there is room for. The first one is always 0.</summary>
    /// <param name="indent">How much room the lines after the first one lose.</param>
    public List<int> Break(string text, double width)
    {
        var starts = new List<int> { 0 };
        int start = 0, chance = 0;
        double x = 0, chanceX = 0;
        for (int i = 0; i < text.Length;)
        {
            int length = GetLength(text, i);
            double advance = GetAdvance(text, i, x);
            char c = text[i];

            // Spaces may stick out, because nobody sees them.
            if (x + advance > width && i > start && !char.IsWhiteSpace(c))
            {
                // A word that does not fit at all is broken anywhere.
                (start, x) = chance > start ? (chance, x - chanceX) : (i, 0);
                starts.Add(start);
                continue;
            }

            x += advance;
            i += length;
            if (char.IsWhiteSpace(c) || c is '-' or '/' or '\\' or ',' or ';' or '|' or '…' || c >= 0x2E80) (chance, chanceX) = (i, x);
        }

        return starts;
    }

    /// <summary>Shortens a text at its start until it fits. The end of a path says the most.</summary>
    public string Shorten(string text, double width)
    {
        if (Measure(text) <= width) return text;
        int start = 0;
        while (start < text.Length && Measure("…" + text[start..]) > width) start += GetLength(text, start);
        return "…" + text[start..];
    }

    /// <summary>The part of a line that some of its characters take up.</summary>
    /// <param name="start">Where the line begins.</param>
    public (double Left, double Right) GetBounds(string text, int start, int end, int first, int last)
    {
        if (NeedsLayout(text.AsSpan(start, end - start)))
        {
            var bounds = Format(Clean(text[start..end])).BuildHighlightGeometry(default, first - start, last - first)?.Bounds ?? Rect.Empty;
            return bounds.IsEmpty ? (0, 0) : (bounds.Left, bounds.Right);
        }

        double left = Measure(text, start, first), right = left;
        for (int i = first; i < last; i += GetLength(text, i)) right += GetAdvance(text, i, right);
        return (left, right);
    }

    /// <summary>Draws a part of a text in one line.</summary>
    /// <param name="origin">The top left corner of the line.</param>
    public void Draw(IReportCanvas canvas, Color color, string text, int start, int end, Point origin)
    {
        if (start == end) return;
        if (NeedsLayout(text.AsSpan(start, end - start)))
        {
            foreach (var run in GetRuns(Format(Clean(text[start..end])), new Point(origin.X, origin.Y + Baseline))) canvas.DrawText(color, run);
            return;
        }

        var glyphs = new List<ushort>(end - start);
        var advances = new List<double>(end - start);
        var characters = new List<char>(end - start);
        var clusters = new List<ushort>(end - start);
        GlyphTypeface? typeface = null;
        double x = 0, runX = 0;
        for (int i = start; i < end;)
        {
            int length = GetLength(text, i);
            var glyph = Find(text, i);
            if (glyph.Typeface != typeface) Finish();
            typeface = glyph.Typeface;
            double advance = GetAdvance(text, i, x);
            for (int j = 0; j < length; j++)
            {
                characters.Add(text[i] == '\t' ? ' ' : text[i + j]);
                clusters.Add((ushort)glyphs.Count);
            }

            glyphs.Add(glyph.Index);
            advances.Add(advance);
            x += advance;
            i += length;
        }

        Finish();

        void Finish()
        {
            if (glyphs.Count > 0)
            {
                canvas.DrawText(color, new GlyphRun(
                    typeface!, 0, false, Size, 1, [.. glyphs], new Point(origin.X + runX, origin.Y + Baseline), [.. advances], null, [.. characters], null,
                    characters.Count > glyphs.Count ? [.. clusters] : null, null, null));
            }

            glyphs.Clear();
            advances.Clear();
            characters.Clear();
            clusters.Clear();
            runX = x;
        }
    }

    private static int GetLength(string text, int index) => char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]) ? 2 : 1;

    /// <param name="x">Where the character begins in its line. Only tabs need to know.</param>
    private double GetAdvance(string text, int index, double x) => text[index] == '\t' ? TabWidth - x % TabWidth : Find(text, index).Advance;

    private Glyph Find(string text, int index)
    {
        char c = text[index];
        if (c < DirectCount) return _direct[c] ??= Find(c);
        int code = GetLength(text, index) == 2 ? char.ConvertToUtf32(c, text[index + 1]) : char.IsSurrogate(c) ? Rune.ReplacementChar.Value : c;
        return _others.TryGetValue(code, out var known) ? known : _others[code] = Find(code);
    }

    private Glyph Find(int code)
    {
        // Characters that control something have pictures of their own.
        if (code == '\t') code = ' ';
        else if (code < ' ') code += 0x2400;
        if (_main.CharacterToGlyphMap.TryGetValue(code, out ushort index)) return new Glyph(_main, index, _main.AdvanceWidths[index] * Size);
        var runs = GetRuns(Format(char.ConvertFromUtf32(code)), default).ToList();
        return runs is [{ GlyphIndices.Count: > 0 } run, ..]
            ? new Glyph(run.GlyphTypeface, run.GlyphIndices[0], run.AdvanceWidths.Sum())
            : new Glyph(_main, _main.CharacterToGlyphMap[' '], 0);
    }

    /// <summary>True for texts with letters that are drawn in another order, on top of each other or in different shapes.</summary>
    private static bool NeedsLayout(ReadOnlySpan<char> text)
    {
        if (text.IndexOfAnyExceptInRange('\0', '\u02FF') < 0) return false;
        foreach (char c in text)
        {
            if (c is (>= '\u0300' and <= '\u036F') or (>= '\u0590' and <= '\u10FF') or (>= '\u1100' and <= '\u11FF') or (>= '\u1700' and <= '\u1CFF') or (>= '\u1DC0' and <= '\u1DFF')
                or (>= '\u200C' and <= '\u200F') or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069') or (>= '\u20D0' and <= '\u20FF')
                or (>= '\uA880' and <= '\uABFF') or (>= '\uFB1D' and <= '\uFDFF') or (>= '\uFE00' and <= '\uFE0F') or (>= '\uFE20' and <= '\uFE2F') or (>= '\uFE70' and <= '\uFEFF')) return true;
        }

        return false;
    }

    private static string Clean(string text) => text.AsSpan().IndexOfAnyInRange('\0', '\x1F') < 0 ? text : string.Concat(text.Select(c => c == '\t' ? ' ' : c < ' ' ? (char)(0x2400 + c) : c));

    private FormattedText Format(string text) => new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _typeface, Size, Brushes.Black, null, TextFormattingMode.Ideal, 1);

    /// <summary>Lets WPF find the shapes of all letters.</summary>
    /// <param name="origin">The start of the line that the letters stand on.</param>
    private static IEnumerable<GlyphRun> GetRuns(FormattedText text, Point origin)
    {
        var drawing = new DrawingGroup();
        using (var context = drawing.Open()) context.DrawText(text, new Point(origin.X, origin.Y - text.Baseline));
        return Find(drawing);

        static IEnumerable<GlyphRun> Find(Drawing drawing) => drawing switch
        {
            GlyphRunDrawing { GlyphRun: { } run } => [run],
            DrawingGroup group => group.Children.SelectMany(Find),
            _ => [],
        };
    }
}
