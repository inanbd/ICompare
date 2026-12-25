using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ICompare.App.Controls;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core;
using ICompare.Core.Editing;
using ICompare.Core.Folders;

namespace ICompare.App.Tests;

[Collection(nameof(WpfFixture))]
public sealed class ProblemTests(WpfFixture wpf) : WindowTests(wpf)
{
    private const string Good = """
        {
          "name": "Corner shop",
          "open": true,
          "currency": "EUR",
          "products": [
            { "id": 1, "title": "Apples", "price": 2.5 },
            { "id": 2, "title": "Pears", "price": 3 },
            { "id": 3, "title": "Plums", "price": 4.2 }
          ],
          "delivery": {
            "days": ["Monday", "Friday"],
            "free": 30
          }
        }
        """;

    private static readonly string Broken = Good.Replace("\"open\": true,", "\"open\": True,").Replace("\"price\": 3 },", "\"price\": 3 }").Replace("\"Plums\"", "\"Cherries\"").Replace("\"free\": 30", "'free': 30,");

    private async Task<TextCompareViewModel> CompareAsync(MainViewModel viewModel, string left, string right, string name = "shop.json")
    {
        viewModel.Open(Write(@"old\" + name, left), Write(@"new\" + name, right));
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is { HasSession: true, IsBusy: false });
        await WpfFixture.SettleAsync();
        Assert.Empty(Dialogs.Errors);
        return Assert.IsType<TextCompareViewModel>(viewModel.SelectedTab);
    }

    /// <summary>Counts the pixels in a line, below the letters, that have the colour of mistakes.</summary>
    private static int CountMarks(TextSurface surface, CompareSide side, int line)
    {
        surface.UpdateLayout();
        var color = ((SolidColorBrush)DiffColors.For(surface).Problem).Color;
        var bitmap = new RenderTargetBitmap((int)surface.ActualWidth * 4, (int)surface.ActualHeight * 4, 384, 384, PixelFormats.Pbgra32);
        bitmap.Render(surface);
        var first = surface.GetCharacterArea(side, line, 0);
        int left = (int)(first.X * 4), top = (int)((first.Y + first.Height - 4) * 4), width = Math.Min(bitmap.PixelWidth - left, (int)(surface.ActualWidth * 4 / 3)), height = 16;
        var pixels = new int[width * height];
        bitmap.CopyPixels(new Int32Rect(left, top, width, height), pixels, width * 4, 0);
        return pixels.Count(pixel => pixel == (0xFF << 24 | color.R << 16 | color.G << 8 | color.B));
    }

    private static string GetBar(MainWindow window) =>
        Find<ProblemBar>(window) is { IsVisible: true } bar ? $"{Find<TextBlock>(bar, text => text.Name == "MessageText").Text} [{Find<TextBlock>(bar, text => text.Name == "CountText").Text}]" : "";

    private static void Click(MainWindow window, string name) =>
        Find<ButtonBase>(Find<ProblemBar>(window), button => button.Name == name).Command.Execute(null);

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task LeadsFromOneMistakeToTheNext(string theme) => ShowAsync(async (window, viewModel) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        var tab = await CompareAsync(viewModel, Good, Broken);
        await WpfFixture.WaitUntilAsync(() => tab.Problems.IsVisible);
        await WpfFixture.SettleAsync();
        Assert.Equal("Right, line 3: “True” must be written in small letters. [Error 1 of 4]", GetBar(window));
        var surface = Find<DiffSurface>(window);
        Assert.True(CountMarks(surface, CompareSide.Right, 2) > 50);
        Assert.Equal(0, CountMarks(surface, CompareSide.Left, 2));
        Assert.Equal(0, CountMarks(surface, CompareSide.Right, 3));
        WpfFixture.Capture(window, "problems-" + theme);

        // First to the one that the bar tells about, and then on.
        Assert.Equal(CompareSide.Left, tab.Editor!.Side);
        Click(window, "NextButton");
        Assert.Equal(new TextSelection(CompareSide.Right, new TextPosition(2, 10)), tab.Editor.Selection);
        Click(window, "NextButton");
        Assert.Equal((CompareSide.Right, 6), (tab.Editor.Side, tab.Editor.Selection.Caret.Line));
        Assert.Equal("Right, line 7: A comma is missing. [Error 2 of 4]", GetBar(window));
        Click(window, "PreviousButton");
        Click(window, "PreviousButton");
        Assert.Equal("Right, line 12: There is a comma after the last item. [Error 4 of 4]", GetBar(window));

        // The bar tells about the line that the user has clicked.
        tab.Editor.GoToLine(CompareSide.Right, 2);
        Assert.StartsWith("Right, line 3: ", GetBar(window));

        // From somewhere else, the way leads to what the bar shows.
        tab.Editor.GoToLine(CompareSide.Left, 0);
        Click(window, "ShowButton");
        Assert.Equal(new TextSelection(CompareSide.Right, new TextPosition(2, 10)), tab.Editor.Selection);
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task FollowsTyping() => ShowAsync(async (window, viewModel) =>
    {
        var tab = await CompareAsync(viewModel, Good, Good.Replace("Pears", "Cherries"));
        await WpfFixture.WaitUntilAsync(() => tab.Problems.Finder!.Completion.IsCompleted);
        Assert.Equal("", GetBar(window));

        tab.Editor!.GoTo(CompareSide.Left, new TextPosition(2, 11));
        tab.Editor.Type(" x");
        await WpfFixture.WaitUntilAsync(() => tab.Problems.IsVisible);
        await WpfFixture.SettleAsync();
        Assert.StartsWith("Left, line 3: ", GetBar(window));
        Assert.True(CountMarks(Find<DiffSurface>(window), CompareSide.Left, 2) > 10);

        await tab.UndoCommand.ExecuteAsync(null);
        await WpfFixture.WaitUntilAsync(() => !tab.Problems.IsVisible);
        await WpfFixture.SettleAsync();
        Assert.Equal("", GetBar(window));
        Assert.Equal(0, CountMarks(Find<DiffSurface>(window), CompareSide.Left, 2));

        // Behind the end of a line, where there is no character.
        tab.Editor.GoTo(CompareSide.Left, new TextPosition(1, 24));
        tab.Editor.Delete(-1, byWord: false);
        await WpfFixture.WaitUntilAsync(() => tab.Problems.IsVisible);
        await WpfFixture.SettleAsync();
        Assert.Equal("Left, line 2: A comma is missing. [1 error]", GetBar(window));
        Assert.True(CountMarks(Find<DiffSurface>(window), CompareSide.Left, 1) > 10);
        Click(window, "CloseButton");
        await WpfFixture.SettleAsync();
        Assert.Equal("", GetBar(window));
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task CanBeTurnedOffInTheSettings() => ShowAsync(async (window, viewModel) =>
    {
        var tab = await CompareAsync(viewModel, Broken, Good);
        await WpfFixture.WaitUntilAsync(() => tab.Problems.IsVisible);
        Settings.Change(settings => settings with { FindsProblems = false });
        await WpfFixture.SettleAsync();
        Assert.Null(tab.Problems.Finder);
        Assert.Equal("", GetBar(window));
        Assert.Equal(0, CountMarks(Find<DiffSurface>(window), CompareSide.Left, 2));
        Assert.Null((await CompareAsync(viewModel, Broken, Good, "other.json")).Problems.Finder);
        Settings.Change(settings => settings with { FindsProblems = true });
        await WpfFixture.WaitUntilAsync(() => tab.Problems.IsVisible);
    });

    [Fact]
    public Task FindsMistakesInTheResultOfAMerge() => ShowAsync(async (window, viewModel) =>
    {
        viewModel.SelectedTab!.ChangeKindCommand.Execute(TabKind.Merge);
        var tab = Assert.IsType<MergeViewModel>(viewModel.SelectedTab);

        const string Base = "{\n  \"a\": 1,\n  \"b\": 2,\n  \"c\": 3,\n  \"d\": 4\n}\n";
        (tab.LeftPath, tab.BasePath) = (Write("mine.json", Base.Replace("1", "10")), Write("base.json", Base));
        (tab.RightPath, tab.OutputPath) = (Write("theirs.json", Base.Replace("4", "40")), Path.Combine(Folder, "result.json"));
        await tab.CompareCommand.ExecuteAsync(null);
        Assert.Empty(Dialogs.Errors);
        await WpfFixture.WaitUntilAsync(() => tab.Problems.Finder!.Completion.IsCompleted);
        Assert.Equal("", GetBar(window));

        tab.Editor!.GoTo(CompareSide.Result, new TextPosition(1, 10));
        tab.Editor.Type(",");
        await WpfFixture.WaitUntilAsync(() => tab.Problems.IsVisible);
        await WpfFixture.SettleAsync();
        Assert.Equal("Result, line 2: There is a comma too many. [1 error]", GetBar(window));
        Assert.True(CountMarks(Find<MergeSurface>(window), CompareSide.Result, 1) > 10);
        WpfFixture.Capture(window, "problems-merge");
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task ListsBrokenFilesOfAFolder(string theme) => ShowAsync(async (window, viewModel) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        foreach (string side in new[] { "old", "new" })
        {
            Write($@"{side}\shop\config\products.json", side == "new" ? Broken : Good);
            Write($@"{side}\shop\config\settings.xml", "<settings>\n  <theme>dark</theme>\n</settings>\n");
            Write($@"{side}\shop\web\index.html", "<!DOCTYPE html>\n<html>\n<body>\n  <div class=\"menu\">\n    <a href=\"/\">Start</a>\n</body>\n</html>\n");
            Write($@"{side}\shop\web\style.css", "body {\n  margin: 0\n  color: black;\n}\n");
            Write($@"{side}\shop\web\basket.js", "function add(item) {\n  basket.push(item;\n}\n");
            Write($@"{side}\shop\readme.txt", "{");
        }

        viewModel.Open(Path.Combine(Folder, "old"), Path.Combine(Folder, "new"));
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is FolderCompareViewModel { HasSession: true, IsBusy: false, IsComparing: false });
        var tab = (FolderCompareViewModel)viewModel.SelectedTab!;
        tab.Browser!.SetExpandedInside([.. tab.Browser.Session.Root.Children], true);
        await WpfFixture.SettleAsync();
        var surface = Find<FolderSurface>(window);

        // Nothing to check, and nothing wrong.
        Select("readme.txt", CompareSide.Right);
        await tab.CheckSelectionCommand.ExecuteAsync(null);
        Assert.StartsWith("There are no JSON", tab.Notice);
        Select("settings.xml", CompareSide.Right);
        await tab.CheckSelectionCommand.ExecuteAsync(null);
        Assert.Equal("No errors in 1 file", tab.Notice);
        Assert.Null(Dialogs.BrokenFiles);

        Select("shop", CompareSide.Left);
        await tab.CheckSelectionCommand.ExecuteAsync(null);
        Assert.Equal("3 files with errors on the left", Dialogs.BrokenFiles!.Title);
        Select("shop", CompareSide.Right);
        await tab.CheckSelectionCommand.ExecuteAsync(null);
        var list = Dialogs.BrokenFiles;
        Assert.Equal("4 files with errors on the right", list.Title);
        Assert.StartsWith("5 files checked in ", list.Summary);
        Assert.Equal(
            [
                @"shop\config\products.json, 4 errors, Line 3: “True” must be written in small letters.",
                @"shop\web\basket.js, 1 error, Line 2: Unexpected token ';'.",
                @"shop\web\index.html, 1 error, Line 4: <div> is not closed before </body> in line 6.",
                @"shop\web\style.css, 1 error, Line 2: A ; is missing.",
            ],
            list.Files.Select(file => file.ToString()));

        var dialog = new BrokenFilesWindow { DataContext = list, Owner = window, ThemeMode = window.ThemeMode };
        dialog.Show();
        try
        {
            await WpfFixture.SettleAsync();
            Assert.Equal(4, Find<ListBox>(dialog).Items.Count);
            WpfFixture.Capture(dialog, "broken-files-" + theme);
            Find<Button>(dialog, button => button.Name == "CopyButton").Command.Execute(null);
            Assert.Equal(7, Dialogs.Clipboard!.Split(Environment.NewLine).Length);

            // The list stays, so that the next file is only a click away.
            list.Selected = list.Files[2];
            Find<Button>(dialog, button => button.Name == "OpenButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is TextCompareViewModel { HasSession: true, IsBusy: false });
            var page = (TextCompareViewModel)viewModel.SelectedTab!;
            Assert.Equal(new TextSelection(CompareSide.Right, new TextPosition(3, 2)), page.Editor!.Selection);
            Assert.True(dialog.IsVisible);
            await WpfFixture.WaitUntilAsync(() => page.Problems.IsVisible);
            Assert.Equal((CompareSide.Right, true), (page.Problems.Current!.Side, page.Problems.HasSeveral));
        }
        finally
        {
            dialog.Close();
        }

        Assert.Empty(Dialogs.Errors);

        void Select(string name, CompareSide side) =>
            surface.PressRight(surface.GetNamePosition(FolderCompareSession.EnumerateItems(tab.Browser!.Session.Root).Single(item => item.Name == name), side));
    });
}
