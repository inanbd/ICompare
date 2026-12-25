using System.Text;
using ICompare.Core.Diff;
using ICompare.Core.Reports;
using UglyToad.PdfPig;

namespace ICompare.Core.Tests.Reports;

public sealed class ReportFileTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-tests").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static Report CreateReport(params ReportPart[] parts) => new(
        "a <b> & c", "Comparison of two \"text\" files", "2 differences", new DateTime(2026, 5, 1, 12, 30, 0),
        new ReportSource(@"C:\old\<img src=x onerror=alert(1)>.txt", ["10 bytes"]), new ReportSource(@"C:\new\b.txt", ["12 bytes", "SHA-256 00"]), ["Upper and lower case are the same"], parts);

    private static string Write(Report report)
    {
        var writer = new StringWriter();
        HtmlReport.Write(report, writer);
        return writer.ToString();
    }

    [Fact]
    public void WritesAWebPage()
    {
        var table = new ReportTable(
            [new ReportColumn("No.", 4, IsRight: true), new ReportColumn("Text", null, StartsSide: true)],
            [
                new ReportRow([new ReportCell("1", ReportTone.Quiet), new ReportCell("if (a < b && c)", ReportTone.Changed, [new ReportMark(new TextSpan(6, 1), ReportTone.LeftOnly)])]),
                ReportRow.CreateNote("5 equal lines"),
                new ReportRow([new ReportCell("", ReportTone.Gap), new ReportCell("x", Depth: 2, IsBold: true)]),
            ],
            IsCode: true, HasNames: true);
        string html = Write(CreateReport(table, new ReportPicture("Left", [0x89, 1, 2], 20, 10)));
        Assert.StartsWith("<!DOCTYPE html>", html);
        Assert.Contains("<h1>a &lt;b&gt; &amp; c</h1>", html);
        Assert.DoesNotContain("<img src=x", html);
        Assert.Contains("<tr><td class=\"n q\">1</td><td class=\"b c\">if (a <mark class=\"l\">&lt;</mark> b &amp;&amp; c)</td></tr>", html);
        Assert.Contains("<td colspan=\"2\">5 equal lines</td>", html);
        Assert.Contains("<td class=\"n g\"></td><td class=\"b s\" style=\"padding-left:44px\">x</td>", html);
        Assert.Contains("src=\"data:image/png;base64,iQEC\"", html);
        Assert.Contains("<li>Upper and lower case are the same</li>", html);
        Assert.Contains("default-src 'none'", html);
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain("http://", html);
        Assert.DoesNotContain("https://", html);
    }

    [Fact]
    public void ReplacesAFileOnlyWhenItIsComplete()
    {
        string path = Path.Combine(_folder, "report.html");
        File.WriteAllText(path, "before");
        var rows = Enumerable.Range(0, 5000).Select(i => new ReportRow([new ReportCell($"{i}")])).ToArray();
        var report = CreateReport(new ReportTable([new ReportColumn("", null)], rows, false, false));
        using var source = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => HtmlReport.Save(report, path, new Once(source.Cancel), source.Token));
        Assert.Equal("before", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(_folder));

        HtmlReport.Save(report, path);
        Assert.Contains("<td>4999</td>", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(_folder));
    }

    [Fact]
    public void WritesAPdfFile()
    {
        using var file = new MemoryStream();
        var pdf = new PdfFile(file);
        int pages = pdf.Reserve();
        int font = pdf.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        var numbers = new List<int>();
        foreach (string text in new[] { "First page", "Second page" })
        {
            int content = pdf.AddData(Encoding.ASCII.GetBytes($"BT /F1 12 Tf 50 700 Td ({text}) Tj ET"));
            numbers.Add(pdf.Add($"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 595 842] /Contents {content} 0 R /Resources << /Font << /F1 {font} 0 R >> >> >>"));
        }

        pdf.Add(pages, $"<< /Type /Pages /Count {numbers.Count} /Kids [{string.Join(' ', numbers.Select(number => $"{number} 0 R"))}] >>");
        int root = pdf.Add($"<< /Type /Catalog /Pages {pages} 0 R >>");
        pdf.Finish(root, pdf.Add($"<< /Title {PdfFile.Encode("Prüfung ✓")} >>"));

        using var document = PdfDocument.Open(file.ToArray(), new ParsingOptions { UseLenientParsing = false });
        Assert.Equal("Prüfung ✓", document.Information.Title);
        Assert.Equal(["First page", "Second page"], document.GetPages().Select(page => page.Text));
    }

    [Fact]
    public void NoticesMissingPdfObjects()
    {
        var pdf = new PdfFile(new MemoryStream());
        pdf.Reserve();
        Assert.Throws<InvalidOperationException>(() => pdf.Finish(1, 1));
    }

    [Theory]
    [InlineData(1, "1 byte")]
    [InlineData(0, "0 bytes")]
    [InlineData(1023, "1,023 bytes")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(3L << 30, "3.00 GB")]
    public void WritesSizes(long bytes, string expected) => Assert.Equal(expected, SizeText.Format(bytes));

    private sealed class Once(Action action) : IProgress<double>
    {
        public void Report(double value) => action();
    }
}
