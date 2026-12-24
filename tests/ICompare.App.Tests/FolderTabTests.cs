using System.IO;
using System.Security.Principal;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ICompare.App.Controls;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core;
using ICompare.Core.Folders;

namespace ICompare.App.Tests;

[Collection(nameof(WpfFixture))]
public sealed class FolderTabTests(WpfFixture wpf) : WindowTests(wpf)
{
    private static readonly DateTime Noon = new(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);

    private string LeftRoot => Path.Combine(Folder, "Shop 1.0");
    private string RightRoot => Path.Combine(Folder, "Shop 2.0");

    /// <param name="hours">Modification time, relative to noon.</param>
    private void WriteSide(CompareSide side, string path, string text, double hours = 0) =>
        File.SetLastWriteTimeUtc(Write(Path.Combine(side == CompareSide.Left ? LeftRoot : RightRoot, path), text), Noon.AddHours(hours));

    private void WriteBoth(string path, string text)
    {
        WriteSide(CompareSide.Left, path, text);
        WriteSide(CompareSide.Right, path, text);
    }

    private void WriteProject()
    {
        WriteBoth("docs/manual.md", "# Manual");
        WriteBoth("docs/images/logo.svg", "<svg/>");
        WriteBoth("src/Orders/Order.cs", "class Order;");
        WriteSide(CompareSide.Left, "src/Orders/PriceCalculator.cs", "decimal taxRate = 0.19m;");
        WriteSide(CompareSide.Right, "src/Orders/PriceCalculator.cs", "decimal taxRate = 0.21m;\r\n// Discounts", 30);
        WriteSide(CompareSide.Right, "src/Orders/Discount.cs", "class Discount;", 30);
        WriteSide(CompareSide.Left, "src/Legacy/OldOrder.cs", "class OldOrder;");
        WriteSide(CompareSide.Left, "src/Legacy/OldTotals.cs", "class OldTotals;");
        WriteSide(CompareSide.Left, "src/Program.cs", "Console.WriteLine(1);", 5);
        WriteSide(CompareSide.Right, "src/Program.cs", "Console.WriteLine(22);");
        WriteBoth("LICENSE", "MIT");
        WriteSide(CompareSide.Left, "README.md", "Version 1.0");
        WriteSide(CompareSide.Right, "README.md", "Version 2.0 with discounts");
    }

    private Task WithProject(Func<MainWindow, MainViewModel, FolderCompareViewModel, Task> test) => ShowAsync(async (window, viewModel) =>
    {
        WriteProject();
        await test(window, viewModel, await OpenAsync(viewModel));
    });

    private async Task<FolderCompareViewModel> OpenAsync(MainViewModel viewModel)
    {
        viewModel.Open(LeftRoot, RightRoot);
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is FolderCompareViewModel { HasSession: true, IsBusy: false, IsComparing: false });
        return (FolderCompareViewModel)viewModel.SelectedTab!;
    }

    private static FolderItem Find(FolderCompareViewModel tab, string name) =>
        FolderCompareSession.EnumerateItems(tab.Browser!.Session.Root).Single(item => item.Name == name);

    private static string ShowRows(FolderCompareViewModel tab) => string.Join(' ', tab.Browser!.Rows.Select(row => row.Item.Name));

    private static void DoubleClick(FolderSurface surface, FolderItem item)
    {
        surface.Press(surface.GetNamePosition(item, CompareSide.Left), 1, ModifierKeys.None);
        surface.Press(surface.GetNamePosition(item, CompareSide.Left), 2, ModifierKeys.None);
    }

    private void AssertNoErrors() => Assert.True(Dialogs.Errors.Count == 0, string.Join('\n', Dialogs.Errors));

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task ShowsFolders(string theme) => WithProject(async (window, _, tab) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        tab.Browser!.Select(tab.Browser.FindRow(Find(tab, "PriceCalculator.cs")));
        await WpfFixture.SettleAsync();
        var surface = Find<FolderSurface>(window);
        surface.InvalidateVisual();
        await WpfFixture.SettleAsync();

        Assert.True(CountColors(WpfFixture.Capture(window, "folders-" + theme)) > 20, "The window looks empty.");
        Assert.Equal("Shop 1.0 ↔ Shop 2.0", tab.Title);
        Assert.Equal("3 different, 3 only on the left, 1 only on the right, 4 the same", tab.SummaryText);
        Assert.Equal("Different, the right file is newer", tab.SelectionText);
        Assert.Equal("docs src Legacy Orders Discount.cs Order.cs PriceCalculator.cs Program.cs LICENSE README.md", ShowRows(tab));
        AssertNoErrors();
    });

    [Fact]
    public Task CopiesTheSelectionAfterAPreview() => WithProject(async (window, _, tab) =>
    {
        var surface = Find<FolderSurface>(window);
        surface.Press(surface.GetNamePosition(Find(tab, "Legacy"), CompareSide.Left), 1, ModifierKeys.None);
        surface.Press(surface.GetNamePosition(Find(tab, "PriceCalculator.cs"), CompareSide.Left), 1, ModifierKeys.Control);
        surface.Press(surface.GetNamePosition(Find(tab, "Order.cs"), CompareSide.Left), 1, ModifierKeys.Control);
        Assert.Equal("3 selected on the left", tab.SelectionText);
        Assert.Equal((true, false), (tab.CopyToRightCommand.CanExecute(null), tab.CopyToLeftCommand.CanExecute(null)));

        Dialogs.Confirms = false;
        await tab.CopyToRightCommand.ExecuteAsync(null);
        Assert.False(Directory.Exists(Path.Combine(RightRoot, "src", "Legacy")));

        Dialogs.Confirms = true;
        await tab.CopyToRightCommand.ExecuteAsync(null);
        var preview = Dialogs.Plans[1];
        Assert.Equal(["Copy 3 files (55 bytes) to the right."], preview.Facts);
        Assert.Contains("1 existing file will be replaced, 1 of them newer", Assert.Single(preview.Warnings));
        Assert.True(preview.LosesData);
        Assert.Equal(
            [@"New folder on right: src\Legacy", @"Copy to right: src\Legacy\OldOrder.cs", @"Copy to right: src\Legacy\OldTotals.cs", @"Replace on right: src\Orders\PriceCalculator.cs"],
            Dialogs.Steps);

        Assert.Equal("class OldOrder;", File.ReadAllText(Path.Combine(RightRoot, "src", "Legacy", "OldOrder.cs")));
        Assert.Equal("decimal taxRate = 0.19m;", File.ReadAllText(Path.Combine(RightRoot, "src", "Orders", "PriceCalculator.cs")));
        Assert.Equal(ItemStatus.Same, Find(tab, "Legacy").Status);
        Assert.Equal("3 files copied", tab.Notice);
        AssertNoErrors();
    });

    [Fact]
    public Task DeletesIntoTheRealRecycleBin() => WithProject(async (window, _, tab) =>
    {
        string marker = Guid.NewGuid().ToString();
        WriteSide(CompareSide.Right, "src/unique.txt", marker);
        await tab.CompareCommand.ExecuteAsync(null);
        var surface = Find<FolderSurface>(window);
        await WpfFixture.SettleAsync();
        surface.Press(surface.GetNamePosition(Find(tab, "unique.txt"), CompareSide.Right), 1, ModifierKeys.None);
        surface.Press(surface.GetNamePosition(Find(tab, "Program.cs"), CompareSide.Right), 1, ModifierKeys.Control);
        Assert.Equal(CompareSide.Right, tab.ActiveSide);
        await tab.DeleteCommand.ExecuteAsync(null);

        AssertNoErrors();
        Assert.Equal(["Move 2 files on the right to the Recycle Bin."], Assert.Single(Dialogs.Plans).Facts);
        Assert.False(File.Exists(Path.Combine(RightRoot, "src", "unique.txt")));
        Assert.False(File.Exists(Path.Combine(RightRoot, "src", "Program.cs")));
        Assert.True(File.Exists(Path.Combine(LeftRoot, "src", "Program.cs")));
        Assert.Equal(ItemStatus.LeftOnly, Find(tab, "Program.cs").Status);

        // Windows keeps the contents under another name that starts with $R.
        string bin = Path.Combine(Path.GetPathRoot(Folder)!, "$Recycle.Bin", WindowsIdentity.GetCurrent().User!.Value);
        string recycled = Assert.Single(Directory.GetFiles(bin, "$R*.txt"), path => File.ReadAllText(path) == marker);
        File.Delete(recycled);
        File.Delete(Path.Combine(bin, Path.GetFileName(recycled).Replace("$R", "$I")));
    });

    [Fact]
    public Task MirrorsAndUpdates() => WithProject(async (_, _, tab) =>
    {
        Assert.False(tab.SynchronizeCommand.CanExecute(null));
        await tab.SynchronizeCommand.ExecuteAsync(SyncMode.UpdateBoth);
        Assert.Equal(["Copy 3 files (52 bytes) to the right.", "Copy 2 files (53 bytes) to the left."], Dialogs.Plans[0].Facts);
        Assert.Contains("not clear which one to keep", Dialogs.Plans[0].Warnings[^1]);
        Assert.Equal("1 different, 9 the same", tab.SummaryText);

        WriteSide(CompareSide.Right, "extra/a.txt", "1");
        await tab.CompareCommand.ExecuteAsync(null);
        await tab.SynchronizeCommand.ExecuteAsync(SyncMode.MirrorToRight);
        Assert.Equal(["Copy 1 file (11 bytes) to the right.", "Move 1 file and 1 folder on the right to the Recycle Bin."], Dialogs.Plans[1].Facts);
        Assert.Equal("10 the same", tab.SummaryText);
        Assert.Equal("Version 1.0", File.ReadAllText(Path.Combine(RightRoot, "README.md")));
        Assert.False(Directory.Exists(Path.Combine(RightRoot, "extra")));

        await tab.SynchronizeCommand.ExecuteAsync(SyncMode.MirrorToRight);
        Assert.Equal((2, "There is nothing to do."), (Dialogs.Plans.Count, tab.Notice));
        AssertNoErrors();
    });

    [Fact]
    public Task OpensFilesAndNoticesTheirChanges() => WithProject(async (window, viewModel, tab) =>
    {
        var surface = Find<FolderSurface>(window);
        DoubleClick(surface, Find(tab, "Legacy"));
        Assert.Contains("OldOrder.cs", ShowRows(tab));
        await WpfFixture.SettleAsync();
        DoubleClick(surface, Find(tab, "OldOrder.cs"));
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is TextCompareViewModel { HasSession: true, IsBusy: false });
        Assert.Equal("OldOrder.cs ↔ (no file)", viewModel.SelectedTab!.Title);
        await viewModel.CloseTabCommand.ExecuteAsync(null);
        Assert.Same(tab, viewModel.SelectedTab);

        viewModel.AddTabCommand.Execute(null);
        Assert.Equal(TabKind.Home, viewModel.SelectedTab!.Kind);
        viewModel.SelectedTab = tab;
        DoubleClick(surface, Find(tab, "Program.cs"));
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is TextCompareViewModel { HasSession: true, IsBusy: false });
        var text = (TextCompareViewModel)viewModel.SelectedTab!;
        Assert.Equal(1, viewModel.Tabs.IndexOf(text));
        Assert.Equal("Program.cs", text.Title);
        text.CopyAllToRightCommand.Execute(null);
        await text.SaveCommand.ExecuteAsync(null);

        // Closing goes back to the folders, and not to the empty tab next to it.
        await viewModel.CloseTabCommand.ExecuteAsync(null);
        Assert.Same(tab, viewModel.SelectedTab);
        await WpfFixture.WaitUntilAsync(() => Find(tab, "Program.cs").Status == ItemStatus.Same);
        AssertNoErrors();
    });

    [Fact]
    public Task WorksWithTheKeyboard() => WithProject(async (window, _, tab) =>
    {
        var surface = Find<FolderSurface>(window);
        Assert.Same(surface, FocusManager.GetFocusedElement(window));
        tab.CollapseAllCommand.Execute(null);
        Assert.Equal("docs src LICENSE README.md", ShowRows(tab));
        Press(surface, Key.Down);
        Press(surface, Key.Right);
        Assert.Equal("docs src Legacy Orders Program.cs LICENSE README.md", ShowRows(tab));
        surface.HandleKey(Key.End, ModifierKeys.Shift);
        Assert.Equal(6, tab.Browser!.SelectedCount);
        TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, surface, "l"));
        Assert.Equal("Legacy", tab.Browser.Current!.Name);
        TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, surface, "i"));
        Assert.Equal("LICENSE", tab.Browser.Current!.Name);

        tab.NextCommand.Execute(null);
        Assert.Equal("README.md", tab.Browser.Current!.Name);
        Assert.False(tab.NextCommand.CanExecute(null));
        tab.PreviousCommand.Execute(null);
        tab.PreviousCommand.Execute(null);
        Assert.Equal("PriceCalculator.cs", tab.Browser.Current!.Name);
        Assert.Equal("docs src Legacy Orders Discount.cs Order.cs PriceCalculator.cs Program.cs LICENSE README.md", ShowRows(tab));
        surface.HandleKey(Key.A, ModifierKeys.Control);

        // The tenth item exists only on the right.
        Assert.Equal((9, CompareSide.Left), (tab.Browser.SelectedCount, tab.ActiveSide));
        Press(surface, Key.Tab);
        Assert.Equal((1, CompareSide.Right), (tab.Browser.SelectedCount, tab.ActiveSide));
        surface.HandleKey(Key.A, ModifierKeys.Control);
        Assert.Equal((6, CompareSide.Right), (tab.Browser.SelectedCount, tab.ActiveSide));
        Assert.False(surface.HandleKey(Key.Tab, ModifierKeys.None));
        Assert.True(surface.HandleKey(Key.Tab, ModifierKeys.Shift));
        Assert.Equal(CompareSide.Left, tab.ActiveSide);
        await WpfFixture.SettleAsync();
        AssertNoErrors();
    });

    [Fact]
    public Task FiltersAndHidesEqualItems() => WithProject(async (window, _, tab) =>
    {
        tab.ShowOnlyDifferences = true;
        Assert.Equal("src Legacy Orders Discount.cs PriceCalculator.cs Program.cs README.md", ShowRows(tab));

        var box = Find<TextBox>(window, box => box.Name == "FilterBox");
        box.Focus();
        box.Text = "*.cs;-legacy";
        Press(box, Key.Enter);
        await WpfFixture.WaitUntilAsync(() => tab.Browser!.Session.Options.Filter == "*.cs;-legacy" && tab is { IsBusy: false, IsComparing: false });
        Assert.Equal("src Orders Discount.cs PriceCalculator.cs Program.cs", ShowRows(tab));
        Assert.Equal("2 different, 1 only on the right, 1 the same", tab.SummaryText);

        tab.Mode = FolderCompareMode.Contents;
        await WpfFixture.WaitUntilAsync(() => tab.Browser!.Session.Options.Mode == FolderCompareMode.Contents && tab is { IsBusy: false, IsComparing: false });
        AssertNoErrors();
    });

    [Fact]
    public Task KeepsItsPlaceInLongLists() => ShowAsync(async (window, viewModel) =>
    {
        for (int i = 0; i < 400; i++)
        {
            WriteBoth($"file {i:000}.txt", "same");
            if (i % 10 == 0) WriteSide(CompareSide.Right, $"file {i:000}.txt", "different");
        }

        var tab = await OpenAsync(viewModel);
        var surface = Find<FolderSurface>(window);
        tab.Browser!.GoTo(Find(tab, "file 300.txt"));
        await WpfFixture.SettleAsync();
        double offset = tab.Browser.CurrentRow - surface.TopRow;
        Assert.InRange(offset, 1, surface.ViewportRows - 2);
        tab.ShowOnlyDifferences = true;
        Assert.Equal((40, "file 300.txt"), (tab.Browser.Rows.Count, tab.Browser.Current!.Name));
        Assert.InRange(tab.Browser.CurrentRow, surface.TopRow, surface.TopRow + surface.ViewportRows - 1);
        tab.ShowOnlyDifferences = false;
        await tab.CompareCommand.ExecuteAsync(null);
        await WpfFixture.SettleAsync();
        Assert.Equal("file 300.txt", tab.Browser.Current!.Name);
        Assert.InRange(tab.Browser.CurrentRow, surface.TopRow, surface.TopRow + surface.ViewportRows - 1);

        // Rows above the visible ones disappear, and the first visible one stays.
        surface.TopRow = 100;
        await WpfFixture.SettleAsync();
        tab.ShowOnlyDifferences = true;
        Assert.Equal("file 100.txt", tab.Browser.Rows[(int)surface.TopRow].Item.Name);
        AssertNoErrors();
    });

    [Fact]
    public Task ChangesTheKindOfATab() => ShowAsync(async (window, viewModel) =>
    {
        WriteProject();
        viewModel.SelectedTab!.ChangeKindCommand.Execute(TabKind.Folders);
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "start-folders");
        Dialogs.Folder = LeftRoot;
        viewModel.SelectedTab.BrowseLeftCommand.Execute(null);
        Assert.Equal((LeftRoot, TabKind.Folders, 1), (viewModel.SelectedTab.LeftPath, viewModel.SelectedTab.Kind, viewModel.Tabs.Count));

        // The paths decide in the end.
        viewModel.SelectedTab.LeftPath = Path.Combine(LeftRoot, "README.md");
        viewModel.SelectedTab.RightPath = Path.Combine(RightRoot, "README.md");
        await viewModel.SelectedTab.CompareCommand.ExecuteAsync(null);
        Assert.True(viewModel.SelectedTab is TextCompareViewModel { HasSession: true });

        viewModel.SelectedTab.RightPath = RightRoot;
        await viewModel.SelectedTab.CompareCommand.ExecuteAsync(null);
        Assert.Contains("two files or two folders", Assert.Single(Dialogs.Errors));
    });

    [Fact]
    public Task RefusesFoldersInsideEachOther() => ShowAsync(async (_, viewModel) =>
    {
        WriteProject();
        viewModel.Open(LeftRoot, Path.Combine(LeftRoot, "src"));
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is FolderCompareViewModel { HasSession: true, IsBusy: false, IsComparing: false });
        var tab = (FolderCompareViewModel)viewModel.SelectedTab!;
        await tab.SynchronizeCommand.ExecuteAsync(SyncMode.MirrorToRight);
        Assert.Empty(Dialogs.Plans);
        Assert.Contains("inside the other", Assert.Single(Dialogs.Errors));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task AsksBeforeChangingFiles(bool accept) => WithProject(async (window, _, tab) =>
    {
        WriteSide(CompareSide.Right, "extra/a.txt", "1");
        await tab.CompareCommand.ExecuteAsync(null);
        var plan = FolderPlan.Synchronize(tab.Browser!.Session.Root, SyncMode.MirrorToRight);
        var dialog = new PlanWindow { DataContext = new PlanPreview("Make the right side like the left side", "Synchronise", plan, _ => true), Owner = window };
        string clicked = accept ? "AcceptButton" : "CancelButton";
        var clicking = dialog.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                if (accept) WpfFixture.Capture(dialog, "preview");
                Assert.Equal("CancelButton", (FocusManager.GetFocusedElement(dialog) as Button)?.Name);
            }
            finally
            {
                IInvokeProvider button = new ButtonAutomationPeer(Find<Button>(dialog, button => button.Name == clicked));
                button.Invoke();
            }
        }, DispatcherPriority.ContextIdle);
        Assert.Equal(accept, dialog.ShowDialog());
        await clicking;
    });

    [Fact]
    public Task MenusFindTheirCommands() => WithProject(async (window, _, tab) =>
    {
        var surface = Find<FolderSurface>(window);
        surface.Press(surface.GetNamePosition(Find(tab, "Order.cs"), CompareSide.Left), 1, ModifierKeys.None);
        surface.ContextMenu.PlacementTarget = surface;
        surface.ContextMenu.IsOpen = true;
        await WpfFixture.SettleAsync();
        Assert.All(surface.ContextMenu.Items.OfType<MenuItem>(), item => Assert.NotNull(item.Command));
        surface.ContextMenu.IsOpen = false;

        var synchronize = Find<Menu>(window).Items.OfType<MenuItem>().Single();
        synchronize.IsSubmenuOpen = true;
        await WpfFixture.SettleAsync();
        Assert.All(synchronize.Items.OfType<MenuItem>(), item => Assert.True(item.IsEnabled && item.Command == tab.SynchronizeCommand));
        synchronize.IsSubmenuOpen = false;
    });
}
