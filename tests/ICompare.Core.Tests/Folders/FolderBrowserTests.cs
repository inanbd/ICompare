using ICompare.Core.Folders;

namespace ICompare.Core.Tests.Folders;

public sealed class FolderBrowserTests : IDisposable
{
    private readonly TestFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private async Task<FolderBrowser> Open()
    {
        _folders.WriteBoth("a/same.txt", "1");
        _folders.WriteBoth("b/deep/same.txt", "1");
        _folders.Write(CompareSide.Left, "b/deep/z.txt", "1");
        _folders.Write(CompareSide.Right, "b/only.txt", "1");
        _folders.Write(CompareSide.Left, "c/x.txt", "1");
        _folders.Write(CompareSide.Left, "c/y.txt", "1");
        _folders.WriteBoth("d.txt", "1");
        _folders.Write(CompareSide.Right, "e.txt", "1");
        return new FolderBrowser(await _folders.Open());
    }

    private static string Show(FolderBrowser browser) =>
        string.Join(' ', browser.Rows.Select((row, i) => new string('.', row.Depth) + (i == browser.CurrentRow ? "*" : "") + row.Item.Name));

    [Fact]
    public async Task OpensAndClosesFolders()
    {
        var browser = await Open();
        Assert.Equal("*a b c d.txt e.txt", Show(browser));
        browser.Select(1);
        browser.MoveIn();
        Assert.Equal("a *b .deep .only.txt c d.txt e.txt", Show(browser));
        browser.MoveIn();
        browser.MoveIn();
        browser.MoveIn();
        Assert.Equal("a b .deep ..*same.txt ..z.txt .only.txt c d.txt e.txt", Show(browser));
        browser.MoveOut();
        Assert.Equal("deep", browser.Current!.Name);
        browser.MoveOut();
        browser.MoveOut();
        browser.MoveOut();
        Assert.Equal("a *b c d.txt e.txt", Show(browser));

        browser.ExpandAll();
        Assert.Equal("a .same.txt *b .deep ..same.txt ..z.txt .only.txt c .x.txt .y.txt d.txt e.txt", Show(browser));
        browser.Select(5);
        browser.CollapseAll();
        Assert.Equal("a *b c d.txt e.txt", Show(browser));
    }

    [Fact]
    public async Task OpensFoldersWithDifferences()
    {
        var browser = await Open();
        browser.ExpandDifferences(100);
        Assert.Equal("*a b .deep ..same.txt ..z.txt .only.txt c d.txt e.txt", Show(browser));
        browser.CollapseAll();
        browser.ExpandDifferences(8);
        Assert.Equal("*a b .deep .only.txt c d.txt e.txt", Show(browser));
    }

    [Fact]
    public async Task ShowsOnlyDifferences()
    {
        var browser = await Open();
        browser.ExpandAll();
        browser.Filter = ItemFilter.Differences;
        Assert.Equal("*b .deep ..z.txt .only.txt c .x.txt .y.txt e.txt", Show(browser));
    }

    [Theory]
    [InlineData(ItemFilter.All, "both changed.txt gone.txt left newer.txt right newer.txt same.txt empty new new.txt same same.txt old.txt right.txt same.txt")]
    [InlineData(ItemFilter.Differences, "both changed.txt gone.txt left newer.txt right newer.txt new new.txt old.txt right.txt")]
    [InlineData(ItemFilter.Changed, "both changed.txt left newer.txt right newer.txt old.txt")]
    [InlineData(ItemFilter.OneSided, "both gone.txt new new.txt right.txt")]
    [InlineData(ItemFilter.LeftNewer, "both left newer.txt old.txt")]
    [InlineData(ItemFilter.LeftOnly, "both gone.txt new new.txt")]
    [InlineData(ItemFilter.LeftNewerOrOnly, "both gone.txt left newer.txt new new.txt old.txt")]
    [InlineData(ItemFilter.RightNewer, "both right newer.txt")]
    [InlineData(ItemFilter.RightOnly, "right.txt")]
    [InlineData(ItemFilter.RightNewerOrOnly, "both right newer.txt right.txt")]
    [InlineData(ItemFilter.Same, "both same.txt empty same same.txt same.txt")]
    public async Task ShowsOnlySomeItems(ItemFilter filter, string expected)
    {
        _folders.WriteBoth("both/same.txt", "1");
        _folders.Write(CompareSide.Left, "both/changed.txt", "1");
        _folders.Write(CompareSide.Right, "both/changed.txt", "22");
        _folders.Write(CompareSide.Left, "both/left newer.txt", "1", 60);
        _folders.Write(CompareSide.Right, "both/left newer.txt", "22");
        _folders.Write(CompareSide.Left, "both/right newer.txt", "1");
        _folders.Write(CompareSide.Right, "both/right newer.txt", "22", 60);
        _folders.Write(CompareSide.Left, "both/gone.txt", "1");
        _folders.Write(CompareSide.Left, "new/new.txt", "1");
        foreach (var side in new[] { CompareSide.Left, CompareSide.Right }) Directory.CreateDirectory(Path.Combine(_folders.GetRoot(side), "empty"));
        _folders.WriteBoth("same/same.txt", "1");
        _folders.Write(CompareSide.Left, "old.txt", "1", 60);
        _folders.Write(CompareSide.Right, "old.txt", "22");
        _folders.Write(CompareSide.Right, "right.txt", "1");
        _folders.WriteBoth("same.txt", "1");

        var browser = new FolderBrowser(await _folders.Open());
        browser.ExpandAll();
        browser.Filter = filter;
        Assert.Equal(expected, string.Join(' ', browser.Rows.Select(row => row.Item.Name)));

        // The next difference is always one that has a row.
        browser.CollapseAll();
        while (browser.FindDifference(1) is { } next)
        {
            Assert.True(browser.IsShown(next));
            browser.GoTo(next);
            Assert.Same(next, browser.Current);
        }

        // Copying a folder leaves out what the filter hides.
        browser.ExpandAll();
        browser.Select(0, CompareSide.Left);
        browser.SelectAll();
        var plan = FolderPlan.Copy(browser.GetSelectedItems(), CompareSide.Right, browser.IsShown);
        Assert.All(plan.Actions, action => Assert.True(browser.IsShown(action.Item)));
        Assert.Equal(browser.Rows.Count(row => row.Item is not FolderNode && row.Item is { LeftName: not null, Status: not ItemStatus.Same }), plan.CopyCount);
    }

    [Fact]
    public async Task SelectsRanges()
    {
        var browser = await Open();
        browser.ExpandAll();
        browser.Select(2);
        browser.Select(6, SelectionMode.Extend);
        Assert.Equal(4, browser.SelectedCount);
        Assert.Equal(["b"], browser.GetSelectedItems().Select(item => item.Name));
        browser.Select(3, SelectionMode.Extend);
        Assert.Equal(2, browser.SelectedCount);
        browser.Select(2, SelectionMode.Toggle);
        browser.Select(10, SelectionMode.Toggle);
        Assert.Equal(["deep", "d.txt"], browser.GetSelectedItems().Select(item => item.Name));

        // What is hidden is not selected any more.
        browser.SetExpanded((FolderNode)browser.Rows[2].Item, false);
        Assert.Equal(["d.txt"], browser.GetSelectedItems().Select(item => item.Name));
        browser.SelectAll();
        Assert.Equal(browser.Rows.Count(row => row.Item.Exists(CompareSide.Left)), browser.SelectedCount);
    }

    [Fact]
    public async Task SelectsOnOneSideAtATime()
    {
        var browser = await Open();
        var (b, d, e) = (browser.Rows[1].Item, browser.Rows[3].Item, browser.Rows[4].Item);
        browser.Select(1, CompareSide.Left);
        browser.Select(3, CompareSide.Left, SelectionMode.Toggle);
        Assert.Equal([b, d], browser.GetSelectedItems());
        Assert.True(browser.IsSelected(b, CompareSide.Left) && !browser.IsSelected(b, CompareSide.Right));

        // On the other side, every way to click begins a new selection.
        browser.Select(4, CompareSide.Right, SelectionMode.Extend);
        Assert.Equal((CompareSide.Right, 1), (browser.Side, browser.SelectedCount));
        Assert.Equal([e], browser.GetSelectedItems());
        browser.Select(3, SelectionMode.Extend);
        Assert.Equal([d, e], browser.GetSelectedItems());

        // Where there is no item, there is nothing to select, but the arrow keys can go on from there.
        browser.Select(4, CompareSide.Left);
        Assert.Equal((0, e, false), (browser.SelectedCount, browser.Current, browser.IsSelected(e, CompareSide.Left)));
        Assert.Empty(browser.GetSelectedItems());
        Assert.False(browser.GoToName("e", skipCurrent: false));
        browser.SelectSide(CompareSide.Right);
        Assert.Equal([e], browser.GetSelectedItems());
    }

    [Fact]
    public async Task GoesThroughDifferencesInClosedFolders()
    {
        var browser = await Open();
        var visited = new List<string>();
        while (browser.FindDifference(1) is { } next)
        {
            browser.GoTo(next);
            Assert.Same(next, browser.Current);
            Assert.Equal([next], browser.GetSelectedItems());
            visited.Add(next.Name);
        }

        Assert.Equal(["z.txt", "only.txt", "c", "e.txt"], visited);
        visited.Clear();
        browser.CollapseAll();
        while (browser.FindDifference(-1) is { } previous)
        {
            browser.GoTo(previous);
            visited.Add(previous.Name);
        }

        Assert.Equal(["c", "only.txt", "z.txt"], visited);

        // From inside a folder that exists on one side, go on after that folder.
        browser.GoTo(TestFolders.Find(browser.Session, "c/x.txt"));
        Assert.Equal("e.txt", browser.FindDifference(1)!.Name);
        Assert.Equal("only.txt", browser.FindDifference(-1)!.Name);
    }

    [Fact]
    public async Task GoesOnWithTheNextItemWhenTheSelectedOneIsDone()
    {
        var browser = await Open();
        browser.ExpandDifferences(100);
        browser.Filter = ItemFilter.Differences;
        browser.GoTo(TestFolders.Find(browser.Session, "b/deep/z.txt"));
        await browser.Session.RunAsync(FolderPlan.Copy(browser.GetSelectedItems(), CompareSide.Right), _folders);
        Assert.Equal("b .*only.txt c e.txt", Show(browser));

        // It exists only on the right. The side stays, so that nothing is changed there by mistake.
        Assert.Equal((CompareSide.Left, 0), (browser.Side, browser.SelectedCount));
        browser.Select(2);
        await browser.Session.RunAsync(FolderPlan.Copy(browser.GetSelectedItems(), CompareSide.Right), _folders);
        Assert.Equal("b .only.txt *e.txt", Show(browser));
    }

    [Fact]
    public async Task KeepsItsPlaceWhenFoldersAreComparedAgain()
    {
        var browser = await Open();
        browser.ExpandDifferences(100);
        browser.GoTo(TestFolders.Find(browser.Session, "b/only.txt"));
        File.Delete(Path.Combine(_folders.Left, "b", "deep", "z.txt"));
        var next = new FolderBrowser(await _folders.Open());
        next.Restore(browser);
        Assert.Equal("a b .deep ..same.txt .*only.txt c d.txt e.txt", Show(next));
    }

    [Fact]
    public async Task FindsNamesByTheirBeginning()
    {
        var browser = await Open();
        browser.ExpandAll();
        Assert.True(browser.GoToName("S", skipCurrent: false));
        Assert.Equal(1, browser.CurrentRow);
        Assert.True(browser.GoToName("sa", skipCurrent: false));
        Assert.Equal(1, browser.CurrentRow);
        Assert.True(browser.GoToName("s", skipCurrent: true));
        Assert.Equal(4, browser.CurrentRow);
        Assert.True(browser.GoToName("s", skipCurrent: true));
        Assert.Equal(1, browser.CurrentRow);
        Assert.False(browser.GoToName("nothing", skipCurrent: false));
    }

    private async Task<FolderBrowser> OpenForSorting()
    {
        _folders.WriteBoth("a/1.txt", "1");
        _folders.WriteBoth("b/2.txt", "1");
        foreach (string folder in new[] { "a", "b" })
        {
            Directory.SetLastWriteTimeUtc(Path.Combine(_folders.Left, folder), TestFolders.Noon);
            Directory.SetLastWriteTimeUtc(Path.Combine(_folders.Right, folder), TestFolders.Noon);
        }

        _folders.Write(CompareSide.Left, "c.txt", "333", 1);
        _folders.Write(CompareSide.Right, "c.txt", "1", 9);
        _folders.Write(CompareSide.Left, "d.txt", "1", 5);
        _folders.Write(CompareSide.Right, "d.txt", "55555", 2);
        _folders.Write(CompareSide.Right, "e.txt", "22", 4);
        _folders.WriteBoth("f.txt", "333", 3);
        return new FolderBrowser(await _folders.Open());
    }

    [Fact]
    public async Task SortsByAnyColumn()
    {
        var browser = await OpenForSorting();
        browser.Select(3);
        Assert.Equal("a b c.txt *d.txt e.txt f.txt", Show(browser));

        // Names are the same on both sides, and folders stay on top.
        browser.SortBy(FolderColumn.Name, CompareSide.Right);
        Assert.Equal("b a f.txt e.txt *d.txt c.txt", Show(browser));
        browser.SortBy(FolderColumn.Name, CompareSide.Left);
        Assert.Equal("a b c.txt *d.txt e.txt f.txt", Show(browser));

        // The largest file comes first. Equal ones are sorted by name, and one that is missing on this side has its size on the other side.
        browser.SortBy(FolderColumn.Size, CompareSide.Left);
        Assert.Equal("a b c.txt f.txt e.txt *d.txt", Show(browser));
        browser.SortBy(FolderColumn.Size, CompareSide.Left);
        Assert.Equal("a b *d.txt e.txt c.txt f.txt", Show(browser));
        browser.SortBy(FolderColumn.Size, CompareSide.Right);
        Assert.Equal("a b *d.txt f.txt e.txt c.txt", Show(browser));

        browser.SortBy(FolderColumn.Modified, CompareSide.Right);
        Assert.Equal("a b c.txt e.txt f.txt *d.txt", Show(browser));
        browser.SortBy(FolderColumn.Modified, CompareSide.Left);
        Assert.Equal("a b *d.txt e.txt f.txt c.txt", Show(browser));
        Assert.Equal(new FolderSort(FolderColumn.Modified, CompareSide.Left, IsDescending: true), browser.Sort);
        Assert.Equal("d.txt", Assert.Single(browser.GetSelectedItems()).Name);
    }

    [Fact]
    public async Task SortsFoldersByWhatTheyContain()
    {
        _folders.Write(CompareSide.Left, "small/deep/1.txt", "1");
        _folders.Write(CompareSide.Right, "small/deep/1.txt", "666666");
        _folders.WriteBoth("large/1.txt", "22");
        _folders.WriteBoth("large/2.txt", "333");
        _folders.Write(CompareSide.Right, "middle/1.txt", "4444");
        Directory.SetLastWriteTimeUtc(Path.Combine(_folders.Left, "small"), TestFolders.Noon.AddHours(1));
        Directory.SetLastWriteTimeUtc(Path.Combine(_folders.Left, "large"), TestFolders.Noon);
        Directory.SetLastWriteTimeUtc(Path.Combine(_folders.Right, "middle"), TestFolders.Noon.AddHours(2));
        var browser = new FolderBrowser(await _folders.Open());
        browser.SortBy(FolderColumn.Size, CompareSide.Left);
        Assert.Equal("*large middle small", Show(browser));
        browser.SortBy(FolderColumn.Size, CompareSide.Right);
        Assert.Equal("small *large middle", Show(browser));
        browser.SortBy(FolderColumn.Modified, CompareSide.Left);
        Assert.Equal("middle small *large", Show(browser));
    }

    [Fact]
    public async Task FollowsTheOrderOfTheRows()
    {
        var browser = await OpenForSorting();
        browser.SortBy(FolderColumn.Modified, CompareSide.Left);
        var found = new List<string>();
        while (browser.FindDifference(1) is { } next)
        {
            found.Add(next.Name);
            browser.GoTo(next);
        }

        Assert.Equal(["d.txt", "e.txt", "c.txt"], found);
        Assert.Equal("e.txt", browser.FindDifference(-1)!.Name);

        // A range is what the user sees between two rows.
        browser.Select(2, CompareSide.Right);
        browser.Select(4, CompareSide.Right, SelectionMode.Extend);
        Assert.Equal(["d.txt", "e.txt", "f.txt"], browser.GetSelectedItems().Select(item => item.Name));

        // Another date, and the file has another place.
        await browser.Session.SetDatesAsync([browser.Rows[4].Item], CompareSide.Left, TestFolders.Noon.AddHours(1));
        Assert.Equal("a b *f.txt d.txt e.txt c.txt", Show(browser));
    }
}
