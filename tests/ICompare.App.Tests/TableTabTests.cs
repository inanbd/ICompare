using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ICompare.App.Controls;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core;
using ICompare.Core.Tables;
using ICompare.Core.Tests.Tables;
using ICompare.Core.Text;

namespace ICompare.App.Tests;

[Collection(nameof(WpfFixture))]
public sealed class TableTabTests(WpfFixture wpf) : WindowTests(wpf)
{
    private static readonly string[] Products = ["Coffee beans", "Green tea", "Oat milk", "Dark chocolate", "Honey", "Olive oil", "Rice", "Pasta"];

    /// <summary>A list of orders. The new version has other values, a removed row, a new one and a new column.</summary>
    private static string CreateOrders(bool isNew, int count = 60)
    {
        var lines = new List<string> { isNew ? "Order,Product,Customer,Quantity,Price,Discount,Note" : "Order,Product,Customer,Quantity,Price,Note" };
        for (int i = 1; i <= count; i++)
        {
            if (isNew && i == 9) continue;
            string price = $"{2 + i * 37 % 20}.{(isNew && i is 4 or 5 ? 75 : 50)}";
            string note = i switch
            {
                3 => "\"Deliver to the back door, please\"",
                7 when isNew => "\"Call before delivery,\nafter 5 pm\"",
                7 => "Call before delivery",
                _ => "",
            };
            string discount = isNew ? $"{i % 3 * 5} %," : "";
            lines.Add($"{1000 + i},{Products[i % Products.Length]},Customer {i * 7 % 23},{(isNew && i == 4 ? 12 : 1 + i % 5)},{price},{discount}{note}");
            if (isNew && i == 12) lines.Add("1099,Espresso cups,Customer 5,4,18.00,0 %,New product");
        }

        return string.Join('\n', lines) + "\n";
    }

    private Task WithFiles(string left, string right, Func<MainWindow, TableCompareViewModel, TableSurface, Task> test) =>
        ShowAsync(async (window, viewModel) =>
        {
            viewModel.Open(left, right);
            await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is { HasSession: true, IsBusy: false });
            await WpfFixture.SettleAsync();
            await test(window, Assert.IsType<TableCompareViewModel>(viewModel.SelectedTab), Find<TableSurface>(window));
            Assert.Empty(Dialogs.Errors);
        });

    private Task WithOrders(Func<MainWindow, TableCompareViewModel, TableSurface, Task> test) =>
        WithFiles(Write("orders.old.csv", CreateOrders(false)), Write("orders.csv", CreateOrders(true)), test);

    private static Task WaitAsync(TableCompareViewModel tab, Func<bool> condition) => WpfFixture.WaitUntilAsync(() => !tab.IsBusy && condition());

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task ShowsCsvFilesAsTables(string theme) => WithOrders(async (window, tab, surface) =>
    {
        Assert.True(surface.IsKeyboardFocused);
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        await WpfFixture.SettleAsync();
        surface.InvalidateVisual();
        Find<DiffMap>(window).InvalidateVisual();
        await WpfFixture.SettleAsync();

        Assert.True(CountColors(WpfFixture.Capture(window, "table-" + theme)) > 20, "The window looks empty.");
        Assert.Equal("3 rows changed, 1 only on the left, 1 only on the right; column Discount is only on the right", tab.SummaryText);
        Assert.Equal("Difference 1 of 4   Row 5 | 5   Column Quantity", tab.PositionText);
        Assert.Equal(("5", "12"), (tab.LeftValue, tab.RightValue));
        Assert.Equal("CSV  UTF-8  Comma  60 rows", tab.LeftFormat);
        Assert.True(tab.HasNames);
    });

    [Fact]
    public Task GoesThroughDifferences() => WithOrders((_, tab, surface) =>
    {
        var places = new List<string>();
        do
        {
            places.Add(tab.PositionText[(tab.PositionText.IndexOf("Row", StringComparison.Ordinal) + 4)..]);
            Assert.InRange(tab.Session!.CurrentRow, surface.TopRow, surface.TopRow + surface.ViewportRows - 1);
            if (!tab.NextCommand.CanExecute(null)) break;
            tab.NextCommand.Execute(null);
        }
        while (true);

        Assert.Equal(["5 | 5   Column Quantity", "8 | 8   Column Note", "10 | –   Column Note", "– | 13   Column Note"], places);
        Assert.Equal(CompareSide.Right, tab.Session.Side);
        tab.PreviousCommand.Execute(null);
        Assert.Equal((CompareSide.Left, 9), (tab.Session.Side, tab.Session.Diff.GetRow(CompareSide.Left, tab.Session.Pair)));
        return Task.CompletedTask;
    });

    [Fact]
    public Task MovesAndCopiesWithMouseAndKeyboard() => WithOrders((_, tab, surface) =>
    {
        surface.Press(Middle(surface.GetCellArea(CompareSide.Right, 6, 6)), 1);
        Assert.Equal((CompareSide.Right, 6, 6), (tab.Session!.Side, tab.Session.Pair, tab.Session.Column));
        tab.CopyCellCommand.Execute(null);
        Assert.Equal("Call before delivery,\nafter 5 pm", Dialogs.Clipboard);
        tab.CopyRowCommand.Execute(null);
        Assert.Equal("1007\tPasta\tCustomer 3\t3\t21.50\t5 %\t\"Call before delivery,\nafter 5 pm\"", Dialogs.Clipboard);

        Press(surface, Key.Home);
        Press(surface, Key.Down);
        Press(surface, Key.Right);
        Press(surface, Key.Tab);
        Assert.Equal((CompareSide.Left, 7, 1), (tab.Session.Side, tab.Session.Pair, tab.Session.Column));
        Assert.Equal("Coffee beans", tab.LeftValue);
        Press(surface, Key.PageDown);
        Assert.Equal(7 + (int)surface.ViewportRows, tab.Session.Pair);
        Assert.True(surface.TopRow > 0);
        Press(surface, Key.End);
        Assert.Equal(6, tab.Session.Column);
        return Task.CompletedTask;
    });

    [Fact]
    public Task ChangesTheWidthOfColumns() => WithOrders(async (window, tab, surface) =>
    {
        var before = surface.GetHeaderArea(CompareSide.Left, 1);
        var edge = new Point(before.Right + 1, before.Y + 5);
        Assert.True(surface.Press(edge, 1));
        surface.DragTo(new Point(edge.X + 400, edge.Y));
        Assert.Equal(before.Width + 400, surface.GetHeaderArea(CompareSide.Left, 1).Width, 1.0);
        Assert.Equal(before.Width + 400, surface.GetHeaderArea(CompareSide.Right, 1).Width, 1.0);
        Assert.True(surface.MaxHorizontalOffset > 0);

        // The cursor scrolls into view, also sideways.
        surface.Focus();
        Press(surface, Key.End);
        await WpfFixture.SettleAsync();
        Assert.True(surface.HorizontalOffset > 0);
        WpfFixture.Capture(window, "table-wide");

        // The width survives another comparison, until a double-click asks for the right one.
        await tab.CompareCommand.ExecuteAsync(null);
        await WpfFixture.SettleAsync();
        Assert.Equal(before.Width + 400, surface.GetHeaderArea(CompareSide.Left, 1).Width, 1.0);
        Press(surface, Key.Home);
        var after = surface.GetHeaderArea(CompareSide.Left, 1);
        surface.Press(new Point(after.Right, after.Y + 5), 2);
        Assert.Equal(before.Width, surface.GetHeaderArea(CompareSide.Left, 1).Width, 1.0);
    });

    [Fact]
    public Task HidesEqualRows() => WithOrders(async (window, tab, surface) =>
    {
        tab.ShowOnlyDifferences = true;
        await WpfFixture.SettleAsync();
        Assert.Equal(10, tab.Session!.Rows.RowCount);
        WpfFixture.Capture(window, "table-only-differences");
        surface.Press(new Point(100, surface.GetCellArea(CompareSide.Left, 3, 0).Y - 5), 2);
        Assert.False(tab.ShowOnlyDifferences);
        Assert.Equal((61, 0), (tab.Session.Rows.RowCount, tab.Session.Pair));
    });

    [Fact]
    public Task MatchesRowsByAColumn() => WithFiles(
        Write("a.csv", "Id,Name,Price,Changed\n1,Tea,2.50,Mon\n2,Milk,1.10,Mon\n3,Rice,3.00,Mon\n"),
        Write("b.csv", "Id,Name,Price,Changed\n3,Rice,3.0,Tue\n1,TEA,2.50,Tue\n2,Milk,1.20,Tue\n"),
        async (window, tab, _) =>
        {
            Assert.Equal(["Match rows in order", "Match rows by Id", "Match rows by Name", "Match rows by Price", "Match rows by Changed"], tab.Matchings);
            tab.Matching = 1;
            await WaitAsync(tab, () => tab.Session!.Options.Keys.Length == 1);
            Assert.Equal("3 rows changed", tab.SummaryText);

            // The menu of a cell applies to its column.
            tab.Session!.MoveTo(CompareSide.Left, 0, 3);
            Assert.False(tab.IsIgnored);
            tab.ToggleIgnoredCommand.Execute(null);
            await WaitAsync(tab, () => tab.IsIgnored);
            tab.IgnoreCase = true;
            await WaitAsync(tab, () => tab.Session.Options.IgnoreCase);
            Assert.Equal("2 rows changed", tab.SummaryText);
            tab.ComparesNumbersByValue = true;
            await WaitAsync(tab, () => tab.Session.Options.ComparesNumbersByValue);
            Assert.Equal("1 row changed", tab.SummaryText);
            await WpfFixture.SettleAsync();
            WpfFixture.Capture(window, "table-key");

            tab.Session.MoveTo(CompareSide.Left, 0, 1);
            tab.ToggleKeyCommand.Execute(null);
            await WaitAsync(tab, () => tab.IsKey);
            Assert.Equal(("Match rows by Id, Name", tab.Matchings.Count - 1), (tab.Matchings[^1], tab.Matching));
            await WpfFixture.SettleAsync();
            Assert.Equal("Match rows by Id, Name", Find<ComboBox>(window, box => box.MinWidth == 180).SelectedItem);

            // Swapping keeps all of this.
            await tab.SwapCommand.ExecuteAsync(null);
            Assert.Equal(("1 row changed", "1.20"), (tab.SummaryText, tab.LeftValue));
            Assert.Equal(tab.Matchings.Count - 1, tab.Matching);

            tab.Matching = 0;
            tab.HasNames = false;
            await WaitAsync(tab, () => !tab.Session.Diff.HasNames);
            Assert.Equal("Match rows by B", tab.Matchings[2]);
        });

    [Fact]
    public Task ComparesSheetsOfExcelFiles()
    {
        string left = Path.Combine(Folder, "a.xlsx"), right = Path.Combine(Folder, "b.xlsx");
        WorkbookWriter.Write(left, ("Q1", Row(1, "Name", "Sales") + Row(2, "North", "10")), ("Q2", Row(1, "Name", "Sales") + Row(2, "North", "20")));
        WorkbookWriter.Write(right, ("Q1", Row(1, "Name", "Sales") + Row(2, "North", "11")), ("Q2", Row(1, "Name", "Sales") + Row(2, "North", "20")));
        return WithFiles(left, right, async (window, tab, _) =>
        {
            Assert.Equal(("1 row changed", "Excel  1 row"), (tab.SummaryText, tab.LeftFormat));
            await WpfFixture.SettleAsync();
            WpfFixture.Capture(window, "table-excel");

            // The other side follows if it has a sheet with the same name.
            Find<ComboBox>(window, box => box.ItemsSource == tab.LeftSheets).SelectedItem = "Q2";
            await WaitAsync(tab, () => tab.RightSheet == "Q2");
            Assert.Equal("No differences", tab.SummaryText);
            tab.RightSheet = "Q1";
            await WaitAsync(tab, () => tab.RightSheet == "Q1");
            Assert.Equal(("Q2", "20", "11"), (tab.LeftSheet, tab.LeftValue, tab.RightValue));
        });

        static string Row(int number, params string[] cells) =>
            $"<row r=\"{number}\">{string.Concat(cells.Select((cell, i) => $"<c r=\"{(char)('A' + i)}{number}\" t=\"inlineStr\"><is><t>{cell}</t></is></c>"))}</row>";
    }

    [Fact]
    public Task FindsCells() => WithOrders(async (window, tab, _) =>
    {
        tab.Search.OpenCommand.Execute(null);
        await WpfFixture.SettleAsync();
        Assert.True(Find<TableCompareView>(window).IsKeyboardFocusWithin);
        tab.Search.Text = "delivery";
        await WpfFixture.WaitUntilAsync(() => tab.Search.Matches is not null);
        Assert.Equal((CompareSide.Left, 6, 6), (tab.Session!.Side, tab.Session.Pair, tab.Session.Column));
        Assert.Equal("1 of 2 cells", tab.Search.Status);
        await tab.Search.FindNextCommand.ExecuteAsync(null);
        Assert.Equal((CompareSide.Right, "2 of 2 cells"), (tab.Session.Side, tab.Search.Status));
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "table-find");
        await tab.Search.FindNextCommand.ExecuteAsync(null);
        Assert.Equal((CompareSide.Left, "Search continued from the start"), (tab.Session.Side, tab.Notice));

        // Another comparison has other rows, so the search has to run again.
        tab.Matching = 1;
        await WaitAsync(tab, () => tab.Search.Matches?.Diff == tab.Session.Diff && tab.Session.Diff.Columns[0].IsKey);
        Assert.Equal(2, tab.Search.Matches!.Count);
    });

    [Fact]
    public Task ShowsTheTextOrTheBytesOfOtherFiles() => ShowAsync(async (_, viewModel) =>
    {
        // This looks like an Excel file, but it is damaged.
        string left = Path.Combine(Folder, "a.xls"), right = Path.Combine(Folder, "b.xls");
        byte[] start = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];
        File.WriteAllBytes(left, [.. start, .. new byte[600]]);
        File.WriteAllBytes(right, [.. start, .. new byte[700]]);
        viewModel.Open(left, right);
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is HexCompareViewModel { HasSession: true, Notice.Length: > 0 });
        Assert.Equal("a.xls is damaged or not an Excel file. The bytes are shown instead.", viewModel.SelectedTab!.Notice);

        // Any text can be shown as a table, and tables as text.
        viewModel.Open(Write("a.csv", "a,b\n1,2\n"), NoFile.Path);
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is TableCompareViewModel { HasSession: true, IsBusy: false });
        Assert.Equal("The file exists only on the left", ((TableCompareViewModel)viewModel.SelectedTab!).SummaryText);
        viewModel.SelectedTab.FileView = TabKind.Text;
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is TextCompareViewModel { HasSession: true, IsBusy: false });
        viewModel.SelectedTab!.FileView = TabKind.Table;
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is TableCompareViewModel { HasSession: true, IsBusy: false });
        Assert.Empty(Dialogs.Errors);
    });

    [Fact]
    public Task NoticesChangesOnDisk() => WithOrders(async (_, tab, _) =>
    {
        File.WriteAllText(tab.RightPath, File.ReadAllText(tab.LeftPath));
        await tab.CheckForExternalChangesAsync();
        Assert.True(tab.IsOutdated);
        await tab.CompareCommand.ExecuteAsync(null);
        Assert.Equal((false, "No differences"), (tab.IsOutdated, tab.SummaryText));
    });

    private static Point Middle(Rect area) => new(area.X + area.Width / 2, area.Y + area.Height / 2);
}
