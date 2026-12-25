using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ICompare.App.Controls;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core;
using ICompare.Core.Diff;
using ICompare.Core.Settings;

namespace ICompare.App.Tests;

[Collection(nameof(WpfFixture))]
public sealed class UnimportantTests(WpfFixture wpf) : WindowTests(wpf)
{
    private const string Left = """
        // Written in 2024.
        using System;

        namespace Shop;

        public class Basket
        {
            /* Prices are in cents. */
            public int Total { get; private set; }

            public void Add(int price)
            {
                Total += price; // No taxes yet
            }

            public void Clear()
            {
                Total = 0;
            }

            // The version of the format
            public string Version => "1.0";
        }
        """;

    private const string Right = """
        // Written in 2024 and 2025.
        using System;

        namespace Shop;

        public class Basket
        {
            public int Total { get; private set; }

            public void Add(int price)
            {
                ArgumentOutOfRangeException.ThrowIfNegative(price);
                Total += price; // With taxes
            }


            public void Clear()
            {
                Total = 0;
            }

            // The version of the format
            public string Version => "1.1";
        }
        """;

    private async Task<TextCompareViewModel> CompareAsync(MainViewModel viewModel, string left = Left, string right = Right, string name = "Basket.cs")
    {
        Directory.CreateDirectory(Path.Combine(Folder, "old"));
        Directory.CreateDirectory(Path.Combine(Folder, "new"));
        viewModel.Open(Write(@"old\" + name, left), Write(@"new\" + name, right));
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is { HasSession: true, IsBusy: false });
        await WpfFixture.SettleAsync();
        Assert.Empty(Dialogs.Errors);
        return Assert.IsType<TextCompareViewModel>(viewModel.SelectedTab);
    }

    /// <summary>The colour at the end of a row on the left side, where there is no text.</summary>
    private static Color GetColour(DiffSurface surface, int row)
    {
        surface.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)surface.ActualWidth, (int)surface.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(surface);
        var pixel = new byte[4];
        double x = surface.ActualWidth / 2 - 30, y = (row + 0.5) * surface.RowHeight;
        bitmap.CopyPixels(new Int32Rect((int)x, (int)y, 1, 1), pixel, 4, 0);
        return Color.FromRgb(pixel[2], pixel[1], pixel[0]);
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task ShowsUnimportantDifferencesInAPaleColour(string theme) => ShowAsync(async (window, viewModel) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        var tab = await CompareAsync(viewModel);
        Assert.Equal("5 differences", tab.SummaryText);
        Assert.Equal(0, tab.SelectedRow);

        Find<CheckBox>(window, box => box.Name == "UnimportantBox").IsChecked = true;
        await WpfFixture.WaitUntilAsync(() => tab.Session!.Options.Unimportant is not null && !tab.IsBusy);
        Assert.Equal("2 differences and 3 unimportant ones", tab.SummaryText);
        Assert.StartsWith("Unimportant difference   Line 1 | 1", tab.PositionText);

        // Those are skipped.
        tab.NextCommand.Execute(null);
        Assert.StartsWith("Difference 1 of 2   Line – | 12", tab.PositionText);
        tab.NextCommand.Execute(null);
        Assert.StartsWith("Difference 2 of 2   Line 22 | 23", tab.PositionText);
        Assert.False(tab.NextCommand.CanExecute(null));
        tab.PreviousCommand.Execute(null);
        Assert.False(tab.PreviousCommand.CanExecute(null));

        await WpfFixture.SettleAsync();
        var surface = Find<DiffSurface>(window);
        var colors = DiffColors.For(surface);
        Assert.Equal(((SolidColorBrush)colors.Unimportant).Color, GetColour(surface, 0));
        Assert.Equal(((SolidColorBrush)colors.Unimportant).Color, GetColour(surface, 7));
        Assert.Equal(((SolidColorBrush)colors.Changed).Color, GetColour(surface, (int)tab.Session!.Rows.GetRow(CompareSide.Left, 21)));
        WpfFixture.Capture(window, "unimportant-" + theme);

        // The strip on the left shows both kinds, and only one of them is left with the filter.
        tab.ShowOnlyDifferences = true;
        await WpfFixture.SettleAsync();
        Assert.True(tab.Session.Rows.HidesDifferences(0));
        WpfFixture.Capture(window, "unimportant-hidden-" + theme);
        tab.ShowHiddenLines(0);
        Assert.Equal((false, 0L), (tab.ShowOnlyDifferences, tab.SelectedRow));
    });

    [Fact]
    public Task CopiesOnlyWhatCounts() => ShowAsync(async (_, viewModel) =>
    {
        Settings.Change(settings => settings with { IgnoresUnimportant = true });
        var tab = await CompareAsync(viewModel);
        Assert.StartsWith("Difference 1 of 2", tab.PositionText); // Where it begins.
        tab.CopyAllToRightCommand.Execute(null);
        Assert.Equal("Only 3 unimportant differences", tab.SummaryText);
        Assert.False(tab.CopyAllToRightCommand.CanExecute(null));
        Assert.False(tab.NextCommand.CanExecute(null) || tab.PreviousCommand.CanExecute(null));
        await tab.UndoCommand.ExecuteAsync(null);
        Assert.Equal("2 differences and 3 unimportant ones", tab.SummaryText);

        // One after the other.
        tab.SelectedRow = tab.Session!.Rows.GetHunkRow(tab.Session.Diff.FindImportant(0, 1));
        tab.CopyToLeftCommand.Execute(null);
        Assert.StartsWith("Difference 1 of 1   Line 23 | 23", tab.PositionText);
        tab.CopyToLeftCommand.Execute(null);
        Assert.Equal("Only 3 unimportant differences", tab.SummaryText);
    });

    [Fact]
    public Task RemembersWhatIsUnimportant() => ShowAsync(async (window, viewModel) =>
    {
        const string Log = "2025-01-31 start\nsteady\n\nready\n";
        var first = await CompareAsync(viewModel, Log, Log.Replace("2025", "2026").Replace("\n\n", "\n"), "one.log");
        Assert.Equal("2 differences", first.SummaryText);
        Assert.False(first.IgnoreUnimportant);

        // Nobody presses "Ignore" with a mistake or without anything.
        UnimportantViewModel? asked = null;
        Dialogs.Answer = question =>
        {
            asked = (UnimportantViewModel)question;
            Assert.Equal((true, true, ""), (asked.Comments, asked.BlankLines, asked.Patterns));
            (asked.Comments, asked.BlankLines) = (false, false);
            Assert.False(asked.CanAccept);
            asked.Patterns = "ok\n(";
            Assert.StartsWith("Line 2: ", asked.Mistake);
            Assert.False(asked.CanAccept);
            asked.Patterns = @"^\d{4}-\d\d-\d\d";
            Assert.Null(asked.Mistake);
        };
        first.DefineUnimportantCommand.Execute(null);
        await WpfFixture.WaitUntilAsync(() => first.Session!.Options.Unimportant is not null && !first.IsBusy);
        Assert.NotNull(asked);
        Assert.Equal("1 difference and 1 unimportant one", first.SummaryText);
        Assert.True(first.IgnoreUnimportant && Settings.Read().IgnoresUnimportant);

        // A new tab does the same, and tabs that are open follow what is chosen there.
        var second = await CompareAsync(viewModel, Log, Log.Replace("2025", "2026"), "two.log");
        Assert.NotSame(first, second);
        Assert.Equal("Only 1 unimportant difference", second.SummaryText);
        Dialogs.Answer = question => (((UnimportantViewModel)question).BlankLines, ((UnimportantViewModel)question).Patterns) = (true, "");
        second.DefineUnimportantCommand.Execute(null);
        await WpfFixture.WaitUntilAsync(() => second.SummaryText == "1 difference" && first.SummaryText == "1 difference and 1 unimportant one" && !first.IsBusy);
        Assert.True(first.Session!.Diff.Hunks[1].IsUnimportant);

        // Turning it off is remembered for new tabs only.
        second.IgnoreUnimportant = false;
        await WpfFixture.WaitUntilAsync(() => second.Session!.Options.Unimportant is null && !second.IsBusy);
        Assert.True(first.IgnoreUnimportant);
        Assert.False(Settings.Read().IgnoresUnimportant);
        Assert.Equal(new UnimportantText { Comments = false }, Settings.Read().Unimportant);
        Assert.Empty(Dialogs.Errors);
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task AsksWhatIsUnimportant(string theme) => ShowAsync(async (window, _) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        var question = new UnimportantViewModel(new UnimportantText { Patterns = "^Version: .*\n\\d{4}-\\d\\d-\\d\\d(" });
        var dialog = new QuestionWindow { DataContext = question, Owner = window, ThemeMode = window.ThemeMode };
        var clicking = dialog.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                var button = Find<Button>(dialog, button => button.Name == "AcceptButton");
                Assert.False(button.IsEnabled);
                WpfFixture.Capture(dialog, $"ask-unimportant-{theme}");
                var box = Find<TextBox>(dialog, box => box.Name == "PatternsBox");
                box.Text = box.Text.TrimEnd('(');
                dialog.UpdateLayout();
                Assert.True(button.IsEnabled);
            }
            finally
            {
                dialog.Close();
            }
        }, DispatcherPriority.ApplicationIdle);
        dialog.ShowDialog();
        await clicking;
        Assert.Equal(["^Version: .*", @"\d{4}-\d\d-\d\d"], question.GetChoice().Patterns.ReplaceLineEndings("\n").Split('\n'));
    });
}
