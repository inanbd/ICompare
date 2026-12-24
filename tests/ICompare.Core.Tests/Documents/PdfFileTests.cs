using System.Text;
using ICompare.Core.Documents;

namespace ICompare.Core.Tests.Documents;

public sealed class PdfFileTests : IDisposable
{
    private const string Words =
        "the parties agree that all payments under this contract are due within thirty days after the invoice was received and that interest is charged on late payments";

    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-pdf").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public void Lines_are_joined_to_paragraphs()
    {
        string[] paragraphs = [.. Enumerable.Range(1, 60).Select(i => MakeParagraph(i, 1 + i % 5))];
        var text = Read(writer => { foreach (string paragraph in paragraphs) writer.Add(paragraph); });
        Assert.Equal(DocumentFormat.Pdf, text.Format);
        Assert.True(text.PageCount > 3);
        Assert.Equal([.. paragraphs, "— Headers and footers —", "Page #"], GetLines(text));
    }

    [Fact]
    public void One_more_word_changes_one_paragraph()
    {
        // The lines and pages after it end somewhere else.
        string[] left = [.. Enumerable.Range(1, 40).Select(i => MakeParagraph(i, 3))], right = [.. left];
        right[4] += " And here is one more sentence that makes this longer.";
        string[] Compare(string[] paragraphs) => GetLines(Read(writer => { foreach (string paragraph in paragraphs) writer.Add(paragraph); }));
        Assert.Single(Compare(left).Zip(Compare(right)), pair => pair.First != pair.Second);
    }

    [Fact]
    public void Lists_and_headings_stay_apart()
    {
        string item = "1. " + MakeParagraph(1, 1);
        var text = Read(writer =>
        {
            writer.Add("Terms of payment", isBold: true, size: 14);
            writer.Add(MakeParagraph(2, 3), gap: 0);
            writer.Add(item, indent: 14, gap: 0);
            writer.Add("2. Short", gap: 0);
            writer.Add("3. Short too");
            writer.Add(MakeParagraph(3, 3));
        });
        Assert.Equal(["Terms of payment", MakeParagraph(2, 3), item, "2. Short", "3. Short too", MakeParagraph(3, 3)], GetLines(text)[..6]);
    }

    [Fact]
    public void Cells_of_a_row_are_on_one_line()
    {
        var text = Read(writer =>
        {
            for (int row = 0; row < 3; row++)
            {
                for (int column = 0; column < 3; column++) writer.AddAt(70 + 150 * column, 700 - 20 * row, $"cell {row}{column}");
            }
        });
        Assert.Equal(["cell 00\tcell 01\tcell 02", "cell 10\tcell 11\tcell 12", "cell 20\tcell 21\tcell 22"], GetLines(text)[..3]);
    }

    [Fact]
    public void Words_are_put_together_again_after_a_hyphen()
    {
        var text = Read(writer =>
        {
            writer.AddAt(70, 700, "The well-known agreement is described here, and the agree-");
            writer.AddAt(70, 686, "ment on payments, which is about as long as this, is well-");
            writer.AddAt(70, 672, "known.");
        });
        Assert.Equal("The well-known agreement is described here, and the agreement on payments, which is about as long as this, is well-known.", GetLines(text)[0]);
    }

    [Fact]
    public void Turned_pages_are_read_like_others()
    {
        string[] lines = GetLines(Document.Read(GetFile("sideways.pdf"), false)!);
        Assert.Contains("After the table.", lines);
        Assert.Contains("cell 00\tcell 01\tcell 02", lines);
        Assert.Contains("Grüße aus Łódź, 東京", lines);
    }

    [Fact]
    public void Pages_without_text_are_counted()
    {
        var text = Read(writer =>
        {
            writer.AddAt(70, 700, "Text");
            writer.AddPage();
            writer.AddPage();
        }, footer: null);
        Assert.Equal((3, 2), (text.PageCount, text.EmptyPageCount));
    }

    [Fact]
    public void Many_pages_are_read_in_the_right_order_and_with_progress()
    {
        var progress = new Counter();
        string path = Path.Combine(_folder, "a.pdf");
        var writer = new PdfWriter();
        for (int i = 1; i <= 100; i++)
        {
            writer.AddAt(70, 400, $"Chapter {i} of the story.");
            writer.AddPage();
        }

        writer.Save(path);
        var text = Document.Read(path, false, progress)!;
        Assert.Equal(Enumerable.Range(1, 100).Select(i => $"Chapter {i} of the story."), GetLines(text));
        Assert.Equal(1, progress.Last);
        Assert.ThrowsAny<OperationCanceledException>(() => Document.Read(path, false, null, new CancellationToken(true)));
    }

    [Fact]
    public void The_message_tells_why_a_file_cannot_be_read()
    {
        Assert.Contains("password", Assert.Throws<NotSupportedException>(() => Document.Read(GetFile("locked.pdf"), false)).Message);
        string path = Path.Combine(_folder, "a.pdf");
        File.WriteAllText(path, "%PDF-1.7\nnothing else");
        Assert.Contains("damaged", Assert.Throws<NotSupportedException>(() => Document.Read(path, false)).Message);
    }

    [Theory]
    [InlineData("Page 3 of 9", "Page 4 of 9", 1, "Page # of #")]
    [InlineData("Report 2026 - 3", "Report 2026 - 4", 1, "Report 2026 - #")]
    [InlineData("iv", "vi", 2, "#")]
    [InlineData("Total 30", "Total 50", 1, null)]
    [InlineData("Section 1", "Chapter 2", 1, null)]
    public void Page_numbers_must_count_pages(string text, string other, int distance, string? expected) => Assert.Equal(expected, PdfMargins.Mask(text, other, distance, 9));

    [Fact]
    public void Text_from_right_to_left_is_read_in_its_order()
    {
        // "שלום 12", as it stands on the page: the number is on the left, and the word is written from the right.
        List<PdfGlyph> glyphs = [];
        string text = "12 םולש";
        for (int i = 0; i < text.Length; i++) glyphs.Add(new PdfGlyph(text[i].ToString(), 100 + 6 * i, 700, 106 + 6 * i, 700, 11, false));
        Assert.Equal("שלום 12", Assert.Single(PdfLineBuilder.Build(glyphs, 595, 842).Lines).Text);
    }

    private static string MakeParagraph(int number, int sentences)
    {
        // Something different for each, with lines of different lengths.
        string[] words = Words.Split(' ');
        var sentence = Enumerable.Range(0, sentences).Select(i => $"In case {number} of {i + 3}, {string.Join(' ', words.Skip(number % 7 + i).Take(12 + (number * 5 + i) % 14))}.");
        return string.Join(' ', sentence);
    }

    private static string GetFile(string name) => Path.Combine(AppContext.BaseDirectory, "Documents", "Files", name);

    private static string[] GetLines(DocumentText text) => Encoding.UTF8.GetString(text.Text.Span).Split('\n');

    private DocumentText Read(Action<PdfWriter> write, string? footer = "Page #")
    {
        string path = Path.Combine(_folder, $"{Guid.NewGuid()}.pdf");
        var writer = new PdfWriter { Footer = footer };
        write(writer);
        writer.Save(path);
        return Document.Read(path, false)!;
    }

    private sealed class Counter : IProgress<double>
    {
        public double Last { get; private set; }

        public void Report(double value)
        {
            lock (this) Last = Math.Max(Last, value);
        }
    }
}
