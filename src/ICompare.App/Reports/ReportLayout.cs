using System.Windows;
using System.Windows.Media;
using ICompare.Core.Reports;

namespace ICompare.App.Reports;

/// <summary>Divides a report into pages. The same pages go to a printer or into a PDF file.</summary>
/// <remarks>Lengths are in units of 1/96 inch, as everywhere in WPF.</remarks>
internal sealed class ReportLayout
{
    private const double Margin = 48, Gap = 16, Point = 96.0 / 72;
    private const string TextFonts = "Segoe UI", CodeFonts = "Consolas, Courier New";

    private readonly ReportFont _title = new(TextFonts, 14 * Point, FontWeights.SemiBold);
    private readonly ReportFont _heading = new(TextFonts, 9 * Point, FontWeights.SemiBold);
    private readonly ReportFont _text = new(TextFonts, 8.5 * Point, FontWeights.Normal);
    private readonly ReportFont _small = new(TextFonts, 7.5 * Point, FontWeights.Normal);
    private readonly Report _report;
    private readonly double _width, _bottom;
    private readonly List<List<Action<IReportCanvas>>> _pages = [];
    private double _y;

    /// <exception cref="OperationCanceledException">The user has stopped it.</exception>
    public ReportLayout(Report report, Size size, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        _report = report;
        Size = size;
        _width = size.Width - 2 * Margin;
        _bottom = size.Height - Margin - _small.LineHeight - 8;
        StartPage();
        AddStart();
        for (int i = 0; i < report.Parts.Count; i++)
        {
            if (report.Parts[i] is ReportTable table) AddTable(table, progress, cancellationToken);
            else if (report.Parts[i] is ReportPicture picture) AddPictures(picture, i + 1 < report.Parts.Count ? report.Parts[++i] as ReportPicture : null);
        }
    }

    public Size Size { get; }

    public int PageCount => _pages.Count;

    /// <summary>Where the contents of a page begin that is not the first one.</summary>
    private double Top => Margin + _small.LineHeight + 8;

    public void Draw(int page, IReportCanvas canvas)
    {
        string number = $"Page {page + 1} of {PageCount}";
        double bottom = Size.Height - Margin - _small.LineHeight;
        if (page > 0) DrawLine(canvas, _small, ReportColors.Quiet, _small.Shorten(_report.Title, _width), Margin, Margin);
        DrawLine(canvas, _small, ReportColors.Quiet, _report.Origin, Margin, bottom);
        DrawLine(canvas, _small, ReportColors.Quiet, number, Margin + _width - _small.Measure(number), bottom);
        foreach (var draw in _pages[page]) draw(canvas);
    }

    private static void DrawLine(IReportCanvas canvas, ReportFont font, Color color, string text, double x, double y) => font.Draw(canvas, color, text, 0, text.Length, new Point(x, y));

    private void StartPage()
    {
        _y = _pages.Count == 0 ? Margin : Top;
        _pages.Add([]);
    }

    private void Add(Action<IReportCanvas> draw) => _pages[^1].Add(draw);

    /// <summary>Tells what was compared, and what came out of it.</summary>
    private void AddStart()
    {
        AddText(_text, ReportColors.Quiet, _report.Kind);
        AddText(_title, ReportColors.Text, _report.Title);
        AddText(_heading, ReportColors.Accent, _report.Summary);
        _y += 10;

        double width = (_width - Gap) / 2, top = _y;
        double left = AddSide("Left", _report.Left, Margin), right = AddSide("Right", _report.Right, Margin + width + Gap);
        Add(canvas => canvas.FillRectangle(ReportColors.Line, new Rect(Margin + width + Gap / 2, top, 0.7, Math.Max(left, right) - top)));
        _y = Math.Max(left, right) + 8;
        foreach (string note in _report.Notes) AddText(_text, ReportColors.Text, note);
        if (_report.Notes.Count > 0) _y += 8;

        double AddSide(string name, ReportSource source, double x)
        {
            double y = top;
            AddLines(_small, ReportColors.Quiet, name);
            AddLines(_heading, ReportColors.Text, source.Path);
            foreach (string detail in source.Details) AddLines(_text, ReportColors.Text, detail);
            return y;

            void AddLines(ReportFont font, Color color, string text)
            {
                AddLinesAt(font, color, text, x, width, y);
                y += font.Break(text, width).Count * font.LineHeight;
            }
        }
    }

    private void AddLinesAt(ReportFont font, Color color, string text, double x, double width, double y)
    {
        var starts = font.Break(text, width);
        Add(canvas =>
        {
            for (int i = 0; i < starts.Count; i++) font.Draw(canvas, color, text, starts[i], i + 1 < starts.Count ? starts[i + 1] : text.Length, new Point(x, y + i * font.LineHeight));
        });
    }

    /// <summary>Adds a text that goes over the whole width.</summary>
    private void AddText(ReportFont font, Color color, string text)
    {
        AddLinesAt(font, color, text, Margin, _width, _y);
        _y += font.Break(text, _width).Count * font.LineHeight;
    }

    /// <summary>Adds one picture, or two next to each other.</summary>
    private void AddPictures(ReportPicture first, ReportPicture? second)
    {
        double width = second is null ? _width : (_width - Gap) / 2, height = Math.Max(GetHeight(first, width), second is null ? 0 : GetHeight(second, width));
        double caption = _heading.LineHeight + 4, room = _bottom - _y - caption;

        // A picture can be a little smaller if it does not need another page then.
        if (height > room && room < height * 0.6) StartPage();
        room = _bottom - _y - caption;
        double y = _y;
        height = Math.Max(AddPicture(first, Margin), second is null ? 0 : AddPicture(second, Margin + width + Gap));
        _y += caption + height + Gap;

        double AddPicture(ReportPicture picture, double x)
        {
            double scale = Math.Min(1, Math.Min(width / picture.Width, room / picture.Height));
            var area = new Rect(x, y + caption, picture.Width * scale, picture.Height * scale);
            string text = _heading.Shorten(picture.Caption, width);
            Add(canvas =>
            {
                DrawLine(canvas, _heading, ReportColors.Text, text, x, y);
                canvas.DrawPicture(picture, area);
                DrawFrame(canvas, area);
            });
            return area.Height;
        }

        static double GetHeight(ReportPicture picture, double width) => picture.Height * Math.Min(1, width / picture.Width);
    }

    private static void DrawFrame(IReportCanvas canvas, Rect area)
    {
        const double Line = 0.7;
        canvas.FillRectangle(ReportColors.Line, new Rect(area.X, area.Y, area.Width, Line));
        canvas.FillRectangle(ReportColors.Line, new Rect(area.X, area.Bottom - Line, area.Width, Line));
        canvas.FillRectangle(ReportColors.Line, new Rect(area.X, area.Y, Line, area.Height));
        canvas.FillRectangle(ReportColors.Line, new Rect(area.Right - Line, area.Y, Line, area.Height));
    }

    private void AddTable(ReportTable table, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (table.Legend.Length > 0) AddText(_small, ReportColors.Quiet, table.Legend);
        _y += 4;
        var groups = TableLayout.Create(table, _report, _width, table.IsCode ? CodeFonts : TextFonts, _heading);
        for (int i = 0; i < groups.Count; i++)
        {
            int group = i;
            AddRows(table, groups[i], value => progress?.Report((group + value) / groups.Count), cancellationToken);
            _y += Gap;
        }
    }

    private void AddRows(ReportTable table, TableLayout layout, Action<double> report, CancellationToken cancellationToken)
    {
        int row = 0, line = 0;
        if (_y + layout.HeadingHeight + 4 * layout.LineHeight > _bottom) StartPage();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            report((double)row / Math.Max(1, table.Rows.Count));
            double top = _y, emptyPage = _bottom - Top - layout.HeadingHeight;
            _y += layout.HeadingHeight;
            var (firstRow, firstLine) = (row, line);
            while (row < table.Rows.Count)
            {
                int lines = layout.CountLines(table.Rows[row]) - line;
                double height = layout.GetHeight(lines);
                if (_y + height <= _bottom)
                {
                    _y += height;
                    (row, line) = (row + 1, 0);
                    continue;
                }

                // Only a row that needs more than a page is divided.
                if (height > emptyPage || line > 0)
                {
                    int fitting = Math.Max((int)((_bottom - _y - layout.GetHeight(0)) / layout.LineHeight), row == firstRow && line == firstLine ? 1 : 0);
                    line += fitting;
                    if (fitting > 0) _y += layout.GetHeight(fitting);
                }

                break;
            }

            var (lastRow, lastLine, bottom) = (row, line, _y);
            Add(canvas =>
            {
                layout.Draw(canvas, table, Margin, top, firstRow, firstLine, lastRow, lastLine);
                DrawFrame(canvas, new Rect(Margin, top, layout.Width, bottom - top));
            });
            if (row == table.Rows.Count) return;
            StartPage();
        }
    }
}
