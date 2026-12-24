using System.Text;
using System.Text.RegularExpressions;

namespace ICompare.Core.Documents;

/// <summary>
/// Joins the lines of a PDF file to paragraphs. A new word moves the end of every line after it, so comparing the
/// lines themselves would find differences everywhere. The files do not tell where paragraphs end, but it shows:
/// by a gap, an indented line, or a line that had room for the next word.
/// </summary>
internal sealed partial class PdfParagraphs
{
    /// <summary>Relative to the size of the letters, so about 25 letters.</summary>
    private const double MinColumnWidth = 12;

    /// <summary>With fewer lines, one can seem to be full only because the others are short.</summary>
    private const int MinColumnLines = 5;

    private const int AnyPage = -1;

    private const double MaxIndent = 8;

    private sealed class Paragraph(PdfLine first, int page)
    {
        /// <summary>The cells of a row. A paragraph that is not in a table has one.</summary>
        public List<List<PdfLine>> Cells { get; } = [[first]];
        public PdfLine First => first;
        public PdfLine Last => Column[^1];
        public int Page { get; private set; } = page;

        /// <summary>The lines since the last change to another page, column or cell, which have the same width.</summary>
        public List<PdfLine> Column { get; private set; } = [first];

        /// <summary>The footnotes that it refers to.</summary>
        public List<Paragraph> Notes { get; } = [];

        /// <summary>The page that it starts on.</summary>
        public int FirstPage { get; } = page;
        public double Right { get; private set; } = first.Right;
        public bool HasLabel { get; } = Label().IsMatch(first.Text);

        public void Add(PdfLine line, int page, bool startsCell, bool startsColumn)
        {
            if (startsCell) Cells.Add([]);
            if (startsCell || startsColumn) Column = [];
            Cells[^1].Add(line);
            Column.Add(line);
            Right = Math.Max(Right, line.Right);
            Page = page;
        }
    }

    private readonly List<Paragraph> _paragraphs = [];
    private readonly HashSet<string> _words = [];
    private readonly Dictionary<(int Page, int Left, int Size), double> _rightEdges = [];
    private readonly Dictionary<int, double> _pitches;
    private readonly double[] _pageEdges;
    private readonly double _bodySize;

    private PdfParagraphs(IReadOnlyList<IReadOnlyList<PdfLine>> pages, double bodySize)
    {
        _bodySize = bodySize;
        _pageEdges = [.. pages.Select(page => page.Select(line => line.Right).DefaultIfEmpty().Max())];
        foreach (var line in pages.SelectMany(page => page))
        {
            foreach (var word in Word().EnumerateMatches(line.Text)) _words.Add(line.Text.Substring(word.Index, word.Length));
        }

        // Lines on the same page say most about how far lines go, but there can be too few of them.
        for (int i = 0; i < pages.Count; i++) AddRightEdges(pages[i], i);
        AddRightEdges(pages.SelectMany(page => page), AnyPage);

        // The distance between the lines of a paragraph, relative to their size. Paragraphs often have more between them.
        _pitches = pages.SelectMany(page => page.Zip(page.Skip(1)))
            .Where(pair => IsSameSize(pair.First, pair.Second) && pair.First.Direction == pair.Second.Direction)
            .Select(pair => (Size: GetSize(pair.First), Pitch: pair.First.Baseline - pair.Second.Baseline))
            .Where(pair => pair.Pitch > 0.8 * pair.Size / 2 && pair.Pitch < 3 * pair.Size / 2)
            .GroupBy(pair => pair.Size)
            .ToDictionary(group => group.Key, group =>
            {
                var pitches = group.Select(pair => pair.Pitch).Order().ToList();
                return pitches[pitches.Count * 15 / 100];
            });
    }

    private void AddRightEdges(IEnumerable<PdfLine> lines, int page)
    {
        foreach (var group in lines.GroupBy(line => GetColumn(line, page)))
        {
            var edges = group.Select(line => line.Right).Order().ToList();
            if (edges.Count < MinColumnLines) continue;

            // Among short lines, the longest is not full either. Then it is the only one that goes that far.
            double edge = edges[edges.Count * 9 / 10];
            if (edges[^2] > edge - 4 * group.First().Size) _rightEdges[group.Key] = edge;
        }
    }

    public static ParagraphList Join(IReadOnlyList<PdfPage> pages)
    {
        var margins = PdfMargins.Find(pages);
        var bodies = pages.Select((page, i) => (IReadOnlyList<PdfLine>)page.Lines.Where(line => !margins[i].ContainsKey(line)).ToList()).ToList();
        double bodySize = bodies.SelectMany(lines => lines).GroupBy(line => Math.Round(line.Size * 2) / 2).MaxBy(group => group.Sum(line => line.Text.Length))?.Key ?? 0;
        var paragraphs = new PdfParagraphs(bodies, bodySize);
        for (int i = 0; i < bodies.Count; i++) paragraphs.AddPage(bodies[i], i, pages[i].Direction);

        var output = new ParagraphList();
        foreach (var paragraph in paragraphs._paragraphs.SelectMany(paragraph => paragraph.Notes.Prepend(paragraph))) paragraphs.Write(paragraph, output);
        output.AddMargins(pages.SelectMany((page, i) => JoinMargins(margins[i])));
        return output;
    }

    /// <summary>Puts what is at the same height on a page into one line, because it is one paragraph in most programs.</summary>
    private static IEnumerable<string> JoinMargins(Dictionary<PdfLine, string> margins) => margins
        .GroupBy(margin => Math.Round(margin.Key.Baseline / 2))
        .OrderByDescending(group => group.Key)
        .Select(group => string.Join("  ", group.OrderBy(margin => margin.Key.Left).Select(margin => ParagraphList.Clean(margin.Value))));

    private void AddPage(IReadOnlyList<PdfLine> lines, int page, int direction)
    {
        int end = FindNotes(lines, direction);
        for (int i = 0; i < end; i++)
        {
            if (_paragraphs.Count == 0 || !TryAdd(_paragraphs[^1], lines[i], i + 1 < end ? lines[i + 1] : null, page)) _paragraphs.Add(new Paragraph(lines[i], page));
        }

        // Footnotes move to the paragraph that refers to them, because the end of the page is somewhere else in every version.
        Paragraph? note = null;
        for (int i = end; i < lines.Count; i++)
        {
            if (note is not null && TryAdd(note, lines[i], i + 1 < lines.Count ? lines[i + 1] : null, page)) continue;
            note = new Paragraph(lines[i], page);
            string text = lines[i].Text;
            var owner = Enumerable.Reverse(_paragraphs).TakeWhile(paragraph => paragraph.Page == page)
                .FirstOrDefault(paragraph => paragraph.Cells.SelectMany(cell => cell).SelectMany(line => line.Marks).Any(mark => StartsWith(text, mark)));
            (owner ?? _paragraphs[^1]).Notes.Add(note);
        }

        static bool StartsWith(string text, string mark) =>
            text.StartsWith(mark, StringComparison.Ordinal) && !(char.IsDigit(mark[^1]) && text.Length > mark.Length && char.IsDigit(text[mark.Length]));
    }

    /// <summary>The first of the smaller lines at the bottom of a page, or the end if there are none.</summary>
    private int FindNotes(IReadOnlyList<PdfLine> lines, int direction)
    {
        int first = lines.Count;
        while (first > 0 && lines[first - 1] is var line && line.Direction == direction && line.Size < 0.93 * _bodySize
            && (first == lines.Count || line.Baseline > lines[first].Baseline - 1)) first--;

        // Not if the whole page is like that, or if there is something below.
        if (first == 0 || first == lines.Count) return lines.Count;
        double top = lines[first].Baseline;
        return lines.Take(first).Any(line => line.Direction == direction && line.Baseline < top) ? lines.Count : first;
    }

    /// <summary>Adds a line to a paragraph if it belongs there.</summary>
    /// <param name="after">The line after the next one, to see if that is indented.</param>
    private bool TryAdd(Paragraph paragraph, PdfLine next, PdfLine? after, int page)
    {
        if (paragraph.Page == page && next.Direction == paragraph.Last.Direction && IsNextCell(paragraph, next))
        {
            paragraph.Add(next, page, startsCell: true, startsColumn: false);
            return true;
        }

        if (!GoesOn(paragraph, next, after, page)) return false;
        paragraph.Add(next, page, startsCell: false, IsJump(paragraph, next, page));
        return true;
    }

    /// <summary>Cells are written one after the other, so the next one starts at the height of the first line.</summary>
    private static bool IsNextCell(Paragraph paragraph, PdfLine next) =>
        paragraph.FirstPage == paragraph.Page && Math.Abs(paragraph.First.Baseline - next.Baseline) < 0.3 * Math.Max(next.Size, paragraph.First.Size)
        && next.Left > paragraph.Right - 1;

    private bool GoesOn(Paragraph paragraph, PdfLine next, PdfLine? after, int page)
    {
        var last = paragraph.Last;
        var column = paragraph.Column;
        bool isFirst = paragraph.Cells[^1].Count == 1;
        double size = Math.Max(last.Size, next.Size);
        if (next.Direction != last.Direction || !IsSameSize(last, next)) return false;

        bool isLabelOnly = paragraph.Cells.Count == 2 && IsLabel(paragraph.First.Text);
        bool startsLower = char.IsLower(next.Text[0]);
        bool endsSentence = last.Text[^1] is '.' or '!' or '?' or ':' or ';' or '。';
        if (last.IsBold != next.IsBold && !startsLower && column.All(line => line.IsBold == last.IsBold)) return false;

        // If the first word would have fit, the line must have ended for another reason.
        bool isKnown = TryGetRightEdge(column, next, paragraph.Page, out double edge);
        bool isFull = last.Right + 0.2 * size + next.FirstWordWidth > edge - 0.05 * size;
        if (!isKnown)
        {
            // Only a few lines, like in a letter or a title. Then the rest of the page and the text have to tell.
            bool isTitle = size > 1.15 * _bodySize;
            bool isLong = last.Right - last.Left > MinColumnWidth * size;
            isFull = (!endsSentence && ((startsLower && isLong) || isTitle)) || last.Right + 0.2 * size + next.FirstWordWidth > _pageEdges[paragraph.Page];
        }

        // In narrow columns nearly every line is full, also in lists of single words.
        if (edge - column.Min(line => line.Left) < MinColumnWidth * 0.7 * size) isFull &= startsLower && !endsSentence;
        double shift = next.Left - last.Left, tolerance = 0.35 * size;
        if (IsJump(paragraph, next, page))
        {
            // Another page or column. Tables do not go on there, because a row does not tell if it is finished.
            if (paragraph.Cells.Count > 1 && !isLabelOnly) return false;
            if (IsLabelled(next) || IsIndented(next, after)) return false;
            if ((isLabelOnly || paragraph.HasLabel) && page != paragraph.Page && Math.Abs(shift) > tolerance) return false;

            // Most programs do not leave the first line of a paragraph alone at the end of a page.
            if (isFirst && endsSentence) return false;

            // Short lines are all alike: the ends of paragraphs, titles, cells.
            if (last.Right - last.Left < MinColumnWidth * size) return false;
            return (isFull && isKnown) || (startsLower && !endsSentence);
        }

        double pitch = last.Baseline - next.Baseline;
        double usual = column.Count > 1 ? column[^2].Baseline - last.Baseline : _pitches.GetValueOrDefault(GetSize(last), 1.3 * size);
        if (pitch > 1.7 * usual) return false;
        bool isApart = pitch > 1.1 * usual + 0.5;
        if (isApart && (endsSentence || !startsLower || !isFull)) return false;
        if (!isFull) return false;

        // Text in the middle starts at another place in every line.
        bool isCentered = Math.Abs(last.Center - next.Center) < tolerance && Math.Abs(last.Left - next.Left) > tolerance;
        if (isCentered) return true;

        // "2." is a new item, unless the line goes on where the text of the item before is.
        if (isFirst && Math.Abs(shift) <= tolerance && IsIndented(next, after) && next.Right + 0.2 * size + after!.FirstWordWidth > edge) return false;
        if (IsLabelled(next) && (paragraph.HasLabel || shift < -tolerance || endsSentence)) return false;
        if (next.Left > last.Right || next.Right < last.Left || Math.Abs(shift) > MaxIndent * size) return false;
        if (shift > tolerance) return isFirst && (paragraph.HasLabel || !endsSentence || startsLower);
        if (shift < -tolerance) return isFirst && paragraph.Cells.Count == 1 && !paragraph.HasLabel;
        return true;
    }

    /// <summary>True if a line is on another page, or in another column.</summary>
    private static bool IsJump(Paragraph paragraph, PdfLine next, int page) =>
        paragraph.Page != page || next.Baseline >= paragraph.Last.Baseline || (paragraph.Cells.Count == 1 && next.Left > paragraph.Last.Right);

    /// <summary>Finds how far to the right lines can go. Returns false if this is only a guess.</summary>
    private bool TryGetRightEdge(List<PdfLine> lines, PdfLine next, int page, out double edge)
    {
        edge = lines.Max(line => line.Right);

        // Two long lines that end at the same place are in a column with straight edges.
        var last = lines[^1];
        var other = lines.Count > 1 && !IsAligned(last, next) ? lines[^2] : next;
        if (IsAligned(last, other)) return true;

        if (!_rightEdges.TryGetValue(GetColumn(last, page), out double usual) && !_rightEdges.TryGetValue(GetColumn(last, AnyPage), out usual)) return false;
        edge = Math.Max(edge, usual);
        return true;

        static bool IsAligned(PdfLine a, PdfLine b) =>
            Math.Abs(a.Right - b.Right) < 0.15 * a.Size && Math.Min(a.Right - a.Left, b.Right - b.Left) > MinColumnWidth * a.Size;
    }

    private static bool IsIndented(PdfLine line, PdfLine? after) =>
        after is not null && IsSameSize(line, after) && after.Baseline < line.Baseline && line.Left - after.Left > 0.5 * line.Size && Math.Abs(line.Center - after.Center) > 0.35 * line.Size;

    private void Write(Paragraph paragraph, ParagraphList output)
    {
        var cells = paragraph.Cells.Select(JoinLines).Select(text => Leader().Replace(text, "  ")).ToList();

        // Signs of a list have a gap after them, but that does not make it a table.
        if (cells.Count > 1 && IsLabel(cells[0]))
        {
            cells[1] = $"{cells[0]} {cells[1]}";
            cells.RemoveAt(0);
        }

        cells.RemoveAll(string.IsNullOrWhiteSpace);
        output.AddRow(cells);
    }

    private string JoinLines(List<PdfLine> lines)
    {
        if (lines.Count == 1) return lines[0].Text;
        var text = new StringBuilder(lines[0].Text);
        foreach (var line in lines.Skip(1))
        {
            if (text[^1] == '\xAD') text.Length--;
            else if (text.Length > 1 && text[^1] is '-' or '\u2010' && char.IsLetter(text[^2]) && char.IsLetter(line.Text[0])) JoinWord(text, line.Text);
            else if (!IsIdeograph(text[^1]) || !IsIdeograph(line.Text[0])) text.Append(' ');
            text.Append(line.Text);
        }

        return text.ToString();
    }

    /// <summary>Removes a hyphen that is only there because the line ended, going by how the word is written elsewhere.</summary>
    private void JoinWord(StringBuilder text, string next)
    {
        int start = text.Length - 1;
        while (start > 0 && (char.IsLetter(text[start - 1]) || text[start - 1] == '-')) start--;
        string first = text.ToString(start, text.Length - start - 1), second = Word().Match(next).Value;
        if (_words.Contains($"{first}-{second}")) return;
        if (char.IsLower(next[0]) || _words.Contains(first + second)) text.Length--;
    }

    private static bool IsIdeograph(char c) => c is >= '\u2E80' and <= '\u9FFF' or >= '\uF900' and <= '\uFAFF' or >= '\uFF00' and <= '\uFFEF';

    private static bool IsSameSize(PdfLine a, PdfLine b) => Math.Abs(a.Size - b.Size) <= 0.07 * Math.Max(a.Size, b.Size);

    private static int GetSize(PdfLine line) => (int)Math.Round(line.Size * 2);

    private static (int Page, int Left, int Size) GetColumn(PdfLine line, int page) => (page, (int)Math.Round(line.Left / 4), GetSize(line));

    private static bool IsLabelled(PdfLine line) => IsLabel(line.Text) || Label().IsMatch(line.Text);

    private static bool IsLabel(string text) => text.Length <= 12 && Label().Match(text + " x") is { Success: true } match && match.Length == text.Length + 1;

    /// <summary>What items of a list start with.</summary>
    [GeneratedRegex(@"^(?:[•◦○■□▪–—\-*]|\(?(?:\d{1,3}|[a-zA-Z]|[ivxIVX]{1,5})[.)]|\d{1,3}(?:\.\d{1,3}){1,5}\.?|§+ ?\d+[a-z]?\.?)\s", RegexOptions.CultureInvariant)]
    private static partial Regex Label();

    /// <summary>Dots that lead to a page number.</summary>
    [GeneratedRegex(@"\s*(?:[.…·]\s?){5,}\s*", RegexOptions.CultureInvariant)]
    private static partial Regex Leader();

    [GeneratedRegex(@"\p{L}+(?:-\p{L}+)*", RegexOptions.CultureInvariant)]
    private static partial Regex Word();
}
