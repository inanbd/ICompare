using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ICompare.App.Controls;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core;
using ICompare.Core.Folders;

namespace ICompare.App.Tests;

/// <summary>Archives that are opened like folders, and files in them.</summary>
[Collection(nameof(WpfFixture))]
public sealed class ArchiveTabTests(WpfFixture wpf) : WindowTests(wpf)
{
    private static readonly DateTime Noon = new(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);

    private static string SevenZip => Path.Combine(AppContext.BaseDirectory, "solid.7z");

    private string Release => Path.Combine(Folder, "Shop 1.0.zip");
    private string Project => Path.Combine(Folder, "Shop");

    /// <param name="hours">Modification time, relative to noon.</param>
    private void WriteFile(string path, string text, double hours = 0) => File.SetLastWriteTimeUtc(Write(path, text), Noon.AddHours(hours));

    /// <summary>Packs a folder and removes it.</summary>
    private string Pack(string folder)
    {
        string path = Path.Combine(Folder, folder), archive = path + ".zip";
        ZipFile.CreateFromDirectory(path, archive);
        Directory.Delete(path, recursive: true);
        return archive;
    }

    /// <summary>A released version in an archive, and the folder in which work went on.</summary>
    private void WriteShop()
    {
        foreach (var (folder, isNew) in new[] { ("Shop 1.0", false), ("Shop", true) })
        {
            WriteFile($"{folder}/docs/manual.md", "# Manual");
            WriteFile($"{folder}/docs/images/logo.svg", "<svg/>");
            WriteFile($"{folder}/src/Orders/Order.cs", "class Order;");
            WriteFile($"{folder}/src/Orders/PriceCalculator.cs", isNew ? "var tax = 0.21m;\r\n// Discounts\r\n" : "var tax = 0.19m;\r\n", isNew ? 30 : 0);
            WriteFile($"{folder}/LICENSE", "MIT", isNew ? 9 : 0);
            WriteFile($"{folder}/README.md", isNew ? "Version 1.1" : "Version 1.0", isNew ? 40 : 0);
        }

        WriteFile("Shop 1.0/src/Legacy/OldOrder.cs", "class OldOrder;");
        WriteFile("Shop/src/Orders/Discount.cs", "class Discount;", 30);
        Pack("Shop 1.0");
    }

    private Task WithShop(Func<MainWindow, MainViewModel, FolderCompareViewModel, Task> test) => ShowAsync(async (window, viewModel) =>
    {
        WriteShop();
        await test(window, viewModel, await OpenAsync<FolderCompareViewModel>(viewModel, Release, Project));
    });

    private static async Task<T> OpenAsync<T>(MainViewModel viewModel, string left, string right) where T : ComparisonViewModel
    {
        viewModel.Open(left, right);
        return await WaitForAsync<T>(viewModel);
    }

    private static async Task<T> WaitForAsync<T>(MainViewModel viewModel) where T : ComparisonViewModel
    {
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is T { HasSession: true, IsBusy: false } and not FolderCompareViewModel { IsComparing: true });
        return (T)viewModel.SelectedTab!;
    }

    private static FolderItem Find(FolderCompareViewModel tab, string name) =>
        FolderCompareSession.EnumerateItems(tab.Browser!.Session.Root).Single(item => item.Name == name);

    /// <summary>Opens the pair of files with a name in its own tab.</summary>
    private static async Task<T> OpenItemAsync<T>(MainViewModel viewModel, FolderCompareViewModel tab, string name) where T : ComparisonViewModel
    {
        viewModel.SelectedTab = tab;
        tab.Browser!.GoTo(Find(tab, name));
        tab.OpenItemCommand.Execute(null);
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab != tab);
        return await WaitForAsync<T>(viewModel);
    }

    private void AssertNoErrors() => Assert.True(Dialogs.Errors.Count == 0, string.Join('\n', Dialogs.Errors));

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task ShowsAnArchiveNextToAFolder(string theme) => WithShop(async (window, _, tab) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        tab.Browser!.Select(tab.Browser.FindRow(Find(tab, "PriceCalculator.cs")));
        await WpfFixture.SettleAsync();
        Find<FolderSurface>(window).InvalidateVisual();
        await WpfFixture.SettleAsync();

        Assert.True(CountColors(WpfFixture.Capture(window, "archive-" + theme)) > 20, "The window looks empty.");
        Assert.Equal("Shop 1.0.zip ↔ Shop", tab.Title);
        Assert.Equal("2 different, 2 only on the left, 1 only on the right, 4 the same", tab.SummaryText);
        Assert.Equal(("ZIP archive, read-only", ""), (tab.LeftDescription, tab.RightDescription));
        Assert.False(tab.ComparesFiles);
        AssertNoErrors();
    });

    [Fact]
    public Task CopiesOutOfAnArchiveButNeverIntoIt() => WithShop(async (window, _, tab) =>
    {
        var surface = Find<FolderSurface>(window);
        surface.Press(surface.GetNamePosition(Find(tab, "README.md"), CompareSide.Left), 1, ModifierKeys.None);
        Assert.Equal((CompareSide.Left, false), (tab.ActiveSide, tab.DeleteCommand.CanExecute(null)));
        Assert.False(tab.CopyToLeftCommand.CanExecute(null) || tab.DeleteLeftCommand.CanExecute(null));
        Assert.True(tab.CopyToRightCommand.CanExecute(null) && tab.DeleteRightCommand.CanExecute(null));
        Assert.Equal(
            [SyncMode.UpdateRight, SyncMode.MirrorToRight], Enum.GetValues<SyncMode>().Where(mode => tab.SynchronizeCommand.CanExecute(mode)).Order());
        surface.Press(surface.GetNamePosition(Find(tab, "README.md"), CompareSide.Right), 1, ModifierKeys.None);
        Assert.True(tab.DeleteCommand.CanExecute(null));
        tab.ShowInExplorerCommand.Execute(null);
        tab.ActiveSide = CompareSide.Left;
        tab.ShowInExplorerCommand.Execute(null);
        Assert.Equal([Path.Combine(Project, "README.md"), Release], Dialogs.Questions);

        surface.Press(surface.GetNamePosition(Find(tab, "Legacy"), CompareSide.Left), 1, ModifierKeys.Control);
        await tab.CopyToRightCommand.ExecuteAsync(null);

        AssertNoErrors();
        Assert.Equal("2 files copied", tab.Notice);
        Assert.Equal("Version 1.0", File.ReadAllText(Path.Combine(Project, "README.md")));
        Assert.Equal(Noon, File.GetLastWriteTimeUtc(Path.Combine(Project, "README.md")));
        Assert.Equal("class OldOrder;", File.ReadAllText(Path.Combine(Project, "src", "Legacy", "OldOrder.cs")));
        Assert.Equal("1 different, 1 only on the right, 6 the same", tab.SummaryText);
    });

    [Fact]
    public Task OpensFilesInAnArchiveForReading() => WithShop(async (window, viewModel, tab) =>
    {
        var text = await OpenItemAsync<TextCompareViewModel>(viewModel, tab, "PriceCalculator.cs");
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "archive-text");
        Assert.Equal((Path.Combine(Release, "src", "Orders", "PriceCalculator.cs"), "PriceCalculator.cs"), (text.LeftPath, text.Title));
        Assert.EndsWith("read-only", text.LeftFormat);
        Assert.DoesNotContain("read-only", text.RightFormat);
        Assert.False(text.CopyToLeftCommand.CanExecute(null) || text.CopyAllToLeftCommand.CanExecute(null));

        var surface = Find<DiffSurface>(window);
        surface.Press(At(surface, CompareSide.Left, 0, 0), 1, false);
        Type(surface, "x");
        Assert.Equal("Files in archives cannot be changed.", text.Notice);
        Assert.False(text.HasUnsavedChanges);

        text.CopyAllToRightCommand.Execute(null);
        await text.SaveCommand.ExecuteAsync(null);
        Assert.Equal("var tax = 0.19m;\r\n", File.ReadAllText(text.RightPath));
        await viewModel.CloseTabCommand.ExecuteAsync(null);
        Assert.Same(tab, viewModel.SelectedTab);
        await WpfFixture.WaitUntilAsync(() => Find(tab, "PriceCalculator.cs").Status == ItemStatus.Same);
        AssertNoErrors();
    });

    [Fact]
    public Task ShowsEverythingThatArchivesContain() => ShowAsync(async (_, viewModel) =>
    {
        foreach (string side in new[] { "1", "2" })
        {
            WriteFile($"{side}/prices.csv", $"Name,Price\r\nTea,{side}\r\n");
            WriteFile($"{side}/inner/deep.txt", $"Text {side}");
            string inner = Pack($"{side}/inner");
            Assert.True(File.Exists(inner));
            File.WriteAllBytes(Path.Combine(Folder, side, "program.bin"), [0, 1, 2, 3, 0, 0, byte.Parse(side)]);
            var picture = BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgr32, null, new[] { 0xFF0000, int.Parse(side) }, 8);
            var encoder = new PngBitmapEncoder { Frames = { BitmapFrame.Create(picture) } };
            using (var file = File.Create(Path.Combine(Folder, side, "picture.png"))) encoder.Save(file);
            Pack(side);
        }

        var tab = await OpenAsync<FolderCompareViewModel>(viewModel, Path.Combine(Folder, "1.zip"), Path.Combine(Folder, "2.zip"));
        Assert.Equal("4 different", tab.SummaryText);

        var picturePair = await OpenItemAsync<ImageCompareViewModel>(viewModel, tab, "picture.png");
        Assert.DoesNotContain("the same", picturePair.SummaryText);
        await OpenItemAsync<TableCompareViewModel>(viewModel, tab, "prices.csv");
        await OpenItemAsync<HexCompareViewModel>(viewModel, tab, "program.bin");
        var innerTab = await OpenItemAsync<FolderCompareViewModel>(viewModel, tab, "inner.zip");
        Assert.Equal("1 different", innerTab.SummaryText);
        var text = await OpenItemAsync<TextCompareViewModel>(viewModel, innerTab, "deep.txt");
        Assert.Equal(Path.Combine(Folder, "1.zip", "inner.zip", "deep.txt"), text.LeftPath);
        Assert.Equal(6, viewModel.Tabs.Count);
        AssertNoErrors();

        // Nothing is locked or left behind, although all these tabs are still open.
        File.Delete(Path.Combine(Folder, "1.zip"));
        await text.CheckForExternalChangesAsync();
        Assert.True(text.IsOutdated);
    });

    [Fact]
    public Task ComparesTwoArchivesInTheWayTheUserWants() => ShowAsync(async (window, viewModel) =>
    {
        WriteShop();
        Dialogs.Archive = Release;
        viewModel.SelectedTab!.ChangeKindCommand.Execute(TabKind.Folders);
        var start = Assert.IsType<FolderCompareViewModel>(viewModel.SelectedTab);
        start.BrowseArchiveCommand.Execute(CompareSide.Left);
        start.RightPath = SevenZip;
        await start.CompareCommand.ExecuteAsync(null);
        var tab = await WaitForAsync<FolderCompareViewModel>(viewModel);
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "archive-two");
        Assert.Equal((Release, "ZIP archive, read-only", "7z archive, read-only"), (tab.LeftPath, tab.LeftDescription, tab.RightDescription));
        Assert.True(tab.ComparesFiles && Find<ViewPicker>(window).IsVisible);
        Assert.DoesNotContain(Enum.GetValues<SyncMode>(), mode => tab.SynchronizeCommand.CanExecute(mode));

        tab.FileView = TabKind.Hex;
        var hex = await WaitForAsync<HexCompareViewModel>(viewModel);
        hex.FileView = TabKind.Folders;
        tab = await WaitForAsync<FolderCompareViewModel>(viewModel);

        // Not every file is an archive.
        (tab.LeftPath, tab.RightPath) = (Path.Combine(Project, "README.md"), Path.Combine(Project, "LICENSE"));
        await tab.CompareCommand.ExecuteAsync(null);
        var text = await WaitForAsync<TextCompareViewModel>(viewModel);
        Assert.Equal("README.md is not a ZIP or 7z archive. The text is shown instead.", text.Notice);
        AssertNoErrors();

        (text.LeftPath, text.RightPath) = (Project, Path.Combine(Project, "LICENSE"));
        await text.CompareCommand.ExecuteAsync(null);
        Assert.Contains("Only ZIP and 7z archives can be compared with a folder", Assert.Single(Dialogs.Errors));
        Assert.Same(text, viewModel.SelectedTab);
    });

    [Fact]
    public Task MergesFilesFromArchives() => ShowAsync(async (_, viewModel) =>
    {
        WriteShop();
        viewModel.SelectedTab!.ChangeKindCommand.Execute(TabKind.Merge);
        var tab = Assert.IsType<MergeViewModel>(viewModel.SelectedTab);
        tab.LeftPath = tab.BasePath = Path.Combine(Release, "README.md");
        tab.RightPath = Path.Combine(Project, "README.md");
        await tab.CompareCommand.ExecuteAsync(null);
        AssertNoErrors();
        Assert.StartsWith("No conflicts", tab.SummaryText);

        // The result cannot go into an archive.
        Dialogs.SaveFile = tab.BasePath;
        await tab.SaveCommand.ExecuteAsync(null);
        Assert.Contains("Choose a place outside the archive", Assert.Single(Dialogs.Errors));
    });
}
