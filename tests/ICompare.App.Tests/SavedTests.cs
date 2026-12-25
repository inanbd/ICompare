using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ICompare.App.Controls;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core;
using ICompare.Core.Diff;
using ICompare.Core.Folders;
using ICompare.Core.Settings;
using ICompare.Core.Tidying;

namespace ICompare.App.Tests;

[Collection(nameof(WpfFixture))]
public sealed class SavedTests(WpfFixture wpf) : WindowTests(wpf)
{
    private string LeftRoot => Path.Combine(Folder, "old");

    private string RightRoot => Path.Combine(Folder, "new");

    private static Task WaitForAsync<T>(MainViewModel viewModel) where T : ComparisonViewModel => WpfFixture.WaitUntilAsync(
        () => viewModel.SelectedTab is T { HasSession: true, IsBusy: false } and not FolderCompareViewModel { IsComparing: true });

    /// <summary>What the user types as the name. Null for somebody who changes their mind.</summary>
    private void AnswerWith(string? name) => Dialogs.Answer = name is null ? null : question =>
    {
        if (question is SaveComparisonViewModel saving) saving.Name = name;
        else ((NameViewModel)question).Name = name;
    };

    private static IconButton GetStar(MainWindow window) => Find<IconButton>(window, button => button.Name == "SaveComparisonButton");

    private static async Task<HomeViewModel> OpenHomeAsync(MainViewModel viewModel)
    {
        viewModel.AddTabCommand.Execute(null);
        await WpfFixture.SettleAsync();
        return Assert.IsType<HomeViewModel>(viewModel.SelectedTab);
    }

    private static void Open(HomeViewModel home, string title)
    {
        home.Selected = home.Items.Single(item => item.Title == title);
        home.OpenCommand.Execute(null);
    }

    [Fact]
    public Task AFolderComparisonOpensAsItWasSaved() => ShowAsync(async (window, viewModel) =>
    {
        foreach (string side in new[] { "old", "new" })
        {
            Write($@"{side}\src\Order.cs", side);
            Write($@"{side}\src\Same.cs", "same");
            Write($@"{side}\src\Order.log", side);
            Write($@"{side}\bin\Order.cs", side);
        }

        Assert.False(GetStar(window).IsEnabled);
        viewModel.Open(LeftRoot, RightRoot);
        await WaitForAsync<FolderCompareViewModel>(viewModel);
        var tab = (FolderCompareViewModel)viewModel.SelectedTab!;
        tab.Mode = FolderCompareMode.Contents;
        await WaitForAsync<FolderCompareViewModel>(viewModel);
        tab.Filter = "*.cs";
        await tab.ApplyFilterCommand.ExecuteAsync(null);
        await WaitForAsync<FolderCompareViewModel>(viewModel);
        await tab.Browser!.Session.SetIgnoredAsync([.. FolderCompareSession.EnumerateItems(tab.Browser.Session.Root).Where(item => item.Name == "bin")], true);
        tab.Shown = ItemFilter.Differences;
        tab.Browser.SortBy(FolderColumn.Size, CompareSide.Left);
        await WpfFixture.SettleAsync();

        // Somebody changes their mind first.
        var star = GetStar(window);
        Assert.Equal(("\uE734", "Save this comparison with a name (Ctrl+Shift+S)", true), (star.Glyph, star.Label, star.IsEnabled));
        star.Command.Execute(null);
        Assert.Empty(Saved.Read());
        AnswerWith("  Shop update ");
        star.Command.Execute(null);
        await WpfFixture.SettleAsync();
        Assert.Equal(("\uE735", "Saved as “Shop update” (Ctrl+Shift+S)", "Shop update", "Saved as “Shop update”"), (star.Glyph, star.Label, tab.Title, tab.Notice));
        var saved = Assert.Single(Saved.Read());
        Assert.Equal((FolderCompareMode.Contents, "*.cs", ItemFilter.Differences), (saved.Folders!.Mode, saved.Folders.Filter, saved.Folders.Shown));
        Assert.Equal(["bin"], saved.Folders.Ignored);

        // What is changed now does not touch what was saved.
        tab.Filter = "*.log";
        await tab.ApplyFilterCommand.ExecuteAsync(null);
        await WaitForAsync<FolderCompareViewModel>(viewModel);
        await WpfFixture.SettleAsync();
        Assert.Equal(("\uE734", "Save the changes to “Shop update” (Ctrl+Shift+S)", "Shop update"), (star.Glyph, star.Label, tab.Title));
        Assert.Equal(saved, Assert.Single(Saved.Read()));

        var home = await OpenHomeAsync(viewModel);
        Assert.False(GetStar(window).IsEnabled);
        Assert.Equal(["Saved: Shop update"], home.Items.Select(item => $"{item.Group}: {item.Title}"));
        Open(home, "Shop update");
        await WaitForAsync<FolderCompareViewModel>(viewModel);
        var again = (FolderCompareViewModel)viewModel.SelectedTab!;
        Assert.NotSame(tab, again);
        Assert.Equal(("Shop update", true, FolderCompareMode.Contents, "*.cs", ItemFilter.Differences, new FolderSort(FolderColumn.Size, CompareSide.Left, true)),
            (again.Title, again.IsSaved, again.Mode, again.Filter, again.Shown, again.Browser!.Sort));
        Assert.Equal((1, 1, 0), (again.Browser.Session.Root.GetCount(ItemStatus.Same), again.Browser.Session.Root.GetCount(ItemStatus.Different) + again.Browser.Session.Root.GetCount(ItemStatus.LeftNewer) + again.Browser.Session.Root.GetCount(ItemStatus.RightNewer), again.Browser.Session.Root.GetCount(ItemStatus.LeftOnly)));
        Assert.True(FolderCompareSession.EnumerateItems(again.Browser.Session.Root).Single(item => item.Name == "bin").IsIgnored);
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "saved-folders");

        // Every kind of change can be saved, and the way back counts as no change.
        again.Shown = ItemFilter.All;
        Assert.False(again.IsSaved);
        again.Shown = ItemFilter.Differences;
        Assert.True(again.IsSaved);
        again.Browser.SortBy(FolderColumn.Name, CompareSide.Left);
        Assert.False(again.IsSaved);
        AnswerWith("Shop update");
        again.SaveComparisonCommand.Execute(null);
        Assert.True(again.IsSaved);
        Assert.Equal(FolderColumn.Name, Assert.Single(Saved.Read()).Folders!.Sort.Column);

        // The other way around it is something else, which still can be saved with the same name.
        await again.SwapCommand.ExecuteAsync(null);
        await WaitForAsync<FolderCompareViewModel>(viewModel);
        Assert.Equal(("new ↔ old", false, "Save the changes to “Shop update”"), (again.Title, again.IsSaved, again.SaveLabel));
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task ATextKeepsItsOwnRules() => ShowAsync(async (window, viewModel) =>
    {
        string left = Write(@"old\prices.cs", "int a = 1; // one\nint b;\nstring c;\n"), right = Write(@"new\prices.cs", "INT a = 2; // two\nint b;\nstring  c;\n");
        viewModel.Open(left, right);
        await WaitForAsync<TextCompareViewModel>(viewModel);
        var tab = (TextCompareViewModel)viewModel.SelectedTab!;
        AnswerWith("Prices");
        tab.SaveComparisonCommand.Execute(null);
        Assert.Equal(CompareOptions.Default, Saved.Read()[0].Text);

        // Rules for one comparison are not the rules for all others.
        var rules = new UnimportantText { BlankLines = false, Patterns = "\\d" };
        Dialogs.Answer = question =>
        {
            if (question is UnimportantViewModel unimportant) (unimportant.BlankLines, unimportant.Patterns) = (rules.BlankLines, rules.Patterns);
        };
        (tab.IgnoreCase, tab.Whitespace, tab.ShowOnlyDifferences) = (true, WhitespaceMode.IgnoreAmount, true);
        tab.DefineUnimportantCommand.Execute(null);
        await WpfFixture.WaitUntilAsync(() => tab is { IsBusy: false, SummaryText: "Only 1 unimportant difference" });
        Assert.False(tab.IsSaved);
        Assert.Equal((false, new UserSettings().Unimportant), (Settings.Read().IgnoresUnimportant, Settings.Read().Unimportant));
        tab.SaveComparisonCommand.Execute(null);
        Assert.True(tab.IsSaved);

        // And the other way around.
        Settings.Change(settings => settings with { Unimportant = new UnimportantText { Patterns = "x" }, FindsProblems = false });
        await WpfFixture.SettleAsync();
        Assert.True(tab.IsSaved);
        Open(await OpenHomeAsync(viewModel), "Prices");
        await WaitForAsync<TextCompareViewModel>(viewModel);
        var again = (TextCompareViewModel)viewModel.SelectedTab!;
        Assert.NotSame(tab, again);
        Assert.Equal((true, true, WhitespaceMode.IgnoreAmount, true, true, "Only 1 unimportant difference"),
            (again.IsSaved, again.IgnoreCase, again.Whitespace, again.ShowOnlyDifferences, again.IgnoreUnimportant, again.SummaryText));
        Assert.Equal(rules, again.Session!.Options.Unimportant);
        Assert.False(Settings.Read().IgnoresUnimportant);

        // Shown in another way, it is still about the saved comparison.
        again.FileView = TabKind.Hex;
        await WaitForAsync<HexCompareViewModel>(viewModel);
        Assert.Equal(("Prices", false, "Save the changes to “Prices”"), (viewModel.SelectedTab!.Title, viewModel.SelectedTab.IsSaved, viewModel.SelectedTab.SaveLabel));
        AnswerWith("Prices, bytes");
        viewModel.SelectedTab.SaveComparisonCommand.Execute(null);
        Assert.Equal([("Prices", "Text", false), ("Prices, bytes", "Hex", true)], Saved.Read().Select(comparison => (comparison.Name, comparison.Comparison.Kind, comparison.Comparison.IsKindChosen)));
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task ATidiedUpTextStaysTidiedUp() => ShowAsync(async (_, viewModel) =>
    {
        viewModel.Open(Write(@"old\prices.json", """{"b":1,"a":[1,2]}"""), Write(@"new\prices.json", "{\n\t\"a\": [1, 2],\n\t\"b\": 3\n}\n"));
        await WaitForAsync<TextCompareViewModel>(viewModel);
        var tab = (TextCompareViewModel)viewModel.SelectedTab!;
        (tab.TidiesUp, tab.IgnoresOrder) = (true, true);
        await WpfFixture.WaitUntilAsync(() => tab is { IsBusy: false, SummaryText: "1 difference", Session.IsTidied: true });
        AnswerWith("Prices");
        tab.SaveComparisonCommand.Execute(null);
        Assert.Equal(new TidyOptions(SortsNames: true), Assert.Single(Saved.Read()).Tidy);

        Open(await OpenHomeAsync(viewModel), "Prices");
        await WaitForAsync<TextCompareViewModel>(viewModel);
        var again = (TextCompareViewModel)viewModel.SelectedTab!;
        Assert.NotSame(tab, again);
        Assert.Equal((true, true, true, "1 difference"), (again.IsSaved, again.Session!.IsTidied, again.IgnoresOrder, again.SummaryText));
        again.TidiesUp = false;
        await WpfFixture.WaitUntilAsync(() => tab.Session!.IsTidied && again is { IsBusy: false, Session.IsTidied: false });
        Assert.False(again.IsSaved);
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task PicturesAndMergesCanBeSavedToo() => ShowAsync(async (window, viewModel) =>
    {
        foreach (byte value in new byte[] { 100, 110 })
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(8, 8, 96, 96, PixelFormats.Gray8, null, Enumerable.Repeat(value, 64).ToArray(), 8)));
            using var file = File.Create(Path.Combine(Folder, $"{value}.png"));
            encoder.Save(file);
        }

        viewModel.Open(Path.Combine(Folder, "100.png"), Path.Combine(Folder, "110.png"));
        await WaitForAsync<ImageCompareViewModel>(viewModel);
        var picture = (ImageCompareViewModel)viewModel.SelectedTab!;
        (picture.Tolerance, picture.Layout, picture.HighlightDifferences) = (20, PictureLayout.Slider, false);
        AnswerWith("Logo");
        picture.SaveComparisonCommand.Execute(null);
        Open(await OpenHomeAsync(viewModel), "Logo");
        await WaitForAsync<ImageCompareViewModel>(viewModel);
        picture = (ImageCompareViewModel)viewModel.SelectedTab!;
        Assert.Equal((true, 20, PictureLayout.Slider, false, 0L), (picture.IsSaved, picture.Tolerance, picture.Layout, picture.HighlightDifferences, picture.Differences!.PixelCount));

        var home = await OpenHomeAsync(viewModel);
        home.ChangeKindCommand.Execute(TabKind.Merge);
        var merge = (MergeViewModel)viewModel.SelectedTab!;
        (merge.LeftPath, merge.BasePath) = (Write("mine.txt", "1\n2\n3\n"), Write("base.txt", "1\n"));
        (merge.RightPath, merge.OutputPath) = (Write("theirs.txt", "1\n"), Path.Combine(Folder, "result.txt"));
        AnswerWith("Both versions");
        merge.SaveComparisonCommand.Execute(null);
        Assert.Equal(("Both versions", true), (merge.Title, merge.IsSaved));
        merge.BasePath = "";
        Assert.Equal(("Merge: result.txt", false), (merge.Title, merge.IsSaved));
        Open(await OpenHomeAsync(viewModel), "Both versions");
        await WaitForAsync<MergeViewModel>(viewModel);
        merge = (MergeViewModel)viewModel.SelectedTab!;
        Assert.Equal((true, Path.Combine(Folder, "base.txt"), Path.Combine(Folder, "result.txt")), (merge.IsSaved, merge.BasePath, merge.OutputPath));
        Assert.EndsWith("Both versions", merge.Title);
        Assert.Empty(Dialogs.Errors);
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task TheStartPageListsSavedComparisonsFirst(string theme)
    {
        var today = DateTime.Now.Date.AddHours(12).ToUniversalTime();
        foreach (var (hours, left, right) in new[]
        {
            (9 * 24, @"C:\Design\logo.png", @"C:\Design\logo new.png"), (3 * 24, @"D:\Published\Api", @"E:\Hosted\api.example.com"),
            (24, @"C:\Reports\March.xlsx", @"C:\Reports\April.xlsx"), (1, @"D:\Published\Shop", @"E:\Hosted\shop.example.com"), (0, @"C:\Notes\todo.txt", @"D:\Backup\todo.txt"),
        })
        {
            History.Add(new HistoryEntry(nameof(TabKind.Folders), left, right) { LastUsedUtc = today.AddHours(-hours) });
        }

        Saved.Save(new SavedComparison("Release 10, only code", new HistoryEntry(nameof(TabKind.Folders), @"D:\Published\Shop", @"E:\Hosted\shop.example.com") { LastUsedUtc = today.AddDays(-30) }));
        Saved.Save(new SavedComparison("Release 9", new HistoryEntry(nameof(TabKind.Folders), @"D:\Archive\Shop 9", @"D:\Published\Shop") { LastUsedUtc = today.AddDays(-30) }));
        return ShowAsync(async (window, viewModel) =>
        {
            window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
            var home = (HomeViewModel)viewModel.SelectedTab!;
            await WpfFixture.SettleAsync();
            Assert.Equal(
                ["Saved: Release 9", "Saved: Release 10, only code", "Today: todo.txt", "Yesterday: March.xlsx ↔ April.xlsx", "In the last 7 days: Api ↔ api.example.com", "Earlier: logo.png ↔ logo new.png"],
                home.Items.Select(item => $"{item.Group}: {item.Title}"));
            Assert.Equal("todo.txt", home.Selected!.Title);
            home.Selected = home.Items[1];
            await WpfFixture.SettleAsync();
            Assert.Equal(today.AddHours(-1), home.Selected.Entry.LastUsedUtc);
            Assert.True(Find<Button>(window, button => button.Name == "RenameButton").IsVisible);
            Assert.False(Find<Button>(window, button => button.Name == "NameButton").IsVisible);
            WpfFixture.Capture(window, "home-saved-" + theme);

            // A name that is used already is refused, but another spelling of the same one is not.
            AnswerWith("release 9");
            home.RenameCommand.Execute(null);
            Assert.Single(Dialogs.Errors);
            Assert.Equal(2, Saved.Read().Count);
            AnswerWith("Release 10, ONLY code");
            var list = Find<ListBox>(window, list => list.Name == "HistoryList");
            Press(list, Key.F2);
            Assert.Equal(("Release 10, ONLY code", 6), (home.Selected.Title, home.Items.Count));

            // The name can be found too.
            home.SearchText = "only shop";
            Assert.Equal("Release 10, ONLY code", Assert.Single(home.Items).Title);
            home.SearchText = "";

            // From the recent ones to the saved ones. The suggestion is a name that is still free.
            home.Selected = home.Items.Single(item => item.Title == "todo.txt");
            Dialogs.Answer = _ => { };
            home.NameCommand.Execute(null);
            Assert.Equal(("Saved", "todo.txt", 6), (home.Selected.Group, home.Selected.Title, home.Items.Count));

            // Without the name, it is one of the recent ones again.
            Dialogs.Confirms = false;
            Press(list, Key.Delete);
            Assert.NotNull(home.Selected.Saved);
            Dialogs.Confirms = true;
            Press(list, Key.Delete);
            Assert.Equal("Today", home.Items.Single(item => item.Title == "todo.txt").Group);
            home.ClearCommand.Execute(null);
            Assert.Equal(["Release 9", "Release 10, ONLY code"], home.Items.Select(item => item.Title));
            Assert.Single(Dialogs.Errors);
        });
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task AsksForAName(string theme) => ShowAsync(async (window, _) =>
    {
        // A suggestion never takes the place of something else, and what is replaced is said.
        string[] names = ["todo.txt", "TODO.txt (2)", "Shop"];
        Assert.Equal(("todo.txt (3)", ""), (new SaveComparisonViewModel("todo.txt", names, isNew: true).Name, new SaveComparisonViewModel("todo.txt", names, isNew: true).Warning));
        var question = new SaveComparisonViewModel("Shop", names, isNew: false);
        Assert.Equal(("Shop", "", true), (question.Name, question.Warning, question.CanAccept));
        question.Name = " ";
        Assert.False(question.CanAccept);
        question.Name = "Todo.txt ";
        Assert.True(question.CanAccept);
        Assert.StartsWith("There is already a comparison", question.Warning);

        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        var dialog = new QuestionWindow { DataContext = question, Owner = window, ThemeMode = window.ThemeMode };
        dialog.Show();
        try
        {
            await WpfFixture.SettleAsync();
            WpfFixture.Capture(dialog, "ask-save-" + theme);
        }
        finally
        {
            dialog.Close();
        }
    });

    [Fact]
    public Task AFileThatCannotBeWrittenIsReported() => ShowAsync((window, viewModel) =>
    {
        Directory.CreateDirectory(Path.Combine(Folder, "settings", "saved.json"));
        var home = (HomeViewModel)viewModel.SelectedTab!;
        home.ChangeKindCommand.Execute(TabKind.Folders);
        var tab = viewModel.SelectedTab!;
        (tab.LeftPath, tab.RightPath) = (LeftRoot, RightRoot);
        AnswerWith("Shop");
        tab.SaveComparisonCommand.Execute(null);
        Assert.Single(Dialogs.Errors);
        Assert.Equal((null, "old ↔ new"), (tab.Saved, tab.Title));
        return Task.CompletedTask;
    });
}
