using System.Text;
using ICompare.Core.Binary;
using ICompare.Core.Diff;
using ICompare.Core.Folders;
using ICompare.Core.Reports;
using ICompare.Core.Tables;
using ICompare.Core.Tests.Folders;

namespace ICompare.Core.Tests.Reports;

public sealed class ReportTableTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-tests").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Write(string name, byte[] bytes)
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private Task<TextCompareSession> Open(string left, string right, CompareOptions? options = null) =>
        TextCompareSession.OpenAsync(Write("left.cs", Encoding.UTF8.GetBytes(left)), Write("right.cs", Encoding.UTF8.GetBytes(right)), options ?? CompareOptions.Default);

    /// <summary>One line for each row. A gap is shown as #, and marked parts are in brackets.</summary>
    private static string[] Show(ReportTable table) => [.. table.Rows.Select(row => string.Join('|', row.Cells.Select(cell =>
        cell.Tone == ReportTone.Gap ? "#" : string.Concat(cell.Split().Select(part => part.Tone == ReportTone.None ? part.Text : $"[{part.Text}]")))))];

    [Fact]
    public async Task WritesDownLines()
    {
        using var session = await Open("a\nsame\nold text\nend", "same\nnew text\nend\nmore");
        Assert.Equal(["1|a|−|#|#", "2|same||1|same", "3|[old] text|≠|2|[new] text", "4|end||3|end", "#|#|+|4|more"], Show(ReportTables.Create(session, showsAll: true)));
    }

    [Fact]
    public async Task LeavesOutEqualLines()
    {
        string lines = string.Join('\n', Enumerable.Range(1, 20).Select(i => $"line {i}"));
        using var session = await Open(lines, lines.Replace("line 10\n", "line ten\n"));
        var table = ReportTables.Create(session, showsAll: false);
        Assert.Equal(9, table.Rows.Count);
        Assert.Equal("6 equal lines", Show(table)[0]);
        Assert.Equal("7 equal lines", Show(table)[^1]);
        Assert.True(table.Rows[0].IsWide);
        Assert.False(session.ShowsOnlyDifferences);
        Assert.Equal(20, session.Rows.RowCount);
    }

    [Fact]
    public async Task ShowsWhatDoesNotCount()
    {
        var options = CompareOptions.Default with { Unimportant = new UnimportantText() };
        using var session = await Open("int a; // one\nint b;\nint c;\n", "int a; // two\nint b;\nint d;\n", options);
        var table = ReportTables.Create(session, showsAll: true);
        Assert.All(table.Rows[0].Cells.Where((_, i) => i is 1 or 2 or 4), cell => Assert.Equal(ReportTone.Unimportant, cell.Tone));
        Assert.Equal(ReportTone.Changed, table.Rows[2].Cells[1].Tone);
    }

    [Fact]
    public async Task StaysTheSameWhileTheTextIsEdited()
    {
        using var session = await Open("a\nb", "a\nc");
        var table = ReportTables.Create(session, showsAll: true);
        string[] before = Show(table);
        session.CopyAllHunks(CompareSide.Right);
        Assert.Equal(before, Show(table));
        Assert.Equal(["1|a||1|a", "2|b||2|b"], Show(ReportTables.Create(session, showsAll: true)));
    }

    [Fact]
    public async Task SaysHowManyRowsAreMissing()
    {
        string lines = string.Join('\n', Enumerable.Range(1, Report.MaxRows + 5));
        using var session = await Open(lines, lines);
        var table = ReportTables.Create(session, showsAll: true);
        Assert.Equal(Report.MaxRows + 1, table.Rows.Count);
        Assert.Equal("There are 5 more lines. They are not in this report.", table.Rows[^1].Cells[0].Text);
        Assert.Equal($"{Report.MaxRows}", table.Rows[^2].Cells[0].Text);
    }

    [Fact]
    public void WritesDownTables()
    {
        using var session = TableCompareSession.FromText(
            "Id,Name,Price\n3,Plum,4.00\n1,Apple,2.50\n2,Pear,\n", "Id,Name,Price,Stock\n1,Apple,2.50,1\n2,Pear,3.10,2\n4,\"Fig\nblue\",5.00,3\n");
        var table = ReportTables.Create(session, showsAll: true);
        Assert.Equal(["", "Left", "Right", "Id", "Name", "Price", "Stock (only right)"], table.Columns.Select(column => column.Name));
        Assert.Equal("(empty) → 3.10".Length, table.Columns[5].Length); // So that a change fits in one line.
        string[] rows = Show(table);
        Assert.Contains(rows, row => row.StartsWith("|", StringComparison.Ordinal) && row.Contains("|1|Apple|2.50|"));
        Assert.Contains(rows, row => row.StartsWith("≠|", StringComparison.Ordinal) && row.Contains("|2|Pear|[(empty)] → [3.10]|"));
        Assert.Contains(rows, row => row.StartsWith("−|", StringComparison.Ordinal) && row.Contains("|#|3|Plum|4.00|"));
        Assert.Contains(rows, row => row.StartsWith("+|#|", StringComparison.Ordinal) && row.EndsWith("|4|Fig↵blue|5.00|3", StringComparison.Ordinal));
        Assert.Equal(3, Show(ReportTables.Create(session, showsAll: false)).Count(row => !row.StartsWith('|')));
    }

    [Fact]
    public async Task WritesDownBytes()
    {
        byte[] left = [.. Enumerable.Range(0x40, 64).Select(i => (byte)i)], right = [.. left];
        (right[20], right[21], right[62]) = (0, 0xFF, 1);
        using var session = await BinaryCompareSession.OpenAsync(Write("a.bin", left), Write("b.bin", [.. right, 1, 2]));
        string[] rows = Show(ReportTables.Create(session, showsAll: true));
        Assert.Equal("0000|40 41 42 43 44 45 46 47 48 49 4A 4B 4C 4D 4E 4F|@ABCDEFGHIJKLMNO||0000|40 41 42 43 44 45 46 47 48 49 4A 4B 4C 4D 4E 4F|@ABCDEFGHIJKLMNO", rows[0]);
        Assert.Equal("0010|50 51 52 53 [54 55] 56 57 58 59 5A 5B 5C 5D 5E 5F|PQRS[TU]VWXYZ[\\]^_|≠|0010|50 51 52 53 [00 FF] 56 57 58 59 5A 5B 5C 5D 5E 5F|PQRS[··]VWXYZ[\\]^_", rows[1]);
        Assert.Equal("#|#|#|+|0040|[01 02]|[··]", rows[^1]);
    }

    [Fact]
    public async Task WritesDownFolders()
    {
        using var folders = new TestFolders();
        folders.WriteBoth("a/same.txt", "1");
        folders.Write(CompareSide.Left, "b/deep/changed.txt", "1", minutes: 5);
        folders.Write(CompareSide.Right, "b/deep/changed.txt", "22");
        folders.Write(CompareSide.Left, "only left.txt", "1");
        folders.Write(CompareSide.Right, "Only right/x.txt", new string('x', 2000));
        var session = await folders.Open();

        var sort = new FolderSort(FolderColumn.Name, CompareSide.Left, false);
        var table = ReportTables.Create(session, ItemFilter.All, sort);
        string date = TestFolders.Noon.ToLocalTime().ToString("g"), later = TestFolders.Noon.AddMinutes(5).ToLocalTime().ToString("g");
        Assert.Equal(
            [
                "a\\|1 byte||=|a\\|1 byte|",
                $"same.txt|1 byte|{date}|=|same.txt|1 byte|{date}",
                "b\\|1 byte||≠|b\\|2 bytes|",
                "deep\\|1 byte||≠|deep\\|2 bytes|",
                $"changed.txt|1 byte|{later}|≠|changed.txt|2 bytes|{date}",
                $"#|#|#|+|Only right\\|{SizeText.Format(2000)}|",
                $"#|#|#|+|x.txt|{SizeText.Format(2000)}|{date}",
                $"only left.txt|1 byte|{date}|−|#|#|#",
            ],
            Show(table));
        Assert.Equal([0, 1, 0, 1, 2], table.Rows.Take(5).Select(row => row.Cells[0].Depth));
        Assert.True(table.Rows[4].Cells[2].IsBold);
        Assert.False(table.Rows[4].Cells[6].IsBold);
        Assert.Equal(6, ReportTables.Create(session, ItemFilter.Differences, sort).Rows.Count);
    }

    [Fact]
    public async Task DescribesTheFiles()
    {
        using var session = await Open("a\n", "b\n");
        var source = ReportSources.Create(session.GetPath(CompareSide.Left), session.GetStamp(CompareSide.Left), "UTF-8", ["A note"]);
        Assert.Equal(session.GetPath(CompareSide.Left), source.Path);
        Assert.StartsWith("2 bytes, changed on ", source.Details[0]);
        Assert.Equal(["UTF-8", "A note", "SHA-256 87428fc522803d31065e7bce3cf03fe475096631e5e07bbd7a0fde60c4cf25c7"], source.Details.Skip(1));

        // The fingerprint has to be the one of the version that was compared.
        File.WriteAllText(session.GetPath(CompareSide.Left), "something else\n");
        source = ReportSources.Create(session.GetPath(CompareSide.Left), session.GetStamp(CompareSide.Left), "UTF-8", []);
        Assert.Equal("UTF-8", source.Details[^1]);
        Assert.Equal("There is no file on this side", ReportSources.Create("nul", null, "", []).Path);
    }
}
