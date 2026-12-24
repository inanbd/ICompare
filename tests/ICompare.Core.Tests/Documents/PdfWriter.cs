using System.IO;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace ICompare.Core.Tests.Documents;

/// <summary>Creates PDF files for tests, with text that is broken into lines. The tests of the app use it too.</summary>
internal sealed class PdfWriter
{
    private const double Size = 11, Pitch = 14, Left = 70, Top = 770, Bottom = 70;

    private readonly PdfDocumentBuilder _builder = new();
    private readonly PdfDocumentBuilder.AddedFont _font;
    private readonly PdfDocumentBuilder.AddedFont _bold;
    private PdfPageBuilder _page;
    private int _pageCount;
    private double _y;

    public PdfWriter()
    {
        _font = _builder.AddStandard14Font(Standard14Font.TimesRoman);
        _bold = _builder.AddStandard14Font(Standard14Font.TimesBold);
        _page = AddPage();
    }

    /// <summary>How wide the text is.</summary>
    public double Width { get; init; } = 455;

    /// <summary>Written on every page, with "#" for the number of the page.</summary>
    public string? Footer { get; init; }

    public static void WriteText(string path, params string[] paragraphs)
    {
        var writer = new PdfWriter { Footer = "Page #" };
        foreach (string paragraph in paragraphs) writer.Add(paragraph);
        writer.Save(path);
    }

    public PdfPageBuilder AddPage()
    {
        if (_pageCount > 0) AddFooter();
        _pageCount++;
        _y = Top;
        return _page = _builder.AddPage(PageSize.A4);
    }

    /// <summary>Adds a paragraph.</summary>
    /// <param name="indent">Of all lines but the first.</param>
    public void Add(string text, double indent = 0, bool isBold = false, double size = Size, double gap = 6)
    {
        var font = isBold ? _bold : _font;
        string line = "";
        double x = Left;
        foreach (string word in text.Split(' '))
        {
            string longer = line.Length == 0 ? word : $"{line} {word}";
            if (line.Length > 0 && x + Measure(longer) > Left + Width)
            {
                AddLine();
                x = Left + indent;
                longer = word;
            }

            line = longer;
        }

        AddLine();
        _y -= gap;

        double Measure(string part) => _page.MeasureText(part, size, new PdfPoint(0, 0), font).Max(letter => letter.EndBaseLine.X);

        void AddLine()
        {
            if (_y < Bottom) AddPage();
            _page.AddText(line, size, new PdfPoint(x, _y), font);
            _y -= Pitch * size / Size;
        }
    }

    /// <summary>Adds text anywhere on the page.</summary>
    public void AddAt(double x, double y, string text, double size = Size) => _page.AddText(text, size, new PdfPoint(x, y), _font);

    public void Save(string path)
    {
        AddFooter();
        File.WriteAllBytes(path, _builder.Build());
    }

    private void AddFooter()
    {
        if (Footer is not null) _page.AddText(Footer.Replace("#", $"{_pageCount}"), Size, new PdfPoint(280, 30), _font);
    }
}
