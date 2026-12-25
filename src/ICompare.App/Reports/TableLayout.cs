using System.Windows;
using System.Windows.Media;
using ICompare.Core.Reports;

namespace ICompare.App.Reports;

/// <summary>Where the columns of a table are on a page, and how its rows are drawn.</summary>
internal sealed class TableLayout
{
    private const double CellPadding = 4, StepWidth = 12, Point = 96.0 / 72, Line = 0.5;

    /// <summary>A column for text is no use if it is narrower.</summary>
    private const double MinTextWidth = 110;

    /// <summary>The names of columns can be long, but a page is for the rows.</summary>
    private const int MaxNameLines = 4;

    private readonly ReportFont _font, _bold, _heading;
    private readonly ReportTable _table;
    private readonly Report _report;
    private readonly int[] _columns;
    private readonly double[] _widths;
    private readonly double _padding, _nameHeight;
    private readonly bool _hasSides;

    private TableLayout(ReportTable table, Report report, ReportFont font, ReportFont bold, ReportFont heading, int[] columns, double[] widths)
    {
        (_table, _report, _font, _bold, _heading, _columns, _widths) = (table, report, font, bold, heading, columns, widths);
        _padding = table.IsCode ? 0 : 2;
        _hasSides = columns.Any(column => table.Columns[column].StartsSide);
        Width = widths.Sum();
        if (table.HasNames) _nameHeight = GetHeight(Math.Min(MaxNameLines, columns.Select((column, i) => _bold.Break(table.Columns[column].Name, widths[i] - 2 * CellPadding).Count).Max())) + 4;
        HeadingHeight = _nameHeight + (_hasSides ? heading.LineHeight + 6 : 0);
    }

    public double Width { get; }

    public double LineHeight => _font.LineHeight;

    /// <summary>The height of what is above the rows on every page.</summary>
    public double HeadingHeight { get; }

    /// <summary>Finds a size at which all columns fit, or else divides them. The first ones are in all parts then.</summary>
    public static IReadOnlyList<TableLayout> Create(ReportTable table, Report report, double width, string fonts, ReportFont heading)
    {
        double usual = table.IsCode ? 8 : 8.5, smallest = 6;
        int shared = table.Columns.Count(column => column.Length is null);
        for (double size = usual; ; size = Math.Max(smallest, size - 0.5))
        {
            var font = new ReportFont(fonts, size * Point, FontWeights.Normal);
            var bold = new ReportFont(fonts, size * Point, table.IsCode ? FontWeights.Bold : FontWeights.SemiBold);
            double[] widths = [.. table.Columns.Select(column => column.Length is { } length ? Math.Ceiling(length * font.DigitWidth) + 2 * CellPadding + 1 : 0)];
            double rest = width - widths.Sum();
            if (rest < shared * MinTextWidth && size > smallest) continue;
            if (shared > 0)
            {
                double share = Math.Max(rest / shared, MinTextWidth);
                for (int i = 0; i < widths.Length; i++) widths[i] = widths[i] == 0 ? share : widths[i];
                rest = width - widths.Sum();
            }

            var groups = new List<TableLayout>();
            int[] all = [.. Enumerable.Range(0, widths.Length)], repeated = all[..table.FixedColumns];
            for (int next = rest >= 0 ? 0 : repeated.Length; next < all.Length;)
            {
                int[] columns = all;
                if (rest >= 0) next = all.Length;
                else
                {
                    double used = repeated.Sum(column => widths[column]);
                    int start = next;
                    while (next < all.Length && (next == start || used + widths[next] <= width)) used += widths[next++];
                    columns = [.. repeated, .. all[start..next]];
                }

                groups.Add(new TableLayout(table, report, font, bold, heading, columns, [.. columns.Select(column => widths[column])]));
            }

            return groups;
        }
    }

    public double GetHeight(int lines) => lines * LineHeight + 2 * _padding;

    /// <summary>How many lines of text a row needs.</summary>
    public int CountLines(ReportRow row) => row.IsWide ? 1 : Break(row).Max(starts => starts.Count);

    private List<int>[] Break(ReportRow row) => [.. _columns.Select((column, i) => GetFont(row.Cells[column]).Break(row.Cells[column].Text, GetRoom(row.Cells[column], i)))];

    private ReportFont GetFont(ReportCell cell) => cell.IsBold ? _bold : _font;

    private double GetRoom(ReportCell cell, int index) => Math.Max(20, _widths[index] - 2 * CellPadding - cell.Depth * StepWidth);

    /// <summary>Draws some of the rows, and what is above them.</summary>
    /// <param name="firstLine">The first line of the first row that is on this page.</param>
    /// <param name="lastRow">The row after the last one, or the one that goes on on the next page.</param>
    /// <param name="lastLine">How many lines of the last row are still on this page.</param>
    public void Draw(IReportCanvas canvas, ReportTable table, double left, double top, int firstRow, int firstLine, int lastRow, int lastLine)
    {
        DrawHeading(canvas, left, top);
        var rows = new List<DrawnRow>();
        double y = top + HeadingHeight;
        for (int i = firstRow; i < lastRow || (i == lastRow && lastLine > (i == firstRow ? firstLine : 0)); i++)
        {
            var row = table.Rows[i];
            var starts = row.IsWide ? [[0]] : Break(row);
            int first = i == firstRow ? firstLine : 0, last = i == lastRow ? lastLine : starts.Max(lines => lines.Count);
            rows.Add(new DrawnRow(row, starts, first, last, y));
            y += GetHeight(last - first);
        }

        DrawBackgrounds(canvas, rows, left, y);
        foreach (var row in rows)
        {
            if (row.Row.IsWide) DrawNote(canvas, row, left);
            else DrawCells(canvas, row, left);
        }

        for (int i = 0; i < _columns.Length; i++)
        {
            if (_table.Columns[_columns[i]].StartsSide) canvas.FillRectangle(ReportColors.Line, new Rect(left + _widths[..i].Sum(), top, Line, y - top));
        }

        if (_table.IsCode) return;
        foreach (var row in rows.Skip(1)) canvas.FillRectangle(ReportColors.Line, new Rect(left, row.Y, Width, Line));
    }

    /// <summary>Repeats which side is which, and the names of the columns.</summary>
    private void DrawHeading(IReportCanvas canvas, double left, double top)
    {
        if (HeadingHeight == 0) return;
        canvas.FillRectangle(ReportColors.Note, new Rect(left, top, Width, HeadingHeight));
        if (_hasSides)
        {
            double middle = _widths[..Array.FindIndex(_columns, column => _table.Columns[column].StartsSide)].Sum();
            DrawPath(_report.Left.Path, 0, middle);
            DrawPath(_report.Right.Path, middle, Width);
            canvas.FillRectangle(ReportColors.Line, new Rect(left, top + heading(), Width, Line));

            void DrawPath(string path, double from, double to)
            {
                string text = _heading.Shorten(path, to - from - 2 * CellPadding);
                _heading.Draw(canvas, ReportColors.Text, text, 0, text.Length, new Point(left + from + CellPadding, top + 3));
            }
        }

        if (_nameHeight == 0) return;
        double x = left, y = top + HeadingHeight - _nameHeight + 2 + _padding;
        for (int i = 0; i < _columns.Length; i++)
        {
            var column = _table.Columns[_columns[i]];
            var starts = _bold.Break(column.Name, _widths[i] - 2 * CellPadding);
            for (int line = 0; line < Math.Min(MaxNameLines, starts.Count); line++) DrawLine(canvas, _bold, ReportColors.Text, column.Name, starts, line, x + CellPadding, _widths[i] - 2 * CellPadding, y + line * LineHeight, column.IsRight);
            x += _widths[i];
        }

        canvas.FillRectangle(ReportColors.Line, new Rect(left, top + HeadingHeight - Line, Width, Line));

        double heading() => HeadingHeight - _nameHeight;
    }

    /// <summary>Fills the cells. Those of the same colour on top of each other are filled at once, because fine lines could be seen between them.</summary>
    private void DrawBackgrounds(IReportCanvas canvas, List<DrawnRow> rows, double left, double bottom)
    {
        double x = left;
        for (int i = 0; i < _columns.Length; i++)
        {
            Color? current = null;
            double start = 0;
            foreach (var row in rows)
            {
                var color = row.Row.IsWide ? null : ReportColors.GetBackground(row.Row.Cells[_columns[i]].Tone);
                if (color == current) continue;
                Fill(row.Y);
                (current, start) = (color, row.Y);
            }

            Fill(bottom);
            x += _widths[i];

            void Fill(double end)
            {
                if (current is { } color) canvas.FillRectangle(color, new Rect(x, start, _widths[i], end - start));
            }
        }

        foreach (var row in rows.Where(row => row.Row.IsWide)) canvas.FillRectangle(ReportColors.Note, new Rect(left, row.Y, Width, GetHeight(1)));
    }

    private void DrawNote(IReportCanvas canvas, DrawnRow row, double left)
    {
        string text = row.Row.Cells[0].Text;
        _font.Draw(canvas, ReportColors.Quiet, text, 0, text.Length, new Point(left + Math.Max(CellPadding, (Width - _font.Measure(text)) / 2), row.Y + _padding));
    }

    private void DrawCells(IReportCanvas canvas, DrawnRow row, double left)
    {
        double x = left;
        for (int i = 0; i < _columns.Length; i++)
        {
            var cell = row.Row.Cells[_columns[i]];
            var (font, starts) = (GetFont(cell), row.Starts[i]);
            double textX = x + CellPadding + cell.Depth * StepWidth, right = x + _widths[i];
            for (int line = row.First; line < Math.Min(row.Last, starts.Count); line++)
            {
                double y = row.Y + _padding + (line - row.First) * LineHeight;
                int start = starts[line], end = line + 1 < starts.Count ? starts[line + 1] : cell.Text.Length;
                foreach (var (span, tone) in cell.Marks)
                {
                    int first = Math.Max(span.Start, start), last = Math.Min(span.End, end);
                    if (first >= last) continue;
                    var (from, to) = font.GetBounds(cell.Text, start, end, first, last);
                    (from, to) = (Math.Min(textX + from, right), Math.Min(textX + to, right));
                    if (to > from) canvas.FillRectangle(ReportColors.GetMark(tone), new Rect(from, y, to - from, LineHeight));
                }

                DrawLine(canvas, font, ReportColors.GetText(cell.Tone), cell.Text, starts, line, textX, GetRoom(cell, i), y, _table.Columns[_columns[i]].IsRight);
            }

            x = right;
        }
    }

    private static void DrawLine(IReportCanvas canvas, ReportFont font, Color color, string text, List<int> starts, int line, double x, double room, double y, bool isRight)
    {
        int start = starts[line], end = line + 1 < starts.Count ? starts[line + 1] : text.Length;
        if (isRight) x += Math.Max(0, room - font.Measure(text[start..end]));
        font.Draw(canvas, color, text, start, end, new Point(x, y));
    }

    /// <param name="Starts">Where the lines of each cell begin.</param>
    /// <param name="First">The first line that is on this page.</param>
    /// <param name="Last">The one after the last line on this page.</param>
    private sealed record DrawnRow(ReportRow Row, List<int>[] Starts, int First, int Last, double Y);
}
