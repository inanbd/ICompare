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
        browser.ShowsOnlyDifferences = true;
        Assert.Equal("*b .deep ..z.txt .only.txt c .x.txt .y.txt e.txt", Show(browser));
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
        browser.ShowsOnlyDifferences = true;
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
}
