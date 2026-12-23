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
        WorkbookWriter.Write(path, ("Orders",
            """
            <row r="1"><c r="A1" t="s"><v>0</v></c><c r="B1" t="s"><v>1</v></c><c r="C1" t="inlineStr"><is><t>When</t></is></c></row>
            <row r="2"><c r="A2" t="s"><v>2</v></c><c r="B2"><v>0.30000000000000004</v></c><c r="C2" s="1"><v>45658</v></c></row>
            <row r="4"><c r="A4" t="b"><v>1</v></c><c r="B4" t="e"><v>#DIV/0!</v></c><c r="C4" s="1"><v>45658.5</v></c></row>
            <row r="5"><c r="A5" s="2"><v>1.333333333333333</v></c><c r="B5" s="2"><v>0.0000173611111</v></c><c r="C5" s="3"><v>0.25</v></c></row>
            """), ("Empty", ""));
        using var table = Table.Open(path);
        Assert.Equal(["Orders", "Empty"], table.Sheets);
        Assert.Equal(("Orders", "Excel"), (table.Sheet, table.Description));
        Assert.Equal("Name|Price|When/a\tb \"c\"\\nd|0.3|2025-01-01/||/TRUE|#DIV/0!|2025-01-01 12:00:00/32:00:00|00:00:01.5|06:00:00", Show(table));
        using var other = Table.Open(path, "empty");
        Assert.Equal(("Empty", 0), (other.Sheet, other.RowCount));
        Assert.Equal(FileKind.Table, FileKinds.Detect(path, NoFile.Path));
    }

    [Theory]
    [InlineData(3 / 7.0, "0.428571428571429")]
    [InlineData(0.4285714285714285, "0.428571428571429")]
    [InlineData(0.428571428571429, "0.428571428571429")]
    [InlineData(-3 / 7.0, "-0.428571428571429")]
    [InlineData(0.1 + 0.2, "0.3")]
    [InlineData(1234567890123.45, "1234567890123.45")]
    [InlineData(123456789012345, "123456789012345")]
    [InlineData(1e21, "1E+21")]
    [InlineData(1.5e-20, "1.5E-20")]
    [InlineData(0, "0")]
    [InlineData(100, "100")]
    [InlineData(double.NaN, "NaN")]
    public void WritesNumbersLikeExcel(double number, string expected) => Assert.Equal(expected, Workbook.Format(number));

    [Fact]
    public void RefusesWhatIsNotATable()
    {
        string binary = Path.Combine(_folder, "a.csv"), damaged = Path.Combine(_folder, "b.xls"), zip = Path.Combine(_folder, "c.xlsx");
        File.WriteAllBytes(binary, [1, 0, 0, 2, 0, 5, 0, 0]);
        File.WriteAllBytes(damaged, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, .. new byte[600]]);
        WorkbookWriter.Write(zip, ("A", "<row"));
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
}
