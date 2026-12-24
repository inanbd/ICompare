using System.IO;
using System.Text;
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
using ICompare.Core.Editing;

namespace ICompare.App.Tests;

[Collection(nameof(WpfFixture))]
public sealed class MainWindowTests(WpfFixture wpf) : WindowTests(wpf)
{
    private const string LeftCode = """
        using System;

        namespace Shop;

        /// <summary>Calculates the price of an order.</summary>
        public class PriceCalculator
        {
            private readonly decimal taxRate = 0.19m;

            public decimal GetTotal(Order order)
            {
                decimal sum = 0;
                foreach (var item in order.Items)
                {
                    sum += item.Price * item.Count;
                }

                return sum * (1 + taxRate);
            }

            [Obsolete]
            public decimal GetOldTotal(Order order)
            {
                return order.Items.Sum(i => i.Price);
            }

            public string Format(decimal value) => $"{value:0.00} EUR";
        }
        """;

    private const string RightCode = """
        using System;
        using System.Linq;

        namespace Shop;

        /// <summary>Calculates the price of an order.</summary>
        public class PriceCalculator
        {
            private readonly decimal taxRate = 0.21m;

            public decimal GetTotal(Order order)
            {
                decimal sum = 0;
                foreach (var item in order.Items)
                {
                    // Discounts were added in version 2.
                    sum += item.Price * item.Quantity - item.Discount;
                }

                return Math.Round(sum * (1 + taxRate), 2);
            }

            public string Format(decimal value) => $"{value:0.00} EUR";
        }
        """;

    /// <summary>Opens the main window, optionally with a comparison, and closes it after the test.</summary>
    private Task WithWindow(string? left, string? right, Func<MainWindow, TextCompareViewModel, Task> test) => ShowAsync(async (window, viewModel) =>
    {
        if (left is null || right is null)
        {
            viewModel.SelectedTab!.ChangeKindCommand.Execute(TabKind.Text);
            await WpfFixture.SettleAsync();
        }
        else
        {
            viewModel.Open(Write("PriceCalculator.old.cs", left), Write("PriceCalculator.cs", right));
            await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is { HasSession: true, IsBusy: false });
        }

        await test(window, (TextCompareViewModel)viewModel.SelectedTab!);
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task ShowsADiff(string theme) => WithWindow(LeftCode, RightCode, async (window, tab) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        await WpfFixture.SettleAsync();
        Find<DiffSurface>(window).InvalidateVisual();
        Find<DiffMap>(window).InvalidateVisual();
        await WpfFixture.SettleAsync();

        var bitmap = WpfFixture.Capture(window, "diff-" + theme);
        Assert.True(CountColors(bitmap) > 20, "The window looks empty.");
        Assert.StartsWith("5 differences", tab.SummaryText);
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task ShowsWhatToDoInAnEmptyTab() => WithWindow(null, null, (window, tab) =>
    {
        WpfFixture.Capture(window, "start");
        Assert.False(tab.CompareCommand.CanExecute(null));
        tab.ChangeKindCommand.Execute(TabKind.Home);
        Assert.IsType<HomeViewModel>(((MainViewModel)window.DataContext).SelectedTab);
        return Task.CompletedTask;
    });

    [Fact]
    public Task CopiesDifferencesAndSaves() => WithWindow(LeftCode, RightCode, async (window, tab) =>
    {
        Assert.Equal(0, tab.Session!.Rows[tab.SelectedRow].Hunk);
        tab.CopyToRightCommand.Execute(null);
        Assert.True(tab.IsRightModified);
        Assert.StartsWith("•", tab.Title);
        Assert.Equal(0, tab.Session.Rows[tab.SelectedRow].Hunk);
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "edited");

        await tab.UndoCommand.ExecuteAsync(null);
        Assert.False(tab.HasUnsavedChanges);
        tab.CopyAllToRightCommand.Execute(null);
        await tab.SaveCommand.ExecuteAsync(null);
        Assert.False(tab.HasUnsavedChanges);
        Assert.Equal(File.ReadAllText(tab.LeftPath), File.ReadAllText(tab.RightPath));
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task NavigationScrollsBothWays()
    {
        string left = string.Concat(Enumerable.Range(0, 100_000).Select(i => $"line {i}\r\n"));
        return WithWindow(left, left.Replace("line 50\r", "line fifty\r").Replace("line 90000\r", ""), async (window, tab) =>
        {
            var surface = Find<DiffSurface>(window);
            Assert.Equal(50, tab.SelectedRow);
            Assert.InRange(tab.SelectedRow, surface.TopRow + 1, surface.TopRow + surface.ViewportRows - 2);
            tab.NextCommand.Execute(null);
            await WpfFixture.SettleAsync();
            Assert.Equal(90_000, tab.SelectedRow);
            Assert.InRange(tab.SelectedRow, surface.TopRow, surface.TopRow + surface.ViewportRows - 1);
            Assert.False(tab.NextCommand.CanExecute(null));

            tab.PreviousCommand.Execute(null);
            await WpfFixture.SettleAsync();
            Assert.Equal(50, tab.SelectedRow);
            Assert.InRange(tab.SelectedRow, surface.TopRow, surface.TopRow + surface.ViewportRows - 1);
        });
    }

    [Fact]
    public Task ChangingOptionsComparesAgain() => WithWindow("Alpha\r\nbeta \r\n", "alpha\r\nbeta\r\n", async (_, tab) =>
    {
        Assert.Equal("1 difference", tab.SummaryText);
        tab.IgnoreCase = true;
        tab.Whitespace = WhitespaceMode.IgnoreTrailing;
        await WpfFixture.WaitUntilAsync(() => !tab.IsBusy && tab.Session!.Diff.Hunks.IsEmpty);
        Assert.StartsWith("Only ignored differences", tab.SummaryText);
    });

    [Fact]
    public Task OffersUtf8WhenTheEncodingLacksACharacter() => WithWindow("é 漢\r\n", "x\r\n", async (_, tab) =>
    {
        File.WriteAllBytes(tab.RightPath, Encoding.Latin1.GetBytes("caf\u00E9\r\n"));
        await tab.CompareCommand.ExecuteAsync(null);
        Assert.StartsWith("Windows-1252", tab.RightFormat);
        tab.CopyAllToRightCommand.Execute(null);

        Dialogs.Confirms = false;
        await tab.SaveCommand.ExecuteAsync(null);
        Assert.True(tab.IsRightModified);

        Dialogs.Confirms = true;
        await tab.SaveCommand.ExecuteAsync(null);
        Assert.False(tab.IsRightModified);
        Assert.StartsWith("UTF-8", tab.RightFormat);
        Assert.Equal("é 漢\r\n", File.ReadAllText(tab.RightPath));
    });

    [Fact]
    public Task TypesInTheText() => WithWindow("one\r\ntwo\r\n", "one\r\n2\r\n", async (window, tab) =>
    {
        var surface = Find<DiffSurface>(window);
        Assert.True(surface.Press(At(surface, CompareSide.Right, 1, 0), 1, false));
        Assert.Equal((CompareSide.Right, new TextPosition(1, 0)), (tab.Editor!.Side, tab.Editor.Selection.Caret));

        Press(surface, Key.Delete);
        foreach (string text in new[] { "t", "w", "o" }) Type(surface, text);
        Assert.Equal("two", tab.Session!.Right.GetLineText(1));
        Assert.Equal("No differences left", tab.SummaryText);
        Assert.True(tab.IsRightModified);

        Press(surface, Key.Enter);
        Press(surface, Key.Tab);
        Type(surface, "ü");
        Assert.Equal("    ü", tab.Session.Right.GetLineText(2));
        Assert.Equal("1 difference", tab.SummaryText);
        Press(surface, Key.Back);
        Press(surface, Key.Home);
        Type(surface, "\u0001");
        Assert.Equal("    ", tab.Session.Right.GetLineText(2));

        await WpfFixture.WaitUntilAsync(() => !tab.Session.IsApproximate);
        while (tab.UndoCommand.CanExecute(null)) await tab.UndoCommand.ExecuteAsync(null);
        Assert.False(tab.HasUnsavedChanges);
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task SelectsWithTheMouse() => WithWindow("\tint x = 10;\r\n漢字 and text\r\n", "other\r\n", async (window, tab) =>
    {
        var surface = Find<DiffSurface>(window);
        foreach (var (line, index) in new[] { (0, 1), (0, 5), (1, 0), (1, 1), (1, 2), (1, 6) })
        {
            surface.Press(At(surface, CompareSide.Left, line, index), 1, false);
            Assert.Equal(new TextPosition(line, index), tab.Editor!.Selection.Caret);
        }

        surface.Press(At(surface, CompareSide.Left, 1, 4), 2, false);
        Assert.Equal("and", tab.Editor!.GetSelectedText());
        surface.Press(At(surface, CompareSide.Left, 0, 1), 1, false);
        surface.DragTo(At(surface, CompareSide.Left, 1, 2));
        ApplicationCommands.Copy.Execute(null, surface);
        Assert.Equal("int x = 10;\r\n漢字", Dialogs.Clipboard);
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "selection");

        surface.ContextMenu.PlacementTarget = surface;
        surface.ContextMenu.IsOpen = true;
        await WpfFixture.SettleAsync();
        var cut = Assert.IsType<MenuItem>(surface.ContextMenu.Items[0]);
        Assert.Same(surface, cut.CommandTarget);
        surface.ContextMenu.IsOpen = false;

        ApplicationCommands.Cut.Execute(null, surface);
        Assert.Equal("\t and text", tab.Session!.Left.GetLineText(0));
        ApplicationCommands.SelectAll.Execute(null, surface);
        ApplicationCommands.Paste.Execute(null, surface);
        Assert.Equal((2, "漢字"), (tab.Session.Left.LineCount, tab.Session.Left.GetLineText(1)));
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task FindsText() => WithWindow(LeftCode, RightCode, async (window, tab) =>
    {
        var findBox = Find<TextBox>(window, box => box.Name == "FindBox");
        tab.Editor!.SetCaret(CompareSide.Left, 0, 0, extend: false);
        tab.Search.OpenCommand.Execute(null);
        Assert.Same(findBox, FocusManager.GetFocusedElement(window));

        findBox.Text = "sum";
        await WpfFixture.WaitUntilAsync(() => tab.Search.Matches is not null);
        Assert.Equal("1 of 6 on the left, 5 on the right", tab.Search.Status);
        Assert.Equal("sum", tab.Editor.GetSelectedText());
        Press(findBox, Key.Enter);
        Assert.StartsWith("2 of 6", tab.Search.Status);
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "search");

        await tab.Search.FindPreviousCommand.ExecuteAsync(null);
        await tab.Search.FindPreviousCommand.ExecuteAsync(null);
        Assert.StartsWith("6 of 6", tab.Search.Status);
        Assert.Contains("continued", tab.Notice);

        // Text that only the other side has.
        tab.Search.Text = "Quantity";
        await WpfFixture.WaitUntilAsync(() => tab.Editor.Side == CompareSide.Right);
        Assert.Equal("0 on the left, 1 of 1 on the right", tab.Search.Status);

        // The matches follow edits.
        tab.Editor.Paste("Amount");
        await WpfFixture.WaitUntilAsync(() => tab.Search.Status == "No matches");

        tab.Search.IsRegex = true;
        tab.Search.Text = "(";
        await WpfFixture.WaitUntilAsync(() => tab.Search.Status.Contains("not a valid"));
        Press(findBox, Key.Escape);
        Assert.False(tab.Search.IsOpen);
        Assert.Same(Find<DiffSurface>(window), FocusManager.GetFocusedElement(window));
    });

    [Fact]
    public Task ReplacesText() => WithWindow(LeftCode, RightCode, async (window, tab) =>
    {
        tab.Editor!.SetCaret(CompareSide.Left, 0, 0, extend: false);
        tab.Search.OpenReplaceCommand.Execute(null);
        await WpfFixture.SettleAsync();
        Assert.Same(Find<TextBox>(window, box => box.Name == "FindBox"), FocusManager.GetFocusedElement(window));
        var replaceBox = Find<TextBox>(window, box => box.Name == "ReplaceBox");
        tab.Search.MatchCase = tab.Search.WholeWord = true;
        tab.Search.Text = "sum";
        replaceBox.Text = "total";
        await WpfFixture.WaitUntilAsync(() => tab.Search.Status == "1 of 3 on the left, 3 on the right");

        // Enter replaces one and goes to the next.
        Press(replaceBox, Key.Enter);
        await WpfFixture.WaitUntilAsync(() => tab.Search.Status == "1 of 2 on the left, 3 on the right");
        Assert.Equal("        decimal total = 0;", tab.Session!.Left.GetLineText(11));
        Assert.Equal(("sum", 14), (tab.Editor.GetSelectedText(), tab.Editor.Selection.Caret.Line));
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "replace");

        Assert.Equal("Replace all on the left", tab.Search.ReplaceAllText);
        await tab.Search.ReplaceAllCommand.ExecuteAsync(null);
        Assert.Equal("2 replaced on the left", tab.Notice);
        Assert.Equal("        return total * (1 + taxRate);", tab.Session.Left.GetLineText(17));
        await WpfFixture.WaitUntilAsync(() => tab.Search.Status == "0 on the left, 3 on the right");

        // One undo for all, and one for the first.
        await tab.UndoCommand.ExecuteAsync(null);
        Assert.Equal("        return sum * (1 + taxRate);", tab.Session.Left.GetLineText(17));
        Assert.Equal("        decimal total = 0;", tab.Session.Left.GetLineText(11));
        await tab.UndoCommand.ExecuteAsync(null);
        Assert.False(tab.IsLeftModified);

        // The button follows the cursor.
        tab.Editor.SetCaret(CompareSide.Right, 0, 0, extend: false);
        Assert.Equal("Replace all on the right", tab.Search.ReplaceAllText);
        tab.Search.IsRegex = true;
        tab.Search.Text = "(";
        await tab.Search.ReplaceAllCommand.ExecuteAsync(null);
        Assert.Equal("This is not a valid regular expression", tab.Notice);
        Assert.False(tab.IsRightModified);
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task GoesToALine() => WithWindow(LeftCode, RightCode, async (window, tab) =>
    {
        tab.ShowOnlyDifferences = true;
        tab.Editor!.SetCaret(CompareSide.Right, 1, 0, extend: false);
        Dialogs.Answer = question => Assert.IsType<LineViewModel>(question).Text = "14";
        tab.GoToCommand.Execute(null);
        Assert.Equal("The right file has 24 lines.", Dialogs.Questions[^1]);
        Assert.Equal(new TextSelection(CompareSide.Right, new TextPosition(13, 0)), tab.Editor.Selection);

        // Too far is the last line, and something else than a number is no answer.
        Dialogs.Answer = question => ((LineViewModel)question).Text = "1000";
        tab.GoToCommand.Execute(null);
        Assert.Equal(23, tab.Editor.Selection.Caret.Line);
        Dialogs.Answer = question => ((LineViewModel)question).Text = "x";
        tab.GoToCommand.Execute(null);
        Assert.Equal(23, tab.Editor.Selection.Caret.Line);

        // The box starts with the current line, selected so that typing replaces it.
        var ask = new QuestionWindow { DataContext = new LineViewModel("The right file has 24 lines.", 7), Owner = window };
        ask.Show();
        await WpfFixture.SettleAsync();
        Assert.Equal("7", Find<TextBox>(ask).SelectedText);
        WpfFixture.Capture(ask, "go-to-line");
        ask.Close();
    });

    [Fact]
    public Task ShowsOnlyDifferences()
    {
        string left = string.Concat(Enumerable.Range(0, 5000).Select(i => $"line {i}\r\n"));
        string right = left.Replace("line 50\r", "line fifty\r").Replace("line 60\r\n", "").Replace("line 4000\r", "line 4000 and more\r");
        return WithWindow(left, right, async (window, tab) =>
        {
            var surface = Find<DiffSurface>(window);
            tab.ShowOnlyDifferences = true;

            // Three differences with three lines around each, and four rows for what is hidden.
            Assert.Equal(3 * 7 + 4, tab.Session!.Rows.RowCount);
            tab.NextCommand.Execute(null);
            Assert.Equal(1, tab.Session.Rows[tab.SelectedRow].Hunk);
            await WpfFixture.SettleAsync();
            WpfFixture.Capture(window, "only-differences");

            // The same differences are found again with F5, and the view stays the same.
            long row = tab.SelectedRow;
            await tab.CompareCommand.ExecuteAsync(null);
            Assert.Equal((25, row), (tab.Session.Rows.RowCount, tab.SelectedRow));

            // Typing next to hidden lines is refused with an explanation.
            surface.Press(At(surface, CompareSide.Left, 47, 0), 1, false);
            Press(surface, Key.Back);
            Assert.Contains("hidden", tab.Notice);
            Assert.False(tab.HasUnsavedChanges);

            var area = surface.GetCharacterArea(CompareSide.Left, 47, 0);
            surface.Press(new Point(area.X, area.Y - area.Height / 2), 2, false);
            Assert.False(tab.ShowOnlyDifferences);
            Assert.Equal(0, tab.SelectedRow);
        });
    }

    [Fact]
    public Task ABackgroundComparisonDoesNotMoveTheView()
    {
        string text = string.Concat(Enumerable.Range(0, 5000).Select(i => $"line {i % 7}\r\n"));
        return WithWindow(text, text, async (window, tab) =>
        {
            var surface = Find<DiffSurface>(window);
            tab.Editor!.GoToRow(100);
            await WpfFixture.SettleAsync();
            Assert.InRange(100, surface.TopRow, surface.TopRow + surface.ViewportRows);
            tab.Editor.Paste("line 0\nline 1\n");
            surface.TopRow = 3000;
            string shown = tab.Session!.Left.GetLineText(tab.Session.Rows[3000].LeftLine);
            await WpfFixture.WaitUntilAsync(() => !tab.Session.IsApproximate);
            Assert.InRange(surface.TopRow, 2990, 3010);
            Assert.Equal(shown, tab.Session.Left.GetLineText(tab.Session.Rows[(long)surface.TopRow].LeftLine));
        });
    }

    [Fact]
    public Task ReportsMissingFiles() => WithWindow(null, null, async (_, tab) =>
    {
        tab.LeftPath = Path.Combine(Folder, "missing.txt");
        tab.RightPath = $"\"{Write("there.txt", "text")}\"";
        await tab.CompareCommand.ExecuteAsync(null);
        Assert.False(tab.HasSession);
        Assert.Contains("missing.txt", Assert.Single(Dialogs.Errors));
    });

    [Fact]
    public Task KeepsATabOpenWhenClosingIsCancelled() => WithWindow("1\n", "2\n", async (window, tab) =>
    {
        var viewModel = (MainViewModel)window.DataContext;
        tab.CopyAllToRightCommand.Execute(null);

        Dialogs.SaveChoice = SaveChoice.Cancel;
        await viewModel.CloseTabCommand.ExecuteAsync(null);
        Assert.Contains(tab, viewModel.Tabs);

        Dialogs.SaveChoice = SaveChoice.Save;
        await viewModel.CloseTabCommand.ExecuteAsync(null);
        Assert.DoesNotContain(tab, viewModel.Tabs);
        Assert.Equal("1\n", File.ReadAllText(tab.RightPath));
    });
}
