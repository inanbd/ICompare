using System.IO.Compression;
using System.Text;
using ICompare.Core.Tables;
using ICompare.Core.Text;

namespace ICompare.Core.Tests.Tables;

public sealed class TableTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-tests").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static string Show(Table table) =>
        string.Join('/', Enumerable.Range(0, table.RowCount).Select(row => string.Join('|', table.GetCells(row)).Replace("\n", "\\n")));

    [Theory]
    [InlineData("a,b\n1,2\n", "a|b/1|2")]
    [InlineData("a,b\r\n1,2", "a|b/1|2")]
    [InlineData("a;b\n1,5;2,5\n", "a|b/1,5|2,5")]
    [InlineData("a\tb\n1\t2\n", "a|b/1|2")]
    [InlineData("a,b\n,\n\n1,2,3\n", "a|b/|//1|2|3")]
    [InlineData("a,b\n\"x, y\",\"say \"\"hi\"\"\"\n", "a|b/x, y|say \"hi\"")]
    [InlineData("a,b\n\"x\r\ny\",\"\n\n\"\n1,2\n", "a|b/x\\ny|\\n\\n/1|2")]
    [InlineData("a,b\n5\" pipe,\"q\"r\n", "a|b/5\" pipe|qr")]
    [InlineData("sep=|\na,b|c\n", "a,b|c")]
    [InlineData("one\ntwo\n", "one/two")]
    [InlineData("", "")]
    public void ReadsCells(string text, string expected) => Assert.Equal(expected, Show(Table.FromText(text)));

    [Fact]
    public void AnOpenQuoteDoesNotSwallowTheFile()
    {
        var table = Table.FromText("a,b\n1,\"oops\n2,x\n3,y\n");
        Assert.Equal("a|b/1|oops/2|x/3|y", Show(table));
    }

    [Fact]
    public void FindsRowsLikeASimpleParser()
    {
        var random = new Random(7);
        string[] parts = ["a", "bc", "\"d,e\"", "\"f\ng\"", "\"h\"\"\n\"\"i\"", "", "\"\"", "x\"y"];
        for (int round = 0; round < 200; round++)
        {
            var rows = Enumerable.Range(0, random.Next(1, 40)).Select(_ => string.Join(',', Enumerable.Range(0, 3).Select(_ => parts[random.Next(parts.Length)]))).ToList();
            var source = TextSource.Open(new MemoryByteSource(Encoding.UTF8.GetBytes(string.Join('\n', rows) + "\n")), null, null, null, default, blockSize: 16);
            var index = RowIndex.Build(source, ',', 0, null, default);
            Assert.Equal(rows.Count, index.Count);
            using var reader = new RowReader(source, ',');
            for (int i = 0; i < rows.Count; i++)
            {
                reader.Read(index.GetBounds(i));
                var expected = new CellList();
                expected.Parse(rows[i], ',');
                Assert.Equal(expected.ToArray(), reader.Cells.ToArray());
            }
        }
    }

    [Theory]
    [InlineData(1200)]
    [InlineData(1252)]
    [InlineData(65001)]
    public void ReadsAllEncodings(int codePage)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var encoding = Encoding.GetEncoding(codePage);
        string path = Path.Combine(_folder, "a.csv");
        File.WriteAllBytes(path, [.. encoding.GetPreamble(), .. encoding.GetBytes("name,text\nMüller,\"a\nß\"\nÖz,x\n")]);
        using var table = Table.Open(path);
        Assert.Equal("name|text/Müller|a\\nß/Öz|x", Show(table));
    }

    [Fact]
    public void ReadsExcelFiles()
    {
        string path = Path.Combine(_folder, "a.xlsx");
        WriteWorkbook(path, ("Orders",
            """
            <row r="1"><c r="A1" t="s"><v>0</v></c><c r="B1" t="s"><v>1</v></c><c r="C1" t="inlineStr"><is><t>When</t></is></c></row>
            <row r="2"><c r="A2" t="s"><v>2</v></c><c r="B2"><v>0.30000000000000004</v></c><c r="C2" s="1"><v>45658</v></c></row>
            <row r="4"><c r="A4" t="b"><v>1</v></c><c r="B4" t="e"><v>#DIV/0!</v></c><c r="C4" s="1"><v>45658.5</v></c></row>
            """), ("Empty", ""));
        using var table = Table.Open(path);
        Assert.Equal(["Orders", "Empty"], table.Sheets);
        Assert.Equal(("Orders", "Excel"), (table.Sheet, table.Description));
        Assert.Equal("Name|Price|When/a\tb \"c\"\\nd|0.3|2025-01-01/||/TRUE|#DIV/0!|2025-01-01 12:00:00", Show(table));
        using var other = Table.Open(path, "empty");
        Assert.Equal(("Empty", 0), (other.Sheet, other.RowCount));
        Assert.Equal(FileKind.Table, FileKinds.Detect(path, NoFile.Path));
    }

    [Fact]
    public void RefusesWhatIsNotATable()
    {
        string binary = Path.Combine(_folder, "a.csv"), damaged = Path.Combine(_folder, "b.xls"), zip = Path.Combine(_folder, "c.xlsx");
        File.WriteAllBytes(binary, [1, 0, 0, 2, 0, 5, 0, 0]);
        File.WriteAllBytes(damaged, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, .. new byte[600]]);
        WriteWorkbook(zip, ("A", "<row"));
        Assert.Throws<NotSupportedException>(() => Table.Open(binary));
        Assert.Throws<NotSupportedException>(() => Table.Open(damaged));
        Assert.Throws<NotSupportedException>(() => Table.Open(zip));
        Assert.Equal(FileKind.Binary, FileKinds.Detect(binary, binary));
    }

    [Fact]
    public void KnowsTablesByTheirNames()
    {
        string csv = Path.Combine(_folder, "a.csv"), text = Path.Combine(_folder, "a.txt");
        File.WriteAllText(csv, "a,b");
        File.WriteAllText(text, "a,b");
        Assert.Equal(FileKind.Table, FileKinds.Detect(csv, csv));
        Assert.Equal(FileKind.Table, FileKinds.Detect(csv, text));
        Assert.Equal(FileKind.Text, FileKinds.Detect(text, text));
    }

    /// <summary>Writes the smallest file that Excel opens. Style 1 is a date.</summary>
    private static void WriteWorkbook(string path, params (string Name, string Rows)[] sheets)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        const string main = "xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"";
        const string office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string package = "http://schemas.openxmlformats.org/package/2006";
        const string content = "application/vnd.openxmlformats-officedocument.spreadsheetml";
        Add("[Content_Types].xml",
            $"""<Types xmlns="{package}/content-types"><Default Extension="xml" ContentType="application/xml"/><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Override PartName="/xl/workbook.xml" ContentType="{content}.sheet.main+xml"/></Types>""");
        Add("_rels/.rels", $"""<Relationships xmlns="{package}/relationships"><Relationship Id="rId1" Type="{office}/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
        Add("xl/workbook.xml",
            $"""<workbook {main} xmlns:r="{office}"><sheets>{string.Concat(sheets.Select((sheet, i) => $"<sheet name=\"{sheet.Name}\" sheetId=\"{i + 1}\" r:id=\"rId{i + 1}\"/>"))}</sheets></workbook>""");
        Add("xl/_rels/workbook.xml.rels",
            $"""<Relationships xmlns="{package}/relationships">{string.Concat(sheets.Select((_, i) => $"<Relationship Id=\"rId{i + 1}\" Type=\"{office}/worksheet\" Target=\"worksheets/sheet{i + 1}.xml\"/>"))}<Relationship Id="rId98" Type="{office}/styles" Target="styles.xml"/><Relationship Id="rId99" Type="{office}/sharedStrings" Target="sharedStrings.xml"/></Relationships>""");
        Add("xl/styles.xml", $"""<styleSheet {main}><cellXfs count="2"><xf numFmtId="0"/><xf numFmtId="14" applyNumberFormat="1"/></cellXfs></styleSheet>""");
        Add("xl/sharedStrings.xml", $"""<sst {main}><si><t>Name</t></si><si><t>Price</t></si><si><t>a	b "c"&#10;d</t></si></sst>""");
        for (int i = 0; i < sheets.Length; i++) Add($"xl/worksheets/sheet{i + 1}.xml", $"<worksheet {main}><sheetData>{sheets[i].Rows}</sheetData></worksheet>");

        void Add(string name, string text)
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write(text);
        }
    }
}
