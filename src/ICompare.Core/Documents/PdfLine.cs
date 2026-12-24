using System.Runtime.InteropServices;
using System.Text;

namespace ICompare.Core.Documents;

/// <summary>
/// A piece of text on a page without larger gaps in it: a line, or one cell of it in a table. Positions are in
/// points, and turned in such a way that the text runs from left to right, also in Hebrew and Arabic.
/// </summary>
/// <param name="Text">Never empty.</param>
/// <param name="Baseline">Distance of the line that the letters stand on from the bottom of the page.</param>
/// <param name="Size">Size of most of the letters.</param>
/// <param name="FirstWordWidth">How much room the first word needs, to know if it would have fit into the line before.</param>
/// <param name="Direction">Quarter turns of the text.</param>
/// <param name="Marks">Raised numbers and signs, which can refer to footnotes.</param>
internal sealed record PdfLine(
    string Text, double Left, double Right, double Baseline, double Size, double FirstWordWidth, bool IsBold, int Direction, IReadOnlyList<string> Marks)
{
    public double Center => (Left + Right) / 2;
}

/// <summary>The lines of a page in the order in which the program wrote them that made the file. That is nearly always the order to read them in.</summary>
/// <param name="Height">The height of the page, as seen when reading most of its text.</param>
/// <param name="Direction">Quarter turns of most of the text.</param>
internal sealed record PdfPage(IReadOnlyList<PdfLine> Lines, double Height, int Direction);

/// <summary>A letter on a page. Positions are those of the line it stands on.</summary>
internal readonly record struct PdfGlyph(string Text, double StartX, double StartY, double EndX, double EndY, double Size, bool IsBold);

/// <summary>Puts letters together to lines. PDF files have only letters at certain positions.</summary>
internal sealed class PdfLineBuilder(double width, double height)
{
    /// <summary>Sizes and distances are compared relative to the size of the letters.</summary>
    private const double MaxShift = 0.45;
    private const double MinSpace = 0.17;
    private const double MinCellGap = 1.6;

    /// <param name="FollowsSpace">True if the file has a space before it. Many files have none and only leave a gap.</param>
    private readonly record struct Glyph(string Text, double Left, double Right, double Baseline, double Size, bool IsBold, bool FollowsSpace);

    private readonly List<PdfLine> _lines = [];
    private readonly List<Glyph> _glyphs = [];
    private readonly StringBuilder _text = new();
    private readonly List<(double Value, int Count)> _counts = [];
    private int _direction;
    private bool _hasSpace;
    private bool _hasRightToLeft;

    // Where the current line is, as far as it has been read.
    private double _left, _right, _baseline, _size;

    public static PdfPage Build(IEnumerable<PdfGlyph> glyphs, double width, double height)
    {
        var builder = new PdfLineBuilder(width, height);
        foreach (var glyph in glyphs) builder.Add(glyph);
        builder.EndLine();
        int direction = builder._lines.GroupBy(line => line.Direction).MaxBy(group => group.Sum(line => line.Text.Length))?.Key ?? 0;
        return new PdfPage(builder._lines, direction % 2 == 0 ? height : width, direction);
    }

    private void Add(in PdfGlyph glyph)
    {
        if (!double.IsFinite(glyph.StartX + glyph.StartY + glyph.EndX + glyph.EndY + glyph.Size)) return;
        var (dx, dy) = (glyph.EndX - glyph.StartX, glyph.EndY - glyph.StartY);
        int direction = dx == 0 && dy == 0 ? _direction : Math.Abs(dx) >= Math.Abs(dy) ? (dx >= 0 ? 0 : 2) : dy > 0 ? 1 : 3;
        var (left, baseline) = Turn(glyph.StartX, glyph.StartY, direction);
        var (right, _) = Turn(glyph.EndX, glyph.EndY, direction);
        double size = Math.Max(glyph.Size, 1);

        if (string.IsNullOrWhiteSpace(glyph.Text))
        {
            _hasSpace = true;
            return;
        }

        if (_glyphs.Count > 0 && !IsSameLine(glyph.Text, direction, left, right, baseline, size)) EndLine();
        if (_glyphs.Count == 0)
        {
            (_direction, _left, _right, _baseline, _size) = (direction, left, right, baseline, size);
        }
        else
        {
            // Some programs print letters twice to make them bold.
            var last = _glyphs[^1];
            if (last.Text == glyph.Text && Math.Abs(last.Left - left) < 0.1 * size && Math.Abs(last.Baseline - baseline) < 0.1 * size) return;
        }

        _glyphs.Add(new Glyph(glyph.Text, left, right, baseline, size, glyph.IsBold, _hasSpace));
        _hasSpace = false;
        _hasRightToLeft |= IsRightToLeft(glyph.Text[0]);
        _left = Math.Min(_left, left);
        _right = Math.Max(_right, right);

        // Small raised letters do not change where the line is.
        if (size >= _size) (_baseline, _size) = (baseline, size);
    }

    private (double X, double Y) Turn(double x, double y, int direction) => direction switch
    {
        0 => (x, y),
        1 => (y, width - x),
        2 => (width - x, height - y),
        _ => (height - y, x),
    };

    private bool IsSameLine(string text, int direction, double left, double right, double baseline, double size)
    {
        double larger = Math.Max(size, _size);
        if (direction != _direction || Math.Abs(baseline - _baseline) > MaxShift * larger) return false;

        // Accents are on top of the letter before. Hebrew and Arabic can go in both directions, with numbers in between.
        return left >= _right - 0.6 * larger || left >= _glyphs[^1].Left - 0.1 * larger || _hasRightToLeft || IsRightToLeft(text[0]);
    }

    private void EndLine()
    {
        _hasSpace = false;
        if (_glyphs.Count == 0) return;
        bool isRightToLeft = _hasRightToLeft && _glyphs.Count(glyph => IsRightToLeft(glyph.Text[0])) > _glyphs.Count(glyph => char.IsLetter(glyph.Text[0])) / 2;
        if (_hasRightToLeft) _glyphs.Sort((a, b) => a.Left.CompareTo(b.Left));
        var gaps = FindGaps();

        int first = 0;
        var parts = new List<PdfLine>();
        for (int i = 1; i <= _glyphs.Count; i++)
        {
            if (i < _glyphs.Count && !(gaps[i] > MinCellGap * _size && gaps[i] > 2.5 * GetUsualGap(gaps, i))) continue;
            parts.Add(CreateLine(first, i, gaps, isRightToLeft));
            first = i;
        }

        if (isRightToLeft) parts.Reverse();
        foreach (var part in parts)
        {
            // The same line at the same place twice is a shadow, or meant to look bold.
            if (!_lines.TakeLast(20).Any(line => line.Text == part.Text && line.Direction == part.Direction
                && Math.Abs(line.Baseline - part.Baseline) < 0.15 * part.Size && Math.Abs(line.Left - part.Left) < 0.15 * part.Size)) _lines.Add(part);
        }

        _glyphs.Clear();
        _hasRightToLeft = false;
    }

    /// <summary>The space before each glyph, or zero if it belongs to the same word as the one before.</summary>
    private double[] FindGaps()
    {
        var gaps = new double[_glyphs.Count];
        double end = _glyphs[0].Right;
        for (int i = 1; i < gaps.Length; i++)
        {
            double gap = _glyphs[i].Left - end;
            if (gap > MinSpace * _size || (_glyphs[i].FollowsSpace && gap > -0.1 * _size)) gaps[i] = Math.Max(gap, 0.01);
            end = Math.Max(end, _glyphs[i].Right);
        }

        return gaps;
    }

    /// <summary>The width of the other spaces in a line. Lines that fill a column can have wide ones without being a table.</summary>
    private static double GetUsualGap(double[] gaps, int except)
    {
        var others = gaps.Where((gap, i) => gap > 0 && i != except).Order().ToArray();
        return others.Length < 3 ? 0 : others[others.Length / 2];
    }

    private PdfLine CreateLine(int first, int end, double[] gaps, bool isRightToLeft)
    {
        var glyphs = CollectionsMarshal.AsSpan(_glyphs)[first..end];
        double left = double.MaxValue, right = double.MinValue, firstWord = 0;
        int bold = 0;
        string mark = "";
        List<string>? marks = null;
        _text.Clear();
        for (int i = 0; i < glyphs.Length; i++)
        {
            ref readonly var glyph = ref glyphs[i];
            if (i > 0 && gaps[first + i] > 0)
            {
                AddMark();
                _text.Append(' ');
                if (firstWord == 0) firstWord = right - left;
            }

            _text.Append(glyph.Text);
            if (glyph.Size < 0.85 * _size && glyph.Baseline > _baseline + 0.1 * _size) mark += glyph.Text;
            else AddMark();
            left = Math.Min(left, glyph.Left);
            right = Math.Max(right, glyph.Right);
            if (glyph.IsBold) bold++;
        }

        AddMark();
        string text = _hasRightToLeft ? Reorder(glyphs, gaps.AsSpan(first), isRightToLeft) : _text.ToString();
        if (firstWord == 0) firstWord = right - left;

        // The first word is on the right. Everything else gets simpler if such lines look like others.
        if (isRightToLeft) (left, right) = (-right, -left);

        // Raised numbers and other exceptions must not count for the line.
        double size = FindMostCommon(glyphs, null);
        return new PdfLine(text, left, right, FindMostCommon(glyphs, size), size, firstWord, bold * 2 > glyphs.Length, _direction, marks ?? (IReadOnlyList<string>)[]);

        void AddMark()
        {
            if (mark.Length is > 0 and < 5) (marks ??= []).Add(mark);
            mark = "";
        }
    }

    /// <summary>The size that most glyphs have, or the baseline of most glyphs with a certain size.</summary>
    private double FindMostCommon(ReadOnlySpan<Glyph> glyphs, double? size)
    {
        _counts.Clear();
        (double Value, int Count) best = default;
        foreach (ref readonly var glyph in glyphs)
        {
            double value = Math.Round(size is null ? glyph.Size : glyph.Baseline, 1);
            if (size is not null && Math.Round(glyph.Size, 1) != size) continue;
            int i = _counts.Count - 1;
            while (i >= 0 && _counts[i].Value != value) i--;
            var entry = (value, i < 0 ? 1 : _counts[i].Count + 1);
            if (i < 0) _counts.Add(entry);
            else _counts[i] = entry;
            if (entry.Item2 > best.Count) best = entry;
        }

        return best.Value;
    }

    /// <summary>Puts signs from left to right into the order in which they are read, if some of them are read from right to left.</summary>
    /// <param name="isRightToLeft">The direction of the line as a whole.</param>
    private static string Reorder(ReadOnlySpan<Glyph> glyphs, ReadOnlySpan<double> gaps, bool isRightToLeft)
    {
        var signs = new List<(string Text, bool? IsReversed)>();
        for (int i = 0; i < glyphs.Length; i++)
        {
            if (i > 0 && gaps[i] > 0) signs.Add((" ", null));
            string text = glyphs[i].Text;
            signs.Add((text, IsRightToLeft(text[0]) ? true : char.IsLetterOrDigit(text[0]) ? false : null));
        }

        // Spaces and punctuation belong to what is around them, or else to the line.
        for (int i = 0; i < signs.Count; i++)
        {
            if (signs[i].IsReversed is not null) continue;
            int end = i;
            while (end < signs.Count && signs[end].IsReversed is null) end++;
            bool before = i == 0 ? isRightToLeft : signs[i - 1].IsReversed!.Value, after = end == signs.Count ? isRightToLeft : signs[end].IsReversed!.Value;
            for (; i < end; i++) signs[i] = (signs[i].Text, before == after ? before : isRightToLeft);
            i--;
        }

        if (isRightToLeft) signs.Reverse();
        for (int i = 0; i < signs.Count;)
        {
            int start = i;
            while (i < signs.Count && signs[i].IsReversed == signs[start].IsReversed) i++;
            if (signs[start].IsReversed != isRightToLeft) signs.Reverse(start, i - start);
        }

        return string.Concat(signs.Select(sign => sign.Text));
    }

    private static bool IsRightToLeft(char c) => c is >= '\u0590' and <= '\u08FF' or >= '\uFB1D' and <= '\uFDFF' or >= '\uFE70' and <= '\uFEFC';
}
