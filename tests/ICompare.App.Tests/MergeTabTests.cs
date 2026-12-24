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
using ICompare.Core.Integration;
using ICompare.Core.Merge;

namespace ICompare.App.Tests;

[Collection(nameof(WpfFixture))]
public sealed class MergeTabTests(WpfFixture wpf) : WindowTests(wpf)
{
    private static readonly string BaseCode = """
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

            public string Format(decimal value) => $"{value:0.00} EUR";
        }

        """.ReplaceLineEndings("\r\n");

    /// <summary>Another tax rate, and both conflicts.</summary>
    private static readonly string LeftCode = BaseCode
        .Replace("using System;", "using System;\r\nusing System.Linq;")
        .Replace("0.19m", "0.21m")
        .Replace("item.Count;", "item.Quantity;")
        .Replace("0.00} EUR", "0.00} €");

    /// <summary>Rounds the total, and both conflicts.</summary>
    private static readonly string RightCode = BaseCode
        .Replace("using System;", "using System;\r\nusing System.Linq;")
        .Replace("            sum += item.Price * item.Count;", "            // Discounts were added in version 2.\r\n            sum += item.Price * item.Count - item.Discount;")
        .Replace("return sum * (1 + taxRate);", "return Math.Round(sum * (1 + taxRate), 2);")
        .Replace("0.00} EUR", "N2} EUR");

    private string Output => Path.Combine(Folder, "PriceCalculator.cs");

    /// <summary>Opens a tab with a merge.</summary>
    private Task WithMerge(string left, string middle, string right, Func<MainWindow, MergeViewModel, MergeSurface, Task> test) =>
        ShowAsync(async (window, viewModel) =>
        {
            viewModel.SelectedTab!.ChangeKindCommand.Execute(TabKind.Merge);
            var tab = Assert.IsType<MergeViewModel>(viewModel.SelectedTab);
            tab.LeftPath = Write("PriceCalculator.mine.cs", left);
            tab.BasePath = Write("PriceCalculator.base.cs", middle);
            tab.RightPath = Write("PriceCalculator.theirs.cs", right);
            tab.OutputPath = Output;
            await tab.CompareCommand.ExecuteAsync(null);
            Assert.Empty(Dialogs.Errors);
            await WpfFixture.SettleAsync();
            await test(window, tab, Find<MergeSurface>(window));
        });

    /// <summary>The arrow that takes the version of a side, next to the first line of the current change.</summary>
    private static Point GetTakeButton(MergeViewModel tab, MergeSurface surface, CompareSide side)
    {
        int hunk = tab.Session!.Rows[tab.SelectedRow].Hunk;
        var area = surface.GetCharacterArea(side, tab.Session.Hunks[hunk].GetRange(side).Start, 0);
        double width = surface.ActualWidth / 3;
        return new Point((int)(area.X / width) * width + 14, area.Y + area.Height / 2);
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task ShowsAMerge(string theme) => WithMerge(LeftCode, BaseCode, RightCode, async (window, tab, surface) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        await WpfFixture.SettleAsync();
        surface.InvalidateVisual();
        Find<DiffMap>(window).InvalidateVisual();
        await WpfFixture.SettleAsync();

        var bitmap = WpfFixture.Capture(window, "merge-" + theme);
        Assert.True(CountColors(bitmap) > 20, "The window looks empty.");
        Assert.Equal("2 conflicts to decide, 3 changes merged automatically", tab.SummaryText);
        Assert.Equal("Result: conflict 1 of 2. Take a version from above, or type here", tab.ResultCaption);
        Assert.Equal("Merge: PriceCalculator.cs", tab.Title);
        Assert.False(tab.HasUnsavedChanges);
    });

    [Fact]
    public Task DecidesConflictsAndSaves() => WithMerge(LeftCode, BaseCode, RightCode, async (window, tab, surface) =>
    {
        // The first conflict: take what the right side has, then change it.
        Assert.False(surface.Press(GetTakeButton(tab, surface, CompareSide.Right), 1, false));
        Assert.Equal(MergeChoice.Right, tab.Session!.Hunks[tab.Session.Rows[tab.SelectedRow].Hunk].Choice);
        Assert.Equal("1 of 2 conflicts left to decide, 3 changes merged automatically", tab.SummaryText);
        Assert.EndsWith("right version taken", tab.ResultCaption);
        int line = Enumerable.Range(0, tab.Session.Result.LineCount).First(i => tab.Session.Result.GetLineText(i).Contains("item.Discount"));
        int column = tab.Session.Result.GetLineText(line).IndexOf("Count", StringComparison.Ordinal);
        surface.Press(At(surface, CompareSide.Result, line, column + 2), 2, false);
        Assert.Equal("Count", tab.Editor!.GetSelectedText());
        foreach (char letter in "Quantity") Type(surface, letter.ToString());
        Assert.EndsWith("edited here", tab.ResultCaption);
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "merge-edited");

        // The second one with a command.
        tab.NextCommand.Execute(null);
        Assert.StartsWith("Result: conflict 2 of 2.", tab.ResultCaption);
        tab.CopyToLeftCommand.Execute(null);
        Assert.StartsWith("All 2 conflicts are decided", tab.SummaryText);
        Assert.StartsWith("•", tab.Title);

        // Now the same commands go through all changes.
        Assert.False(tab.NextCommand.CanExecute(null));
        tab.PreviousCommand.Execute(null);
        Assert.Equal("Result: changed on the right, merged automatically", tab.ResultCaption);

        Assert.True(await SaveAsync(tab));
        Assert.True(tab.IsMerged(Output));
        Assert.False(tab.HasUnsavedChanges);
        Assert.Equal(
            RightCode.Replace("0.19m", "0.21m").Replace("item.Count", "item.Quantity").Replace("N2} EUR", "0.00} €"), File.ReadAllText(Output));
        Assert.Empty(Dialogs.Questions);
        Assert.Empty(Dialogs.Errors);
    });

    /// <summary>Returns true if the tab is saved now.</summary>
    private static async Task<bool> SaveAsync(MergeViewModel tab)
    {
        await tab.SaveCommand.ExecuteAsync(null);
        return !tab.HasUnsavedChanges;
    }

    [Fact]
    public Task TellsGitWhetherTheMergeIsFinished() => ShowAsync(async (_, viewModel) =>
    {
        string left = Write("f_LOCAL_1.txt", "1\r\nleft\r\n"), middle = Write("f_BASE_1.txt", "1\r\n2\r\n"), right = Write("f_REMOTE_1.txt", "1\r\nright\r\n");
        string merged = Write("f.txt", "Git's own attempt, with markers");
        Assert.True(viewModel.IsFinished);
        viewModel.Start(StartRequest.Parse(["--merge", left, middle, right, merged]));
        var tab = Assert.IsType<MergeViewModel>(Assert.Single(viewModel.Tabs));
        await WpfFixture.WaitUntilAsync(() => tab is { HasSession: true, IsBusy: false });
        Assert.Equal(("Merge: f.txt", "1 conflict to decide"), (tab.Title, tab.SummaryText));

        // Nothing was done yet, so there is nothing to ask when the window is closed, but Git has to know.
        Assert.True(await tab.ConfirmCloseAsync());
        Assert.False(viewModel.IsFinished);

        await tab.SaveCommand.ExecuteAsync(null);
        Assert.Contains("markers", Assert.Single(Dialogs.Questions));
        Assert.False(viewModel.IsFinished);

        // A copy somewhere else does not help Git.
        tab.TakeRightCommand.Execute(null);
        tab.OutputPath = Path.Combine(Folder, "copy.txt");
        await tab.SaveCommand.ExecuteAsync(null);
        Assert.False(viewModel.IsFinished);

        tab.OutputPath = merged;
        await tab.SaveCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsFinished);
        Assert.Equal("1\r\nright\r\n", File.ReadAllText(merged));
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task AsksBeforeSavingOpenConflicts() => WithMerge(LeftCode, BaseCode, RightCode, async (_, tab, _) =>
    {
        Dialogs.Confirms = false;
        await tab.SaveCommand.ExecuteAsync(null);
        Assert.Contains("conflict markers", Assert.Single(Dialogs.Questions));
        Assert.False(File.Exists(Output));

        Dialogs.Confirms = true;
        await tab.SaveCommand.ExecuteAsync(null);
        Assert.False(tab.IsMerged(Output));
        Assert.Contains("<<<<<<< PriceCalculator.mine.cs\r\n", File.ReadAllText(Output));

        tab.TakeRightForOpenCommand.Execute(null);
        Assert.True(tab.HasUnsavedChanges);
        Assert.False(tab.TakeRightForOpenCommand.CanExecute(null));
        await tab.SaveCommand.ExecuteAsync(null);
        Assert.True(tab.IsMerged(Output));
        Assert.Equal(RightCode.Replace("0.19m", "0.21m"), File.ReadAllText(Output));
    });

    [Fact]
    public Task AsksWhereToSave() => WithMerge("1\r\n2\r\nleft\r\n", "1\r\n2\r\n3\r\n", "right\r\n2\r\n3\r\n", async (_, tab, _) =>
    {
        // A merge that needs no decision still has to be saved.
        Assert.Equal("No conflicts, 2 changes merged automatically", tab.SummaryText);
        Assert.True(tab.HasUnsavedChanges);
        Dialogs.SaveChoice = SaveChoice.Cancel;
        Assert.False(await tab.ConfirmCloseAsync());

        tab.OutputPath = "";
        await tab.SaveCommand.ExecuteAsync(null);
        Assert.Equal("", tab.OutputPath);
        Assert.False(tab.IsMerged(Output));

        // An existing file is only replaced if the user agrees.
        Dialogs.Questions.Clear();
        Dialogs.SaveFile = Write("other.txt", "old");
        Dialogs.Confirms = false;
        await tab.SaveCommand.ExecuteAsync(null);
        Assert.Contains("Replace", Assert.Single(Dialogs.Questions));
        Assert.Equal("old", File.ReadAllText(Dialogs.SaveFile));

        Dialogs.Confirms = true;
        await tab.SaveCommand.ExecuteAsync(null);
        Assert.Equal("right\r\n2\r\nleft\r\n", File.ReadAllText(Dialogs.SaveFile));
        Assert.Equal((Dialogs.SaveFile, true, false), (tab.OutputPath, tab.IsMerged(Dialogs.SaveFile), tab.HasUnsavedChanges));
        Assert.True(await tab.ConfirmCloseAsync());
    });

    [Fact]
    public Task OnlyTheResultCanBeEdited() => WithMerge("a\r\nleft\r\n", "a\r\nb\r\n", "a\r\nright\r\n", async (window, tab, surface) =>
    {
        foreach (var side in new[] { CompareSide.Left, CompareSide.Base, CompareSide.Right })
        {
            surface.Press(At(surface, side, 0, 0), 1, false);
            Assert.Equal(side, tab.Editor!.Side);
            Type(surface, "x");
            Assert.Contains("Only the result", tab.Notice);
        }

        // Text can be copied from anywhere.
        surface.Press(At(surface, CompareSide.Left, 1, 1), 2, false);
        ApplicationCommands.Copy.Execute(null, surface);
        Assert.Equal("left", Dialogs.Clipboard);
        surface.Press(At(surface, CompareSide.Result, 1, 0), 3, false);
        ApplicationCommands.Paste.Execute(null, surface);
        Assert.Equal("left", tab.Session!.Result.GetLineText(1)[..4]);
        Assert.Equal(0, tab.Session.OpenCount);
        while (tab.UndoCommand.CanExecute(null)) tab.UndoCommand.Execute(null);
        Assert.Equal(1, tab.Session.OpenCount);
        await WpfFixture.SettleAsync();
    });

    [Fact]
    public Task TheBarChangesTheSizeOfTheResult()
    {
        string text = string.Concat(Enumerable.Range(0, 1000).Select(i => $"line {i}\r\n"));
        return WithMerge(text.Replace("line 500\r", "left\r"), text, text.Replace("line 500\r", "right\r"), async (window, tab, surface) =>
        {
            double rows = surface.ViewportRows;
            Assert.InRange(tab.SelectedRow, surface.TopRow, surface.TopRow + rows - 1);
            var area = surface.GetCharacterArea(CompareSide.Result, 500, 0);
            var bar = new Point(surface.ActualWidth / 2, surface.ActualHeight / 2);
            Assert.True(surface.Press(bar, 1, false));
            surface.DragTo(new Point(bar.X, bar.Y + 5 * area.Height));
            surface.ReleaseMouseCapture();
            Assert.Equal(rows - 5, surface.ViewportRows, 1.0);
            Assert.True(surface.GetCharacterArea(CompareSide.Result, 500, 0).Y > area.Y);

            // Both parts stay large enough to use, and all rows can still be reached.
            surface.DragTo(new Point(bar.X, 100_000));
            Assert.InRange(surface.ViewportRows, 3, 4);
            tab.Editor!.MoveToDocumentEnd(false);
            await WpfFixture.SettleAsync();
            Assert.InRange(tab.SelectedRow, surface.TopRow, surface.TopRow + surface.ViewportRows - 1);
            WpfFixture.Capture(window, "merge-bar");
        });
    }

    [Fact]
    public Task FillsTheWindowAfterAChangeOfSize() => WithMerge(LeftCode, BaseCode, RightCode, async (window, _, surface) =>
    {
        // Without a blinking cursor, drawing the same thing twice gives the same picture.
        Keyboard.ClearFocus();
        await ResizeAsync(window, UsualSize.Width + 90, UsualSize.Height + 150);
        var resized = GetPixels(surface);
        surface.InvalidateVisual();
        await WpfFixture.SettleAsync();
        Assert.True(resized.AsSpan().SequenceEqual(GetPixels(surface)), "The panes were drawn for the size before.");
    });

    private static byte[] GetPixels(FrameworkElement element)
    {
        var bitmap = new RenderTargetBitmap((int)element.ActualWidth, (int)element.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        return pixels;
    }

    [Fact]
    public Task FindsTextInAllFiles() => WithMerge(LeftCode, BaseCode, RightCode, async (window, tab, _) =>
    {
        tab.Search.OpenCommand.Execute(null);
        tab.Search.Text = "Discount";
        await WpfFixture.WaitUntilAsync(() => tab.Search.Matches is not null);
        Assert.Equal("0 in the result, 0 in the base, 0 on the left, 1 of 2 on the right", tab.Search.Status);
        Press(Find<TextBox>(window, box => box.Name == "FindBox"), Key.Escape);
        Assert.False(tab.Search.IsOpen);
    });

    [Fact]
    public Task ReplacesTextInTheResult() => WithMerge(LeftCode, BaseCode, RightCode, async (window, tab, _) =>
    {
        // Whatever pane has the cursor, only the result can change. The conflicts stay open.
        int open = tab.Session!.OpenCount;
        tab.Editor!.SetCaret(CompareSide.Left, 0, 0, extend: false);
        tab.Search.OpenReplaceCommand.Execute(null);
        tab.Search.Text = "item";
        tab.Search.Replacement = "line";
        Assert.Equal("Replace all in the result", tab.Search.ReplaceAllText);
        await tab.Search.ReplaceAllCommand.ExecuteAsync(null);
        Assert.Equal("2 replaced in the result, 2 left alone in open conflicts or very long lines", tab.Notice);
        Assert.Equal(open, tab.Session.OpenCount);
        await WpfFixture.WaitUntilAsync(() => tab.Search.Status.StartsWith("2 in the result"));
        WpfFixture.Capture(window, "merge-replace");
        tab.UndoCommand.Execute(null);
        Assert.False(tab.Session.IsModified);
    });

    [Fact]
    public Task ShowsOnlyChanges()
    {
        string text = string.Concat(Enumerable.Range(0, 1000).Select(i => $"line {i}\r\n"));
        return WithMerge(
            text.Replace("line 500\r", "left\r").Replace("line 20\r", "changed\r"), text, text.Replace("line 500\r", "right\r"), async (window, tab, _) =>
            {
                tab.ShowOnlyDifferences = true;
                Assert.Equal(2 * 7 + 3, tab.Session!.Rows.RowCount);
                Assert.Equal(1, tab.Session.Rows[tab.SelectedRow].Hunk);
                tab.PreviousChangeCommand.Execute(null);
                Assert.Equal(0, tab.Session.Rows[tab.SelectedRow].Hunk);
                await WpfFixture.SettleAsync();
                WpfFixture.Capture(window, "merge-only-changes");
            });
    }

    [Fact]
    public Task StartsOnTheStartPage() => ShowAsync(async (window, viewModel) =>
    {
        viewModel.SelectedTab!.ChangeKindCommand.Execute(TabKind.Merge);
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "start-merge");
        var tab = Assert.IsType<MergeViewModel>(viewModel.SelectedTab);
        Assert.False(tab.CompareCommand.CanExecute(null));

        // Three files at once are left, base and right. Single ones go to the box they were dropped on.
        string left = Write("left.txt", "1\r\n"), middle = Write("base.txt", "0\r\n"), right = Write("right.txt", "2\r\n");
        tab.Drop([left, middle, right], 0);
        Assert.Equal((left, middle, right), (tab.LeftPath, tab.BasePath, tab.RightPath));
        tab.Drop([right], 0.5);
        Assert.Equal(right, tab.BasePath);

        // A base is not needed, and pictures and the like cannot be merged.
        tab.BasePath = "";
        await tab.CompareCommand.ExecuteAsync(null);
        Assert.Equal("1 conflict to decide", tab.SummaryText);
        File.WriteAllBytes(tab.RightPath, [0, 1, 2, 0, 0]);
        await tab.CompareCommand.ExecuteAsync(null);
        Assert.Contains("not a text file", Assert.Single(Dialogs.Errors));

        // Folders and files opened from elsewhere get their own tab.
        viewModel.AddTabCommand.Execute(null);
        viewModel.SelectedTab.ChangeKindCommand.Execute(TabKind.Merge);
        viewModel.Open(left, middle);
        Assert.Equal((TabKind.Text, 3), (viewModel.SelectedTab.Kind, viewModel.Tabs.Count));
        await WpfFixture.WaitUntilAsync(() => !viewModel.SelectedTab.IsBusy);
    });
}
