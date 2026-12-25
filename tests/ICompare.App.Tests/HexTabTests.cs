using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ICompare.App.Controls;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core;

namespace ICompare.App.Tests;

[Collection(nameof(WpfFixture))]
public sealed class HexTabTests(WpfFixture wpf) : WindowTests(wpf)
{
    /// <summary>The start of a real program file, followed by another version of it.</summary>
    private static (byte[] Left, byte[] Right) GetPrograms()
    {
        byte[] left = [.. File.ReadAllBytes(typeof(CompareSide).Assembly.Location).Take(20_000)];
        byte[] right = [.. left];

        // Here is a number that every build has anew, so no fixed value would always be different.
        right[0x88] ^= 0xFF;
        right[0x89] ^= 0xFF;
        Encoding.ASCII.GetBytes("This program needs Windows.").CopyTo(right, 0x4E);
        return (left, [.. right[..0xD0], 1, 2, 3, 4, 5, .. right[0xD0..0x400], .. right[0x480..]]);
    }

    /// <summary>Opens two binary files in the way that Git and the folder tab do.</summary>
    private Task WithFiles(byte[] left, byte[] right, Func<MainWindow, HexCompareViewModel, HexSurface, Task> test) =>
        ShowAsync(async (window, viewModel) =>
        {
            string leftPath = Path.Combine(Folder, "Shop.old.dll"), rightPath = Path.Combine(Folder, "Shop.dll");
            File.WriteAllBytes(leftPath, left);
            File.WriteAllBytes(rightPath, right);
            viewModel.Open(leftPath, rightPath);
            await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is { HasSession: true, IsBusy: false });
            await WpfFixture.SettleAsync();
            await test(window, Assert.IsType<HexCompareViewModel>(viewModel.SelectedTab), Find<HexSurface>(window));
            Assert.Empty(Dialogs.Errors);
        });

    private Task WithPrograms(Func<MainWindow, HexCompareViewModel, HexSurface, Task> test)
    {
        var (left, right) = GetPrograms();
        return WithFiles(left, right, test);
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task ShowsBinaryFilesAsBytes(string theme) => WithPrograms(async (window, tab, surface) =>
    {
        Assert.True(surface.IsKeyboardFocused);
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        await WpfFixture.SettleAsync();
        surface.InvalidateVisual();
        Find<DiffMap>(window).InvalidateVisual();
        await WpfFixture.SettleAsync();

        Assert.True(CountColors(WpfFixture.Capture(window, "hex-" + theme)) > 20, "The window looks empty.");
        Assert.Equal(16, tab.Session!.Rows.BytesPerRow);
        Assert.Equal("4 differences", tab.SummaryText);
        Assert.StartsWith("Difference 1 of 4   Offset 5B | 5B   Value 99, ", tab.PositionText);
        Assert.Equal("20,000 bytes", tab.LeftFormat.Replace('.', ','));
    });

    [Fact]
    public Task GoesThroughDifferences() => WithPrograms((_, tab, surface) =>
    {
        var offsets = new List<long>();
        while (tab.NextCommand.CanExecute(null))
        {
            tab.NextCommand.Execute(null);
            offsets.Add(tab.Session!.Layout.GetOffset(tab.Session.Side, tab.Session.Caret).Offset);
        }

        // Inserted bytes are only on the right, and removed ones only on the left.
        Assert.Equal([0x88, 0xD0, 0x400], offsets);
        Assert.Equal(CompareSide.Left, tab.Session!.Side);
        Assert.InRange(tab.Session.Rows.GetRow(tab.Session.Caret), surface.TopRow, surface.TopRow + surface.ViewportRows - 1);
        tab.PreviousCommand.Execute(null);
        Assert.Equal(CompareSide.Right, tab.Session.Side);
        return Task.CompletedTask;
    });

    [Fact]
    public Task SelectsAndCopiesWithMouseAndKeyboard() => WithPrograms((_, tab, surface) =>
    {
        surface.Press(Middle(surface.GetByteArea(CompareSide.Left, 0)), 1, extend: false);
        surface.DragTo(Middle(surface.GetByteArea(CompareSide.Left, 3)));
        tab.CopyBytesCommand.Execute(null);
        Assert.Equal("4D 5A 90 00", Dialogs.Clipboard);
        Assert.EndsWith("4 bytes selected", tab.PositionText);

        surface.Press(Middle(surface.GetByteArea(CompareSide.Right, 0x4E, asText: true)), 1, extend: false);
        surface.Press(Middle(surface.GetByteArea(CompareSide.Right, 0x52, asText: true)), 1, extend: true);
        tab.CopyTextCommand.Execute(null);
        Assert.Equal("This ", Dialogs.Clipboard);

        Press(surface, Key.Home);
        Press(surface, Key.Down);
        Press(surface, Key.Right);
        Assert.Equal((CompareSide.Right, 0x61), (tab.Session!.Side, tab.Session.Caret));
        Press(surface, Key.Tab);
        Assert.Equal((CompareSide.Left, 0x61), (tab.Session.Side, tab.Session.Caret));
        Press(surface, Key.PageDown);
        Assert.Equal(1 + 16 * (6 + (int)surface.ViewportRows), tab.Session.Caret);
        Assert.True(surface.TopRow > 0);
        return Task.CompletedTask;
    });

    [Fact]
    public Task FindsBytesTextAndOffsets() => WithPrograms(async (window, tab, _) =>
    {
        tab.Session!.MoveTo(CompareSide.Left, 0);
        tab.Search.OpenCommand.Execute(null);
        await WpfFixture.SettleAsync();
        Assert.True(Find<HexFindBar>(window).IsVisible);
        tab.Search.Text = "50 45 00 00";
        await tab.Search.FindNextCommand.ExecuteAsync(null);
        Assert.Equal((0x80, 0x83), (tab.Session.SelectionStart, tab.Session.SelectionLast));
        Assert.Equal("80 on the left", tab.Search.Status);
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "hex-find");

        tab.Search.Mode = HexSearchMode.Text;
        tab.Search.Text = "needs Windows";
        await tab.Search.FindNextCommand.ExecuteAsync(null);
        Assert.Equal((CompareSide.Right, 0x5B), (tab.Session.Side, tab.Session.SelectionStart));
        Assert.Equal("5B on the right, searched on from the start", tab.Search.Status);

        tab.Search.Text = "not in there";
        await tab.Search.FindPreviousCommand.ExecuteAsync(null);
        Assert.Equal("No matches", tab.Search.Status);

        tab.Search.GoToCommand.Execute(null);
        tab.Search.Text = "0x500";
        await tab.Search.FindNextCommand.ExecuteAsync(null);
        Assert.StartsWith("Offset 57B | 500", tab.PositionText);
        tab.Search.Text = "FFFFFF";
        await tab.Search.FindNextCommand.ExecuteAsync(null);
        Assert.Equal("The file ends at 4DA4.", tab.Search.Status);
    });

    [Fact]
    public Task HidesEqualBytes() => WithPrograms(async (window, tab, surface) =>
    {
        long all = tab.Session!.Rows.RowCount;
        tab.ShowOnlyDifferences = true;
        await WpfFixture.SettleAsync();
        Assert.InRange(tab.Session.Rows.RowCount, 10, 40);
        WpfFixture.Capture(window, "hex-only-differences");

        int hidden = Enumerable.Range(0, (int)tab.Session.Rows.RowCount).First(row => tab.Session.Rows[row].IsHidden);
        var area = surface.GetByteArea(CompareSide.Left, tab.Session.Rows[hidden].Cell);
        surface.Press(Middle(area), 2, extend: false);
        Assert.False(tab.ShowOnlyDifferences);
        Assert.Equal(all, tab.Session.Rows.RowCount);
    });

    [Fact]
    public Task FitsIntoANarrowWindow() => WithPrograms(async (window, tab, surface) =>
    {
        tab.NextCommand.Execute(null);
        long cell = tab.Session!.Caret;
        await ResizeAsync(window, 800, UsualSize.Height);
        Assert.Equal((8, cell), (tab.Session.Rows.BytesPerRow, tab.Session.Caret));
        Assert.InRange(tab.Session.Rows.GetRow(cell), surface.TopRow, surface.TopRow + surface.ViewportRows - 1);
        WpfFixture.Capture(window, "hex-narrow");
        await ResizeAsync(window, UsualSize.Width, UsualSize.Height);
        Assert.Equal(16, tab.Session.Rows.BytesPerRow);
    });

    [Fact]
    public Task SwitchesBetweenTextAndBytes() => ShowAsync(async (window, viewModel) =>
    {
        viewModel.Open(Write("a.txt", "one\ntwo\n"), Write("b.txt", "one\nTwo\n"));
        await WaitForAsync<TextCompareViewModel>(viewModel);
        Find<ViewPicker>(window, picker => picker.IsVisible);
        viewModel.SelectedTab!.FileView = TabKind.Hex;
        await WaitForAsync<HexCompareViewModel>(viewModel);
        Assert.Equal("1 difference", ((HexCompareViewModel)viewModel.SelectedTab).SummaryText);

        // The choice counts until the user makes another one.
        await viewModel.SelectedTab.CompareCommand.ExecuteAsync(null);
        Assert.IsType<HexCompareViewModel>(viewModel.SelectedTab);
        viewModel.SelectedTab.FileView = TabKind.Text;
        await WaitForAsync<TextCompareViewModel>(viewModel);

        // Edits must not get lost.
        ((TextCompareViewModel)viewModel.SelectedTab).Editor!.Type("x");
        Dialogs.SaveChoice = SaveChoice.Cancel;
        viewModel.SelectedTab.FileView = TabKind.Hex;
        await WpfFixture.SettleAsync();
        Assert.IsType<TextCompareViewModel>(viewModel.SelectedTab);
        Assert.Single(viewModel.Tabs);
    });

    [Fact]
    public Task PicksTheViewAgainForOtherFiles() => WithPrograms(async (window, tab, _) =>
    {
        var viewModel = (MainViewModel)window.DataContext;
        (tab.LeftPath, tab.RightPath) = (Write("a.txt", "one"), Write("b.txt", "two"));
        await tab.CompareCommand.ExecuteAsync(null);
        await WaitForAsync<TextCompareViewModel>(viewModel);

        // An empty file fits to everything.
        string empty = Path.Combine(Folder, "empty.dll");
        File.WriteAllBytes(empty, []);
        (viewModel.SelectedTab!.LeftPath, viewModel.SelectedTab.RightPath) = (empty, Path.Combine(Folder, "Shop.dll"));
        await viewModel.SelectedTab.CompareCommand.ExecuteAsync(null);
        await WaitForAsync<HexCompareViewModel>(viewModel);
    });

    [Fact]
    public Task NoticesChangesOnDisk() => WithPrograms(async (window, tab, _) =>
    {
        File.WriteAllBytes(tab.RightPath, File.ReadAllBytes(tab.LeftPath));
        await tab.CheckForExternalChangesAsync();
        Assert.True(tab.IsOutdated);
        await WpfFixture.SettleAsync();
        Assert.True(Find<OutdatedBar>(window).IsVisible);
        await tab.CompareCommand.ExecuteAsync(null);
        Assert.Equal((false, "The files are identical"), (tab.IsOutdated, tab.SummaryText));
    });

    private static Task WaitForAsync<T>(MainViewModel viewModel) where T : ComparisonViewModel =>
        WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is T { HasSession: true, IsBusy: false });

    private static Point Middle(Rect area) => new(area.X + area.Width / 2, area.Y + area.Height / 2);
}
