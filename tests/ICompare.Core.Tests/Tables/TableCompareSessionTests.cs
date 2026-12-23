using ICompare.Core.Editing;
using ICompare.Core.Tables;

namespace ICompare.Core.Tests.Tables;

public class TableCompareSessionTests
{
    private const string Prices = "Id,Name,Price\n1,Apple,2.50\n2,Pear,3.10\n3,Plum,4.00\n4,Fig,6.20\n";

    /// <summary>Shows pairs like "1=1 2!2(Price) 3- +4": equal, changed, only on the left and only on the right.</summary>
    private static string Show(TableCompareSession session) => string.Join(' ', Enumerable.Range(0, session.Diff.PairCount).Select(pair =>
    {
        var row = session.GetPair(pair);
        if (row.LeftRow < 0) return $"+{row.RightRow}";
        if (row.RightRow < 0) return $"{row.LeftRow}-";
        var changed = session.Diff.Columns.Where((_, i) => row.IsDifferent[i]).Select(column => column.Name).ToList();
        return changed.Count == 0 ? $"{row.LeftRow}={row.RightRow}" : $"{row.LeftRow}!{row.RightRow}({string.Join(',', changed)})";
    }));

    private static string Compare(string left, string right, TableOptions? options = null)
    {
        using var session = TableCompareSession.FromText(left, right, options);
        return Show(session);
    }

    [Fact]
    public void EqualTables() => Assert.Equal("1=1 2=2 3=3 4=4", Compare(Prices, Prices));

    [Fact]
    public void FindsChangedCells()
    {
        string right = "Id,Name,Price\n1,Apple,2.50\n2,Pear,3.20\n3,Prune,4.00\n4,Fig,6.20\n";
        using var session = TableCompareSession.FromText(Prices, right);
        Assert.Equal("1=1 2!2(Price) 3!3(Name) 4=4", Show(session));
        Assert.Equal((2, 0, 0, 1), (session.Diff.ChangedCount, session.Diff.LeftOnlyCount, session.Diff.RightOnlyCount, session.Diff.HunkKinds.Length));
    }

    [Fact]
    public void MatchesRowsWithMostInCommon()
    {
        // The new row and the changed one next to it must not be mixed up.
        string right = "Id,Name,Price\n1,Apple,2.50\n9,Kiwi,1.00\n2,Pear,3.20\n3,Plum,4.00\n4,Fig,6.20\n";
        Assert.Equal("1=1 +2 2!3(Price) 3=4 4=5", Compare(Prices, right));
        Assert.Equal("1=1 2- 3!2(Price) 4=3 5=4", Compare(right.Replace("9,Kiwi", "7,Lime"), "Id,Name,Price\n1,Apple,2.50\n2,Pear,3.30\n3,Plum,4.00\n4,Fig,6.20\n"));
    }

    [Fact]
    public void MatchesColumnsByName()
    {
        string right = "Price,Id,Color,name\n2.50,1,red,Apple\n3.20,2,green,Pear\n";
        using var session = TableCompareSession.FromText("Id,Name,Price,Old\n1,Apple,2.50,x\n2,Pear,3.10,y\n", right);
        Assert.Equal(["Color -1 2", "Id 0 1", "Name 1 3", "Old 3 -1", "Price 2 0"],
            session.Diff.Columns.Select(column => $"{column.Name} {column.Left} {column.Right}").Order(StringComparer.Ordinal));
        Assert.Equal("1=1 2!2(Price)", Show(session));
        Assert.Equal(["Id", "Color"], session.Diff.Columns.Select(column => column.Name).Take(2));
        Assert.Null(session.GetPair(0).Left[1]);
        Assert.Equal("red", session.GetPair(0).Right[1]);
    }

    [Fact]
    public void ComparesByPlaceWithoutNames()
    {
        using var session = TableCompareSession.FromText("1,2\n3,4\n", "1,2\n3,5\n");
        Assert.False(session.Diff.HasNames);
        Assert.Equal(["A", "B"], session.Diff.Columns.Select(column => column.Name));
        Assert.Equal("0=0 1!1(B)", Show(session));
        Assert.Equal("1!1(1)", Compare("0,1\n3,4\n", "0,1\n3,5\n", new TableOptions { HasNames = true }));
    }

    [Fact]
    public void MatchesByKeyInAnyOrder()
    {
        string right = "Id,Name,Price\n4,Fig,6.20\n8,Lime,1.10\n2,Pear,3.10\n1,Apple,2.60\n9,Kiwi,1.00\n";
        var options = new TableOptions { Keys = ["id"] };
        Assert.Equal("1!4(Price) +5 2=3 3- 4=1 +2", Compare(Prices, right, options));

        // The same key several times: the first ones belong together, and so on.
        Assert.Equal("1=2 2!3(B) 3-", Compare("Id,B\n1,a\n1,b\n1,c\n", "Id,B\n0,z\n1,a\n1,x\n", options).Replace("+1 ", ""));
        Assert.Equal("+1 1=2", Compare("Id,B\n1,a\n", "Id,B\n0,z\n1,a\n", options));
    }

    [Fact]
    public void Options()
    {
        const string left = "Id,Name,Price\n1,apple,2.50\n2,x,1e3\n3,x,-0.10\n", right = "Id,Name,Price\n1,APPLE,2.5\n2,x,1000.0\n3,x,-.1\n";
        Assert.Equal("1!1(Name,Price) 2!2(Price) 3!3(Price)", Compare(left, right));
        Assert.Equal("1!1(Name) 2=2 3=3", Compare(left, right, new TableOptions { ComparesNumbersByValue = true }));
        Assert.Equal("1=1 2=2 3=3", Compare(left, right, new TableOptions { ComparesNumbersByValue = true, IgnoreCase = true }));
        Assert.Equal("1=1 2=2 3=3", Compare(left, right, new TableOptions { Ignored = ["Name", "PRICE"] }));

        // Zeros at the start are not lost by accident, and commas can be decimal points.
        Assert.Equal("1!1(B)", Compare("A,B\n1,007\n", "A,B\n1,7\n"));
        Assert.Equal("1=1", Compare("A;B\nx;1,50\n", "A;B\nx;1,5\n", new TableOptions { ComparesNumbersByValue = true }));
        Assert.Equal("1=1", Compare("A;B\nx;1,50\n", "A,B\nx,1.5\n", new TableOptions { ComparesNumbersByValue = true }));
    }

    [Fact]
    public void MatchesManyRowsByTheBestColumn()
    {
        // Every row differs, and some are missing.
        string Create(string time, Func<int, bool> filter) =>
            "Time,Id,Kind\n" + string.Concat(Enumerable.Range(1, 5000).Where(filter).Select(i => $"{time},{i},{i % 3}\n"));
        using var session = TableCompareSession.FromText(Create("10:00", _ => true), Create("11:00", i => i % 1000 != 0));
        Assert.Equal((4995, 5, 0), (session.Diff.ChangedCount, session.Diff.LeftOnlyCount, session.Diff.RightOnlyCount));
        Assert.All(Enumerable.Range(0, 5000).Select(session.GetPair).Where(row => row.RightRow >= 0), row => Assert.Equal(row.Left[1], row.Right[1]));
    }

    [Fact]
    public void LateRowsCanHaveMoreCells()
    {
        string rows = string.Concat(Enumerable.Range(0, 3000).Select(i => $"{i},x\n"));
        using var session = TableCompareSession.FromText(rows + "1,2,3\n", rows + "1,2,4\n");
        Assert.Equal(3, session.Diff.Columns.Length);
        Assert.Equal(1, session.Diff.ChangedCount);
    }

    [Fact]
    public void MovesAndHidesEqualRows()
    {
        string Create(int changed) => "Id,V\n" + string.Concat(Enumerable.Range(1, 100).Select(i => $"{i},{(i == changed ? "new" : "old")}\n"));
        using var session = TableCompareSession.FromText(Create(0), Create(50));
        session.MoveTo(CompareSide.Right, 49, 1);
        session.SetShowsOnlyDifferences(true);
        Assert.Equal(3, session.Rows.RowCount);
        Assert.Equal((49, 0), (session.GetRow(0).HiddenRows, session.GetRow(0).Pair));
        Assert.Equal((50, 50), (session.GetRow(2).HiddenRows, session.GetRow(2).Pair));
        session.MoveRows(1);
        Assert.Equal(49, session.Pair);

        // A row that is hidden becomes visible when the cursor goes there.
        session.MoveTo(CompareSide.Left, 80, 5);
        Assert.Equal((80, 1), (session.Pair, session.Column));
        Assert.Equal(5, session.Rows.RowCount);
        session.SetShowsOnlyDifferences(false);
        Assert.Equal((100, 80), (session.Rows.RowCount, session.CurrentRow));
        session.MoveRows(1000);
        Assert.Equal(99, session.Pair);
    }

    [Fact]
    public async Task KeepsTheRowWhenComparedInAnotherWay()
    {
        using var session = TableCompareSession.FromText(Prices, "Id,Name,Price\n4,Fig,6.20\n1,Apple,2.60\n");
        session.MoveTo(CompareSide.Right, session.GetPair(CompareSide.Right, 2), 2);
        await session.CompareAsync(new TableOptions { Keys = ["Id"] });
        Assert.Equal((0, 2), (session.Pair, session.Column));
        Assert.Equal("1!2(Price) 2- 3- 4=1", Show(session));
        Assert.Equal(["1", "Apple", "2.50"], session.GetLongestCells());
    }

    [Fact]
    public async Task FindsCells()
    {
        using var session = TableCompareSession.FromText(Prices, "Id,Name,Price\n4,Fig,6.20\n1,Apple,2.60\n", new TableOptions { Keys = ["Id"] });
        var found = await session.FindAllAsync(new SearchQuery("2"));
        Assert.Equal(["0 Left 2", "0 Right 2", "1 Left 0", "3 Left 2", "3 Right 2"], Enumerable.Range(0, found.Count).Select(i => $"{found[i].Pair} {found[i].Side} {found[i].Column}"));
        Assert.Equal(2, found.IndexOf(new TableMatch(1, CompareSide.Left, 0)));
        Assert.Equal(~1, found.IndexOf(new TableMatch(0, CompareSide.Right, 0)));
        Assert.Equal(1, (await session.FindAllAsync(new SearchQuery("^p", IsRegex: true))).Count - 1);
        await Assert.ThrowsAnyAsync<ArgumentException>(() => session.FindAllAsync(new SearchQuery("(", IsRegex: true)));
    }

    [Fact]
    public async Task OpensTheSheetWithTheSameName()
    {
        string folder = Directory.CreateTempSubdirectory("icompare-tests").FullName;
        try
        {
            string left = Path.Combine(folder, "a.xlsx"), right = Path.Combine(folder, "b.xlsx"), text = Path.Combine(folder, "c.csv");
            WorkbookWriter.Write(left, ("Two", "<row r=\"1\"><c r=\"A1\"><v>2</v></c></row>"), ("Three", ""));
            WorkbookWriter.Write(right, ("One", ""), ("two", "<row r=\"1\"><c r=\"A1\"><v>2</v></c></row>"));
            File.WriteAllText(text, "2\n");
            using var session = await TableCompareSession.OpenAsync(left, right);
            Assert.Equal(("Two", "two", false), (session.Left.Sheet, session.Right.Sheet, session.Diff.HasDifferences));
            using var other = await TableCompareSession.OpenAsync(left, right, leftSheet: "Two", rightSheet: "One");
            Assert.Equal((1, 0), (other.Left.RowCount, other.Right.RowCount));
            using var mixed = await TableCompareSession.OpenAsync(text, right, rightSheet: "two");
            Assert.False(mixed.Diff.HasDifferences);

            File.WriteAllBytes(text, [0, 0, 0, 1]);
            await Assert.ThrowsAsync<NotSupportedException>(() => TableCompareSession.OpenAsync(text, right));
            await Assert.ThrowsAsync<NotSupportedException>(() => TableCompareSession.OpenAsync(right, text));
            await Assert.ThrowsAsync<FileNotFoundException>(() => TableCompareSession.OpenAsync(right, left + "x"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void OneSideCanBeMissing()
    {
        using var session = TableCompareSession.FromText(Prices, "");
        Assert.Equal((4, true), (session.Diff.LeftOnlyCount, session.Diff.HasNames));
        Assert.Equal("", Compare("", ""));
    }
}
