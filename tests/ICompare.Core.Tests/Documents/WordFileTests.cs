using System.Text;
using ICompare.Core.Documents;
using static ICompare.Core.Tests.Documents.WordWriter;

namespace ICompare.Core.Tests.Documents;

public sealed class WordFileTests : IDisposable
{
    private const string Numbering =
        """
        <w:abstractNum w:abstractNumId="0">
          <w:lvl w:ilvl="0"><w:start w:val="1"/><w:numFmt w:val="decimal"/><w:lvlText w:val="%1."/></w:lvl>
          <w:lvl w:ilvl="1"><w:start w:val="1"/><w:numFmt w:val="lowerLetter"/><w:lvlText w:val="(%2)"/></w:lvl>
          <w:lvl w:ilvl="2"><w:start w:val="1"/><w:numFmt w:val="upperRoman"/><w:lvlText w:val="%1.%3"/></w:lvl>
        </w:abstractNum>
        <w:num w:numId="1"><w:abstractNumId w:val="0"/></w:num>
        """;

    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-word").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public void A_paragraph_is_a_line()
    {
        Assert.Equal(["One paragraph.", "Another one."], Read(P("One paragraph.") + P("") + $"<w:p>{R("Another ")}{R("one.")}</w:p>"));
    }

    [Fact]
    public void Only_what_can_be_seen_counts()
    {
        const string body =
            """
            <w:p><w:r><w:t xml:space="preserve">Non-breaking&#xA0;space, soft&#xAD;hyphen and the &#xFB01;nal ligature</w:t></w:r></w:p>
            <w:p><w:r><w:t>before</w:t></w:r><w:r><w:tab/><w:tab/><w:t>after</w:t></w:r></w:p>
            <w:p><w:r><w:t>one</w:t><w:br/><w:t>two</w:t><w:br w:type="page"/></w:r></w:p>
            <w:p><w:r><w:t>shown</w:t></w:r><w:r><w:rPr><w:vanish/></w:rPr><w:t>hidden</w:t></w:r><w:r><w:rPr><w:vanish w:val="0"/></w:rPr><w:t> again</w:t></w:r></w:p>
            """;
        Assert.Equal(["Non-breaking space, softhyphen and the final ligature", "before  after", "one", "two", "shown again"], Read(body));
    }

    [Fact]
    public void Tracked_changes_are_accepted()
    {
        string body =
            $"<w:p>{R("The price is ")}<w:del><w:r><w:delText>100</w:delText></w:r></w:del><w:ins>{R("250")}</w:ins>{R(" euros.")}</w:p>"
            + $"<w:p><w:pPr><w:rPr><w:del/></w:rPr></w:pPr><w:del><w:r><w:delText>A paragraph that is gone.</w:delText></w:r></w:del></w:p>"
            + $"<w:p><w:pPr><w:rPr><w:del/></w:rPr></w:pPr>{R("Two paragraphs ")}</w:p>{P("that were joined.")}"
            + $"<w:p><w:moveFrom>{R("Moved")}</w:moveFrom></w:p>{P("In between.")}<w:p><w:moveTo>{R("Moved")}</w:moveTo></w:p>";
        Assert.Equal(["The price is 250 euros.", "Two paragraphs that were joined.", "In between.", "Moved"], Read(body));
    }

    [Fact]
    public void Rows_of_tables_are_lines_unless_a_cell_has_more_than_one_paragraph()
    {
        static string Row(params string[] cells) => $"<w:tr>{string.Concat(cells.Select(cell => $"<w:tc>{cell}</w:tc>"))}</w:tr>";
        string body = $"<w:tbl>{Row(P("a"), P(""), P("c"))}{Row(P("d"), P("e") + P("f"))}<w:tr><w:trPr><w:del/></w:trPr><w:tc>{P("gone")}</w:tc></w:tr></w:tbl>{P("After")}";
        Assert.Equal(["a\t\tc", "d", "e", "f", "After"], Read(body));
    }

    [Fact]
    public void Lists_are_counted_only_if_wanted()
    {
        string body = Item("First") + Item("Detail", 1) + Item("Detail", 1) + Item("Second") + Item("Detail", 1) + Item("Deep", 2) + P("No item");
        Assert.Equal(["1. First", "(a) Detail", "(b) Detail", "2. Second", "(a) Detail", "2.I Deep", "No item"], Read(body, true, ("numbering", Numbering)));
        Assert.Equal(["First", "Detail", "Detail", "Second", "Detail", "Deep", "No item"], Read(body, false, ("numbering", Numbering)));
    }

    [Fact]
    public void Headings_get_their_numbers_from_styles()
    {
        const string styles =
            """
            <w:style w:styleId="Heading1"><w:pPr><w:numPr><w:numId w:val="1"/></w:numPr></w:pPr></w:style>
            <w:style w:styleId="Chapter"><w:basedOn w:val="Heading1"/></w:style>
            <w:style w:styleId="Loop"><w:basedOn w:val="Loop"/></w:style>
            """;
        static string Styled(string style, string text) => $"<w:p><w:pPr><w:pStyle w:val=\"{style}\"/></w:pPr>{R(text)}</w:p>";
        string body = Styled("Heading1", "Scope") + Styled("Chapter", "Terms") + Styled("Loop", "Text");
        Assert.Equal(["1. Scope", "2. Terms", "Text"], Read(body, true, ("numbering", Numbering), ("styles", styles)));
    }

    [Theory]
    [InlineData(4, "lowerRoman", "iv")]
    [InlineData(1999, "upperRoman", "MCMXCIX")]
    [InlineData(28, "lowerLetter", "bb")]
    [InlineData(112, "ordinal", "112th")]
    [InlineData(22, "ordinal", "22nd")]
    [InlineData(7, "decimalZero", "07")]
    [InlineData(7, "something new", "7")]
    public void Numbers_look_like_in_Word(int number, string format, string expected) => Assert.Equal(expected, WordNumbers.Format(number, format));

    [Fact]
    public void Footnotes_follow_the_paragraph_that_refers_to_them()
    {
        string body = $"<w:p>{R("Text")}<w:r><w:footnoteReference w:id=\"2\"/></w:r>{R(" goes on.")}</w:p>{P("Next.")}";
        string notes = $"<w:footnote w:type=\"separator\" w:id=\"0\">{P("no")}</w:footnote><w:footnote w:id=\"2\"><w:p><w:r><w:footnoteRef/></w:r>{R("A note.")}</w:p></w:footnote>";
        Assert.Equal(["Text1 goes on.", "1 A note.", "Next."], Read(body, true, ("footnotes", notes)));
        Assert.Equal(["Text goes on.", "A note.", "Next."], Read(body, false, ("footnotes", notes)));
    }

    [Fact]
    public void Headers_come_at_the_end_without_page_numbers()
    {
        const string footer = """<w:p><w:r><w:t xml:space="preserve">Page </w:t></w:r><w:fldSimple w:instr=" PAGE "><w:r><w:t>7</w:t></w:r></w:fldSimple></w:p>""";
        const string section =
            """<w:sectPr><w:headerReference w:type="default" r:id="header"/><w:footerReference w:type="default" r:id="footer"/><w:footerReference w:type="first" r:id="footnotes"/></w:sectPr>""";
        Assert.Equal(["Text", "— Headers and footers —", "Contract", "Page #"], Read(P("Text") + section, true, ("header", P("Contract")), ("footer", footer)));
    }

    [Fact]
    public void Fields_show_their_result()
    {
        static string Mark(string type) => $"<w:r><w:fldChar w:fldCharType=\"{type}\"/></w:r>";
        string field = $"{Mark("begin")}<w:r><w:instrText> REF x </w:instrText></w:r>{Mark("separate")}{R("section 4")}{Mark("end")}";
        string box = $"<w:r><w:fldChar w:fldCharType=\"begin\"><w:ffData><w:checkBox><w:default w:val=\"0\"/><w:checked/></w:checkBox></w:ffData></w:fldChar></w:r>{Mark("end")}";
        Assert.Equal(["See section 4.", "☒ Yes"], Read($"<w:p>{R("See ")}{field}{R(".")}</w:p><w:p>{box}{R(" Yes")}</w:p>"));
    }

    [Fact]
    public void Text_boxes_follow_their_paragraph_and_are_read_once()
    {
        const string body =
            """
            <w:p><w:r><w:t>Text</w:t></w:r><w:r><mc:AlternateContent xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006">
              <mc:Choice><w:drawing><w:txbxContent><w:p><w:r><w:t>In a box</w:t></w:r></w:p></w:txbxContent></w:drawing></mc:Choice>
              <mc:Fallback><w:pict><w:txbxContent><w:p><w:r><w:t>In a box</w:t></w:r></w:p></w:txbxContent></w:pict></mc:Fallback>
            </mc:AlternateContent></w:r></w:p>
            """;
        Assert.Equal(["Text", "In a box"], Read(body));
    }

    [Fact]
    public void Formulas_are_readable()
    {
        const string math = "xmlns:m=\"http://schemas.openxmlformats.org/officeDocument/2006/math\"";
        string body = $"<w:p><m:oMath {math}><m:f><m:num><m:r><m:t>a</m:t></m:r></m:num><m:den><m:r><m:t>b</m:t></m:r></m:den></m:f></m:oMath></w:p>";
        Assert.Equal(["a/b"], Read(body));
    }

    [Fact]
    public void The_old_format_reads_like_the_new_one()
    {
        var text = Document.Read(GetFile("old.doc"), true)!;
        Assert.Equal(DocumentFormat.OldWord, text.Format);
        Assert.Equal(
            [
                "Services agreement “final”", "First item", "The price is 250 euros per month.", "Grüße aus Łódź, 東京",
                "cell 00\tcell 01\tcell 02", "cell 10\t\tcell 12", "After the table.", "— Headers and footers —", "Contract 2026", "Page #",
            ],
            GetLines(text));
    }

    [Fact]
    public void The_message_tells_why_a_file_cannot_be_read()
    {
        Assert.Contains("password", Assert.Throws<NotSupportedException>(() => Document.Read(GetFile("locked.docx"), false)).Message);

        // In the old format, a bit in the header says so.
        byte[] old = File.ReadAllBytes(GetFile("old.doc"));
        int header = old.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xEC, 0xA5]);
        old[header + 0x0B] |= 1;
        string path = Path.Combine(_folder, "locked.doc");
        File.WriteAllBytes(path, old);
        Assert.Contains("password", Assert.Throws<NotSupportedException>(() => Document.Read(path, false)).Message);

        File.WriteAllBytes(path, old[..3000]);
        Assert.Contains("damaged", Assert.Throws<NotSupportedException>(() => Document.Read(path, false)).Message);
    }

    [Fact]
    public void Endless_nesting_is_refused()
    {
        string path = Path.Combine(_folder, "deep.docx");
        Write(path, $"<w:p>{string.Concat(Enumerable.Repeat("<w:smartTag>", 5000))}{string.Concat(Enumerable.Repeat("</w:smartTag>", 5000))}</w:p>");
        Assert.Throws<NotSupportedException>(() => Document.Read(path, false));
    }

    [Fact]
    public void Other_files_are_no_documents()
    {
        string path = Path.Combine(_folder, "a.docx");
        File.WriteAllText(path, "Only text");
        Assert.Null(Document.Read(path, false));
        File.WriteAllText(path, "");
        Assert.Null(Document.Read(path, false));
    }

    private static string GetFile(string name) => Path.Combine(AppContext.BaseDirectory, "Documents", "Files", name);

    private static string[] GetLines(DocumentText text) => Encoding.UTF8.GetString(text.Text.Span).Split('\n');

    private string[] Read(string body, bool withNumbers = false, params (string Type, string Content)[] parts)
    {
        string path = Path.Combine(_folder, $"{Guid.NewGuid()}.docx");
        Write(path, body, parts);
        var text = Document.Read(path, withNumbers)!;
        Assert.Equal(DocumentFormat.Word, text.Format);
        return GetLines(text);
    }
}
