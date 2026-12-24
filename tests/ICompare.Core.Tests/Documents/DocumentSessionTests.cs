using System.IO.Compression;
using ICompare.Core.Diff;
using ICompare.Core.Documents;
using ICompare.Core.Text;

namespace ICompare.Core.Tests.Documents;

public sealed class DocumentSessionTests : IDisposable
{
    private static readonly string[] Contract =
    [
        "Services agreement",
        "The customer pays 100 euros per month, and the first payment is due when the agreement is signed by both parties.",
        "Either party can end this agreement with a notice of thirty days to the end of a month.",
    ];

    private static readonly CompareOptions IgnoreGaps = new() { Whitespace = WhitespaceMode.IgnoreAmount };

    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-documents").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public async Task Word_PDF_and_text_files_can_be_compared_with_each_other()
    {
        string word = GetPath("a.docx"), pdf = GetPath("a.pdf"), text = GetPath("a.txt");
        WordWriter.WriteText(word, Contract);
        PdfWriter.WriteText(pdf, Contract);
        File.WriteAllText(text, string.Join("\r\n\r\n", Contract), System.Text.Encoding.Unicode);

        using (var session = await TextCompareSession.OpenDocumentsAsync(word, pdf, IgnoreGaps))
        {
            // Only the PDF file has a footer.
            Assert.Equal(new DiffHunk(3, 0, 3, 2), Assert.Single(session.Diff.Hunks));
            Assert.Equal((DocumentFormat.Word, DocumentFormat.Pdf), (session.GetSource(CompareSide.Left)?.Format, session.GetSource(CompareSide.Right)?.Format));
            Assert.Equal(1, session.GetSource(CompareSide.Right)!.PageCount);
        }

        using (var session = await TextCompareSession.OpenDocumentsAsync(text, word, IgnoreGaps))
        {
            Assert.Empty(session.Diff.Hunks);
            Assert.Null(session.GetSource(CompareSide.Left));
            Assert.Equal("UTF-16 LE", session.GetFormat(CompareSide.Left).DisplayName);
            Assert.False(session.HasSameBytes);
        }
    }

    [Fact]
    public async Task Changed_words_are_found_and_nothing_can_be_edited()
    {
        string left = GetPath("a.docx"), right = GetPath("b.docx");
        WordWriter.WriteText(left, Contract);
        WordWriter.WriteText(right, [Contract[0], Contract[1].Replace("100", "250"), "A new paragraph about something else.", Contract[2]]);
        using var session = await TextCompareSession.OpenDocumentsAsync(left, right, IgnoreGaps);
        var hunk = Assert.Single(session.Diff.Hunks);
        Assert.Equal(new DiffHunk(1, 1, 1, 2), hunk);
        var row = new DisplayRows(session)[1];
        Assert.Equal("10", row.Left!.Text.Substring(row.Left.Highlights[0].Start, row.Left.Highlights[0].Length));

        Assert.Contains("only be compared", session.GetObstacle(CompareSide.Left));
        Assert.Throws<InvalidOperationException>(() => session.CopyHunk(0, CompareSide.Right));
    }

    [Fact]
    public async Task Equal_text_does_not_mean_equal_files()
    {
        string left = GetPath("a.docx"), right = GetPath("b.docx"), copy = GetPath("c.docx");
        WordWriter.WriteText(left, Contract);
        WordWriter.Write(right, string.Concat(Contract.Select(text => $"<w:p><w:r><w:rPr><w:b/></w:rPr><w:t>{text}</w:t></w:r></w:p>")));
        File.Copy(left, copy);
        using (var session = await TextCompareSession.OpenDocumentsAsync(left, right, IgnoreGaps)) Assert.Equal((0, false), (session.Diff.Hunks.Length, session.HasSameBytes));
        using (var session = await TextCompareSession.OpenDocumentsAsync(left, copy, IgnoreGaps)) Assert.Equal((0, true), (session.Diff.Hunks.Length, session.HasSameBytes));
    }

    [Fact]
    public async Task Numbers_of_lists_can_be_left_out_only_between_Word_files()
    {
        const string numbering =
            """<w:abstractNum w:abstractNumId="0"><w:lvl w:ilvl="0"><w:start w:val="1"/><w:lvlText w:val="%1."/></w:lvl></w:abstractNum><w:num w:numId="1"><w:abstractNumId w:val="0"/></w:num>""";
        string left = GetPath("a.docx"), right = GetPath("b.docx"), text = GetPath("b.txt");
        WordWriter.Write(left, WordWriter.Item("One") + WordWriter.Item("Three"), ("numbering", numbering));
        WordWriter.Write(right, WordWriter.Item("One") + WordWriter.Item("Two") + WordWriter.Item("Three"), ("numbering", numbering));
        File.WriteAllText(text, "1. One\n2. Three");

        using (var session = await TextCompareSession.OpenDocumentsAsync(left, right, IgnoreGaps))
        {
            Assert.True(session.HasNumbersChoice);
            Assert.Equal(new DiffHunk(1, 0, 1, 1), Assert.Single(session.Diff.Hunks));
        }

        using (var session = await TextCompareSession.OpenDocumentsAsync(left, right, IgnoreGaps, withNumbers: true)) Assert.Equal("3. Three", session.Right.GetLineText(2));
        using (var session = await TextCompareSession.OpenDocumentsAsync(left, text, IgnoreGaps))
        {
            Assert.False(session.HasNumbersChoice);
            Assert.Empty(session.Diff.Hunks);
        }
    }

    [Fact]
    public async Task Files_that_cannot_be_compared_are_refused_with_a_reason()
    {
        string word = GetPath("a.docx"), text = GetPath("a.txt"), binary = GetPath("a.bin"), scan = GetPath("scan.pdf");
        WordWriter.WriteText(word, Contract);
        File.WriteAllText(text, "Text");
        File.WriteAllBytes(binary, [0, 1, 2, 0, 0, 3]);
        new PdfWriter().Save(scan);

        Assert.Contains("no Word or PDF", await GetProblem(text, text));
        Assert.Contains("a.bin is not text", await GetProblem(word, binary));
        Assert.Contains("only pictures", await GetProblem(word, scan));
        Assert.Contains("a.docx is damaged", await GetProblem(Damage(word), text));

        async Task<string> GetProblem(string left, string right) =>
            (await Assert.ThrowsAsync<NotSupportedException>(() => TextCompareSession.OpenDocumentsAsync(left, right, IgnoreGaps))).Message;
    }

    [Fact]
    public async Task A_missing_side_is_empty()
    {
        string word = GetPath("a.docx");
        WordWriter.WriteText(word, Contract);
        using var session = await TextCompareSession.OpenDocumentsAsync(NoFile.Path, word, IgnoreGaps);
        Assert.False(session.HasFile(CompareSide.Left));
        Assert.Equal(3, session.Right.LineCount);
        Assert.False(session.IsChangedOnDisk(CompareSide.Right));
        File.SetLastWriteTimeUtc(word, DateTime.UtcNow.AddMinutes(1));
        Assert.True(session.IsChangedOnDisk(CompareSide.Right));
    }

    [Fact]
    public async Task Documents_in_archives_can_be_compared()
    {
        string word = GetPath("a.docx"), archive = GetPath("a.zip");
        WordWriter.WriteText(word, Contract);
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create)) zip.CreateEntryFromFile(word, "docs/a.docx");
        string inside = Path.Combine(archive, "docs", "a.docx");
        Assert.Equal(FileKind.Document, FileKinds.Detect(word, inside));
        using var session = await TextCompareSession.OpenDocumentsAsync(word, inside, IgnoreGaps);
        Assert.True(session.HasSameBytes);
    }

    [Fact]
    public void Kinds_of_files_are_recognised()
    {
        string word = GetPath("a.docx"), pdf = GetPath("a.pdf"), text = GetPath("a.txt"), archive = GetPath("a.zip");
        WordWriter.WriteText(word, Contract);
        PdfWriter.WriteText(pdf, Contract);
        File.WriteAllText(text, "Text");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create)) zip.CreateEntryFromFile(text, "a.txt");
        Assert.Equal(FileKind.Document, FileKinds.Detect(word, pdf));
        Assert.Equal(FileKind.Document, FileKinds.Detect(text, pdf));
        Assert.Equal(FileKind.Document, FileKinds.Detect(NoFile.Path, word));
        Assert.Equal(FileKind.Binary, FileKinds.Detect(word, archive));
        Assert.Equal(FileKind.Archive, FileKinds.Detect(archive, archive));
    }

    private static string Damage(string path)
    {
        // Without its text, but with the list of what is in it.
        byte[] content = File.ReadAllBytes(path);
        int position = content.AsSpan().LastIndexOf("word/document.xml"u8);
        content.AsSpan(content.AsSpan().IndexOf("word/document.xml"u8) + 17, 60).Clear();
        Assert.True(position > 0);
        File.WriteAllBytes(path, content);
        return path;
    }

    private string GetPath(string name) => Path.Combine(_folder, name);
}
