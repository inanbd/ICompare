using System.IO;
using System.Windows;
using System.Windows.Controls;
using ICompare.App.Controls;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core;
using ICompare.Core.Editing;

namespace ICompare.App.Tests;

/// <summary>Comparing JSON, XML, CSS and HTML files without their layout.</summary>
[Collection(nameof(WpfFixture))]
public sealed class TidyTests(WpfFixture wpf) : WindowTests(wpf)
{
    private const string Small =
        """{"name":"Corner shop","open":true,"products":[{"id":1,"title":"Apples","price":2.5},{"id":2,"title":"Pears","price":3}],"delivery":{"days":["Monday","Friday"],"free":30}}""";

    private const string Large = """
        {
            "name": "Corner shop",
            "open": true,
            "products": [
                { "id": 1, "title": "Apples", "price": 2.5 },
                { "id": 2, "title": "Pears", "price": 3.2 }
            ],
            "delivery": {
                "free": 30,
                "days": [ "Monday", "Friday" ]
            }
        }
        """;

    private async Task<TextCompareViewModel> CompareAsync(MainViewModel viewModel, string left = Small, string right = Large, string name = "shop.json")
    {
        viewModel.Open(Write(@"old\" + name, left), Write(@"new\" + name, right));
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is { HasSession: true, IsBusy: false });
        await WpfFixture.SettleAsync();
        Assert.Empty(Dialogs.Errors);
        return Assert.IsType<TextCompareViewModel>(viewModel.SelectedTab);
    }

    private static CheckBox FindBox(DependencyObject window, string name) => Find<CheckBox>(window, box => box.Name == name);

    private static async Task TidyAsync(TextCompareViewModel tab, bool tidiesUp = true)
    {
        tab.TidiesUp = tidiesUp;
        await WpfFixture.WaitUntilAsync(() => !tab.IsBusy && tab.Session!.IsTidied == tidiesUp);
        await WpfFixture.SettleAsync();
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task ShowsOnlyWhatIsReallyDifferent(string theme) => ShowAsync(async (window, viewModel) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        var tab = await CompareAsync(viewModel);
        Assert.Equal("1 difference", tab.SummaryText);
        Assert.Equal(1, tab.Session!.Left.LineCount);
        Assert.True(FindBox(window, "TidyBox").IsVisible);
        Assert.False(FindBox(window, "OrderBox").IsVisible);
        WpfFixture.Capture(window, "tidy-before-" + theme);

        FindBox(window, "TidyBox").IsChecked = true;
        await WpfFixture.WaitUntilAsync(() => !tab.IsBusy && tab.Session!.IsTidied);
        await WpfFixture.SettleAsync();
        Assert.Equal("3 differences", tab.SummaryText); // The price, and where "free" is.
        Assert.EndsWith("  tidied up", tab.LeftFormat);
        Assert.False(tab.CopyToLeftCommand.CanExecute(null) || tab.CopyAllToRightCommand.CanExecute(null));
        Assert.True(Find<DiffSurface>(window).BreaksLines);

        FindBox(window, "OrderBox").IsChecked = true;
        await WpfFixture.WaitUntilAsync(() => !tab.IsBusy && tab.SummaryText == "1 difference");
        await WpfFixture.SettleAsync();
        tab.SelectedRow = tab.Session!.Rows.GetHunkRow(0);
        Assert.Contains("In the file: line 1, column ", tab.PositionText);
        WpfFixture.Capture(window, "tidy-" + theme);

        // The files are as they were, and so is this tab.
        await TidyAsync(tab, false);
        Assert.Equal("1 difference", tab.SummaryText);
        Assert.False(FindBox(window, "OrderBox").IsVisible || Find<DiffSurface>(window).BreaksLines);
        Assert.Equal((Small, false), (File.ReadAllText(tab.LeftPath), tab.HasUnsavedChanges));
        Assert.True(tab.CopyAllToRightCommand.CanExecute(null));
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task KeepsUnsavedChangesAndThePlace() => ShowAsync(async (_, viewModel) =>
    {
        var tab = await CompareAsync(viewModel, "a{color:red}b{margin:0}", "a {\n  color: blue;\n}\n\nb {\n  margin: 0;\n}\n", "shop.css");
        tab.Editor!.Select(CompareSide.Left, 0, 8, 3);
        tab.Editor.Type("blue");
        tab.Editor.Select(CompareSide.Right, 5, 2, 0);
        Assert.True(tab.IsLeftModified);

        await TidyAsync(tab);
        Assert.Equal("The content is the same, only the layout is different", tab.SummaryText);
        Assert.Equal((CompareSide.Right, 5), (tab.Editor!.Side, tab.Editor.Selection.Caret.Line));
        Assert.True(tab.IsLeftModified && tab.SaveCommand.CanExecute(null));

        // Typing says why nothing happens, and saving does not save this layout.
        tab.Editor.Type("x");
        Assert.StartsWith("This is not how the text looks in the file.", tab.Notice);
        await tab.SaveCommand.ExecuteAsync(null);
        Assert.Equal(("a{color:blue}b{margin:0}", false), (File.ReadAllText(tab.LeftPath), tab.HasUnsavedChanges));

        tab.Editor.Select(CompareSide.Left, 5, 0, 0);
        await TidyAsync(tab, false);
        Assert.Equal((CompareSide.Left, new TextPosition(0, 15)), (tab.Editor.Side, tab.Editor.Selection.Caret));

        // The change can still be undone.
        await tab.UndoCommand.ExecuteAsync(null);
        Assert.Equal("a{color:red}b{margin:0}", tab.Session!.Left.GetLineText(0));
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task FollowsTheFilesAndTheOptions() => ShowAsync(async (_, viewModel) =>
    {
        var tab = await CompareAsync(viewModel, """{"a":1,"b":"X"}""", """{ "a": 1, "b": "x" }""");
        await TidyAsync(tab);
        Assert.Equal("1 difference", tab.SummaryText);
        tab.IgnoreCase = true;
        await WpfFixture.WaitUntilAsync(() => !tab.IsBusy && tab.Session!.Options.IgnoreCase);
        Assert.Equal(0, tab.Session!.Diff.ImportantCount);

        // Reading the files again tidies them up again.
        File.WriteAllText(tab.LeftPath, """{"a":2,"b":"X"}""");
        await tab.CheckForExternalChangesAsync();
        Assert.True(tab.IsOutdated);
        await tab.CompareCommand.ExecuteAsync(null);
        Assert.Equal(("1 difference", true, false), (tab.SummaryText, tab.Session!.IsTidied, tab.IsOutdated));

        // The options count for the files as they are, too.
        await TidyAsync(tab, false);
        await WpfFixture.WaitUntilAsync(() => !tab.IsBusy && tab.Session!.Options.IgnoreCase);

        // Files without rules are shown as usual.
        await TidyAsync(tab);
        (tab.LeftPath, tab.RightPath) = (Write("a.cs", "a();"), Write("b.cs", "a ();"));
        await tab.CompareCommand.ExecuteAsync(null);
        Assert.Equal((false, false), (tab.Session!.IsTidied, tab.CanTidy));
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task ShowsBrokenFilesAsTheyAre() => ShowAsync(async (window, viewModel) =>
    {
        var tab = await CompareAsync(viewModel, Small, Large.Replace("\"open\": true,", "\"open\": true"));
        tab.TidiesUp = true;
        await WpfFixture.WaitUntilAsync(() => !tab.IsBusy && !tab.TidiesUp);
        Assert.StartsWith("shop.json has an error in line ", tab.Notice);
        Assert.False(tab.Session!.IsTidied);
        Assert.Equal(false, FindBox(window, "TidyBox").IsChecked);
        Assert.Empty(Dialogs.Errors);
    });
}
