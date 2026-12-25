using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ICompare.App.Controls;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core;
using ICompare.Core.Folders;
using ICompare.Core.Integration;
using ICompare.Core.Snapshots;

namespace ICompare.App.Tests;

/// <summary>Snapshots of folders, from the button that saves one to the comparison with it.</summary>
[Collection(nameof(WpfFixture))]
public sealed class SnapshotTabTests(WpfFixture wpf) : WindowTests(wpf)
{
    private static readonly DateTime Noon = new(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);

    private string Project => Path.Combine(Folder, "Shop");

    private string File1 => Path.Combine(Folder, "Shop before.icsnap");

    /// <param name="hours">Modification time, relative to noon.</param>
    private void WriteFile(string path, string text, double hours = 0) => File.SetLastWriteTimeUtc(Write(path, text), Noon.AddHours(hours));

    private void WriteShop()
    {
        WriteFile("Shop/docs/manual.md", "# Manual");
        WriteFile("Shop/src/Orders/Order.cs", "class Order;");
        WriteFile("Shop/src/Orders/PriceCalculator.cs", "var tax = 0.19m;\r\n");
        WriteFile("Shop/src/Legacy/OldOrder.cs", "class OldOrder;");
        WriteFile("Shop/LICENSE", "MIT");
        WriteFile("Shop/README.md", "Version 1.0");
    }

    /// <summary>What happens to the folder after the snapshot.</summary>
    private void Work()
    {
        WriteFile("Shop/src/Orders/PriceCalculator.cs", "var tax = 0.21m;\r\n// Discounts\r\n", 30);
        WriteFile("Shop/src/Orders/Discount.cs", "class Discount;", 30);
        WriteFile("Shop/README.md", "Version 1.1", 40);
        WriteFile("Shop/LICENSE", "MIT", 9);
        Directory.Delete(Path.Combine(Project, "src", "Legacy"), recursive: true);
    }

    private static async Task<FolderCompareViewModel> WaitForAsync(MainViewModel viewModel)
    {
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is FolderCompareViewModel { HasSession: true, IsBusy: false, IsComparing: false });
        return (FolderCompareViewModel)viewModel.SelectedTab!;
    }

    private static FolderItem Find(FolderCompareViewModel tab, string name) =>
        FolderCompareSession.EnumerateItems(tab.Browser!.Session.Root).Single(item => item.Name == name);

    /// <summary>A snapshot, the work after it, and the comparison of both.</summary>
    private Task WithSnapshot(Func<MainWindow, MainViewModel, FolderCompareViewModel, Task> test) => ShowAsync(async (window, viewModel) =>
    {
        WriteShop();
        await Snapshot.CreateAsync(Project, File1, new SnapshotOptions());
        Work();
        viewModel.Open(File1, Project);
        await test(window, viewModel, await WaitForAsync(viewModel));
    });

    [Fact]
    public Task SavesASnapshotOfOneSide() => ShowAsync(async (window, viewModel) =>
    {
        WriteShop();
        viewModel.SelectedTab!.ChangeKindCommand.Execute(TabKind.Folders);
        var tab = Assert.IsType<FolderCompareViewModel>(viewModel.SelectedTab);
        await WpfFixture.SettleAsync();
        var button = Find<IconButton>(window, button => button.Label.StartsWith("Save a snapshot of the right folder", StringComparison.Ordinal));
        Assert.False(button.IsEnabled);

        // No comparison is needed for it.
        tab.RightPath = $"\"{Project}\"";
        tab.Filter = "-Legacy";
        await WpfFixture.SettleAsync();
        Assert.True(button.IsEnabled);
        Assert.False(tab.TakeSnapshotCommand.CanExecute(CompareSide.Left));
        await tab.TakeSnapshotCommand.ExecuteAsync(CompareSide.Right);
        Assert.False(File.Exists(File1));

        Dialogs.SaveFile = File1;
        Dialogs.Answer = question =>
        {
            var snapshot = Assert.IsType<SnapshotViewModel>(question);
            Assert.Equal((Project, true, "-Legacy"), (snapshot.Folder, snapshot.ReadsContents, snapshot.Names));
            snapshot.Names += ";-*.md ";
        };
        await tab.TakeSnapshotCommand.ExecuteAsync(CompareSide.Right);

        Assert.Empty(Dialogs.Errors);
        Assert.Equal("Snapshot of 3 files saved", tab.Notice);
        Assert.Equal($"Shop {DateTime.Today:yyyy-MM-dd}", Dialogs.SnapshotName);
        var saved = Snapshot.Open(File1);
        Assert.Equal((Project, true, "-Legacy;-*.md"), (saved.Folder, saved.HasContents, saved.Filter));

        // There is nothing more to learn from a snapshot, and nothing at all from something else.
        tab.RightPath = File1;
        Assert.False(tab.TakeSnapshotCommand.CanExecute(CompareSide.Right));
        tab.RightPath = Path.Combine(Project, "LICENSE");
        Dialogs.Answer = _ => { };
        await tab.TakeSnapshotCommand.ExecuteAsync(CompareSide.Right);
        Assert.Contains("is not a ZIP or 7z archive", Assert.Single(Dialogs.Errors));
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task AsksWhatToRemember(string theme) => RunAsync(async () =>
    {
        var question = new SnapshotViewModel(@"C:\Projects\Shop", "");
        var window = new QuestionWindow { DataContext = question, ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light };
        window.Show();
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "ask-snapshot-" + theme);
        Find<CheckBox>(window, box => box.Name == "ContentsBox").IsChecked = false;
        Find<TextBox>(window, box => box.Name == "SnapshotNamesBox").Text = " *.cs";
        Assert.Equal(new SnapshotOptions { ReadsContents = false, Filter = "*.cs" }, question.GetOptions());
        window.Close();
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task ShowsWhatHasChangedSinceThen(string theme) => WithSnapshot(async (window, _, tab) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        tab.Browser!.Select(tab.Browser.FindRow(Find(tab, "PriceCalculator.cs")));
        await WpfFixture.SettleAsync();
        Find<FolderSurface>(window).InvalidateVisual();
        await WpfFixture.SettleAsync();

        Assert.True(CountColors(WpfFixture.Capture(window, "snapshot-" + theme)) > 20, "The window looks empty.");
        Assert.Equal("Shop before.icsnap ↔ Shop", tab.Title);
        Assert.Equal("2 different, 2 only on the left, 1 only on the right, 3 the same", tab.SummaryText);
        Assert.StartsWith("Snapshot from ", tab.LeftDescription);
        Assert.DoesNotContain("read-only", tab.LeftDescription);
        Assert.Equal("", tab.RightDescription);
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task OffersOnlyWhatIsPossibleWithoutTheFiles() => WithSnapshot(async (window, viewModel, tab) =>
    {
        var surface = Find<FolderSurface>(window);
        surface.Press(surface.GetNamePosition(Find(tab, "README.md"), CompareSide.Left), 1, ModifierKeys.None);
        Assert.DoesNotContain(true, new[]
        {
            tab.CopyToRightCommand.CanExecute(null), tab.DeleteCommand.CanExecute(null), tab.CopyToFolderCommand.CanExecute(null), tab.CheckSelectionCommand.CanExecute(null),
            tab.OpenInNewTabCommand.CanExecute(null), tab.OpenWithCommand.CanExecute(TabKind.Text), tab.CompareToCommand.CanExecute(null), tab.AutomateCommand.CanExecute(null),
            tab.RenameCommand.CanExecute(null),
        });
        Assert.DoesNotContain(Enum.GetValues<SyncMode>(), mode => tab.SynchronizeCommand.CanExecute(mode));
        Assert.True(tab.CompareSelectionCommand.CanExecute(null) && tab.CreateReportCommand.CanExecute(null) && tab.SaveComparisonCommand.CanExecute(null));

        tab.OpenItemCommand.Execute(null);
        Assert.Same(tab, viewModel.SelectedTab);
        Assert.StartsWith("A snapshot remembers", tab.Notice);

        // The folder itself is still a folder.
        surface.Press(surface.GetNamePosition(Find(tab, "Discount.cs"), CompareSide.Right), 1, ModifierKeys.None);
        Assert.True(tab.DeleteCommand.CanExecute(null) && tab.CopyToFolderCommand.CanExecute(null) && tab.CheckSelectionCommand.CanExecute(null) && tab.CompareToCommand.CanExecute(null));
        Assert.False(tab.CopyToLeftCommand.CanExecute(null));
        tab.CompareToCommand.Execute(null);
        await tab.PickItemCommand.ExecuteAsync(new PickedItem(Find(tab, "Order.cs"), CompareSide.Left));
        Assert.True(tab.IsPicking);
        Assert.StartsWith("There are no files in a snapshot", tab.Notice);
        tab.CancelPickingCommand.Execute(null);

        // A pair of folders opens like in any other comparison.
        tab.Browser!.GoTo(Find(tab, "Orders"));
        tab.OpenInNewTabCommand.Execute(null);
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab != tab);
        var inner = await WaitForAsync(viewModel);
        Assert.Equal((Path.Combine(File1, "src", "Orders"), "1 different, 1 only on the right, 1 the same"), (inner.LeftPath, inner.SummaryText));
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task FindsTheFolderByItself() => ShowAsync(async (_, viewModel) =>
    {
        WriteShop();
        await Snapshot.CreateAsync(Project, File1, new SnapshotOptions());

        // With a double click in Explorer.
        viewModel.Start(new StartRequest(StartAction.Open, File1));
        var tab = await WaitForAsync(viewModel);
        Assert.Equal((File1, Project, "6 the same"), (tab.LeftPath, tab.RightPath, tab.SummaryText));

        // Dropped on one side of a new tab.
        viewModel.AddTabCommand.Execute(null);
        viewModel.SelectedTab!.ChangeKindCommand.Execute(TabKind.Folders);
        viewModel.SelectedTab.Drop([File1], 0.9);
        tab = await WaitForAsync(viewModel);
        Assert.Equal((Project, File1, "6 the same"), (tab.LeftPath, tab.RightPath, tab.SummaryText));

        // Chosen on the start page, or with the button next to the path.
        Dialogs.Archive = File1;
        viewModel.AddTabCommand.Execute(null);
        ((HomeViewModel)viewModel.SelectedTab!).ChooseCommand.Execute(HomeViewModel.OtherChoices.Single(choice => choice.Step == StartStep.PickArchive));
        tab = await WaitForAsync(viewModel);
        Assert.Equal((File1, Project), (tab.LeftPath, tab.RightPath));
        tab.RightPath = Folder;
        tab.BrowseArchiveCommand.Execute(CompareSide.Left);
        Assert.Equal(Folder, tab.RightPath);

        // Two items that are selected in Explorer belong together.
        string copy = Path.Combine(Folder, "Shop later.icsnap");
        File.Copy(File1, copy);
        viewModel.Start(new StartRequest(StartAction.Add, copy));
        Assert.Equal((copy, ""), (viewModel.SelectedTab!.LeftPath, viewModel.SelectedTab.RightPath));
        viewModel.Start(new StartRequest(StartAction.Add, File1));
        tab = await WaitForAsync(viewModel);
        Assert.Equal((File1, copy, "6 the same"), (tab.LeftPath, tab.RightPath, tab.SummaryText));
        Assert.Empty(Dialogs.Errors);
    });
}
