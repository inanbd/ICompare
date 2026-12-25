using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using ICompare.App.Controls;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core;
using ICompare.Core.Folders;
using ICompare.Core.Tests.Folders;

namespace ICompare.App.Tests;

/// <summary>The columns of a folder comparison, which the user can add and take away.</summary>
[Collection(nameof(WpfFixture))]
public sealed class FolderColumnsTests(WpfFixture wpf) : WindowTests(wpf)
{
    private static readonly DateTime Noon = new(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);

    private string Installed => Path.Combine(Folder, "Shop installed");

    private string Build => Path.Combine(Folder, "Shop build");

    private static string Stamp(string path, double hours)
    {
        File.SetLastWriteTimeUtc(path, Noon.AddHours(hours));
        return path;
    }

    private void WriteLibrary(CompareSide side, string name, string version, string product, string description, string company, double hours) =>
        Stamp(FakeProgram.Write(Path.Combine(side == CompareSide.Left ? Installed : Build, name), version, product, description, company), hours);

    /// <summary>What is installed on the left, and a newer build on the right. One library is older there, although its date is newer.</summary>
    private void WriteShop()
    {
        foreach (var side in (CompareSide[])[CompareSide.Left, CompareSide.Right])
        {
            bool isBuild = side == CompareSide.Right;
            double hours = isBuild ? 72 : 0;
            WriteLibrary(side, "Shop.exe", isBuild ? "2.10.0.0" : "2.9.4.0", isBuild ? "2.10.0" : "2.9.4", "Shop for small companies", "Example Ltd", hours);
            WriteLibrary(side, "Shop.Orders.dll", isBuild ? "2.10.0.0" : "2.9.4.0", isBuild ? "2.10.0" : "2.9.4", "Orders and invoices", "Example Ltd", hours);
            WriteLibrary(side, "Shop.Prices.dll", isBuild ? "2.8.1.0" : "2.9.4.0", isBuild ? "2.8.1" : "2.9.4", "Prices and discounts", "Example Ltd", hours);
            WriteLibrary(side, "Json.dll", "13.0.3.27908", "13.0.3+0a2e291c", "Reads and writes JSON", "Contoso", 0);
            WriteLibrary(side, "plugins/Shop.Pdf.dll", "1.4.0.0", "1.4", "Prints invoices", "Example Ltd", 0);
            Stamp(Write(Path.Combine(isBuild ? Build : Installed, "Shop.config"), "<configuration/>"), 0);
        }

        WriteLibrary(CompareSide.Right, "Shop.Stock.dll", "2.10.0.0", "2.10.0", "What is in the warehouse", "Example Ltd", 72);
        File.SetAttributes(Path.Combine(Installed, "Shop.config"), FileAttributes.Hidden | FileAttributes.Archive);
        File.SetCreationTimeUtc(Path.Combine(Installed, "Shop.exe"), Noon.AddDays(-10));
    }

    private Task WithShop(Func<MainWindow, MainViewModel, FolderCompareViewModel, FolderSurface, Task> test) => ShowAsync(async (window, viewModel) =>
    {
        WriteShop();
        viewModel.Open(Installed, Build);
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is FolderCompareViewModel { HasSession: true, IsBusy: false, IsComparing: false });
        var tab = (FolderCompareViewModel)viewModel.SelectedTab!;
        await WaitForVersionsAsync(tab);
        await test(window, viewModel, tab, Find<FolderSurface>(window, surface => surface.IsVisible));
        Assert.Empty(Dialogs.Errors);
        File.SetAttributes(Path.Combine(Installed, "Shop.config"), FileAttributes.Normal);
    });

    /// <summary>They are read as soon as they are drawn.</summary>
    private static async Task WaitForVersionsAsync(FolderCompareViewModel tab)
    {
        await WpfFixture.SettleAsync();
        await WpfFixture.WaitUntilAsync(() => !tab.Browser!.Versions.IsReading);
        await WpfFixture.SettleAsync();
    }

    private static string Show(FolderCompareViewModel tab, FolderSurface surface, CompareSide side, FolderColumn column) =>
        string.Join('|', tab.Browser!.Rows.Where(row => row.Item is not FolderNode).Select(row => surface.GetText(row.Item, side, column)));

    private static ColumnChoice Choice(FolderCompareViewModel tab, FolderColumn column) => tab.ColumnChoices.Single(choice => choice.Column == column);

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task ShowsTheVersionsOfPrograms(string theme) => WithShop(async (window, _, tab, surface) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        tab.ExpandAllCommand.Execute(null);
        await WaitForVersionsAsync(tab);
        WpfFixture.Capture(window, "columns-" + theme);
        Assert.Equal([FolderColumn.Size, FolderColumn.Modified, FolderColumn.Version], tab.Columns);
        Assert.Equal(["plugins", "Shop.Pdf.dll", "Json.dll", "Shop.config", "Shop.exe", "Shop.Orders.dll", "Shop.Prices.dll", "Shop.Stock.dll"], tab.Browser!.Rows.Select(row => row.Item.Name));
        Assert.Equal("1.4.0.0|13.0.3.27908||2.9.4.0|2.9.4.0|2.9.4.0|", Show(tab, surface, CompareSide.Left, FolderColumn.Version));
        Assert.Equal("1.4.0.0|13.0.3.27908||2.10.0.0|2.10.0.0|2.8.1.0|2.10.0.0", Show(tab, surface, CompareSide.Right, FolderColumn.Version));

        // The higher number stands out, also if the date says something else.
        var prices = tab.Browser.Rows.Single(row => row.Item.Name == "Shop.Prices.dll").Item;
        Assert.True(surface.IsNewer(prices, CompareSide.Left, FolderColumn.Version) && surface.IsNewer(prices, CompareSide.Right, FolderColumn.Modified));
        Assert.False(surface.IsNewer(prices, CompareSide.Right, FolderColumn.Version) || surface.IsNewer(prices, CompareSide.Left, FolderColumn.Modified));
        Assert.False(surface.IsNewer(tab.Browser.Rows[^1].Item, CompareSide.Right, FolderColumn.Version));
        Assert.Equal(Visibility.Collapsed, ((Border)Find<ScrollBar>(window, bar => bar.Name == "ColumnsBar").Parent).Visibility);

        // A click on the heading brings the newest one to the top.
        surface.Press(surface.GetHeadingPosition(FolderColumn.Version, CompareSide.Left), 1, ModifierKeys.None);
        await WaitForVersionsAsync(tab);
        Assert.Equal("Json.dll", tab.Browser.Rows[2].Item.Name);
        surface.Press(surface.GetHeadingPosition(FolderColumn.Version, CompareSide.Right), 1, ModifierKeys.None);
        await WaitForVersionsAsync(tab);
        Assert.Equal(["Json.dll", "Shop.exe", "Shop.Orders.dll", "Shop.Stock.dll", "Shop.Prices.dll", "Shop.config"], tab.Browser.Rows.Skip(2).Select(row => row.Item.Name));
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task OffersMoreColumns(string theme) => WithShop(async (window, viewModel, tab, surface) =>
    {
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        await WpfFixture.SettleAsync();
        var button = Find<IconButton>(window, button => button.Name == "ColumnsButton" && button.IsVisible);
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        await WpfFixture.SettleAsync();
        var menu = button.ContextMenu;
        Assert.True(menu.IsOpen);
        await Task.Delay(500); // It slides open.
        WpfFixture.Capture(menu, window, "columns-menu-" + theme);
        var lines = Enumerable.Range(0, menu.Items.Count).Select(i => (MenuItem)menu.ItemContainerGenerator.ContainerFromIndex(i)).ToList();
        Assert.Equal("Extension, Size*, Modified*, Created, Attributes, Version*, Product version, Description, Company",
            string.Join(", ", lines.Select(line => $"{line.Header}{(line.IsChecked ? "*" : "")}")));

        // The list stays open, so that several columns can be chosen.
        lines[^1].IsChecked = true;
        lines[1].IsChecked = false;
        await WpfFixture.SettleAsync();
        Assert.True(menu.IsOpen);
        menu.IsOpen = false;
        Assert.Equal([FolderColumn.Modified, FolderColumn.Version, FolderColumn.Company], tab.Columns);
        Assert.Equal(tab.Columns, surface.Columns);
        Assert.Equal(tab.Columns, Settings.Read().FolderColumns);

        // It is the same in every tab, also in one that is opened later.
        viewModel.Open(Build, Installed);
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is FolderCompareViewModel { HasSession: true, IsBusy: false, IsComparing: false } other && other != tab);
        var other = (FolderCompareViewModel)viewModel.SelectedTab!;
        Assert.Equal(tab.Columns, other.Columns);
        Choice(other, FolderColumn.Version).IsShown = false;
        Assert.Equal([FolderColumn.Modified, FolderColumn.Company], tab.Columns);
        Assert.False(Choice(tab, FolderColumn.Version).IsShown);

        // The headings have the same list, and the rows still have their own menu.
        Assert.True(surface.RequestColumnsMenu(new Point(40, 5)));
        await WpfFixture.SettleAsync();
        Assert.True(menu.IsOpen);
        menu.IsOpen = false;
        Assert.False(surface.RequestColumnsMenu(new Point(40, 200)));
    });

    [Fact]
    public Task ScrollsColumnsThatDoNotFit() => WithShop(async (window, _, tab, surface) =>
    {
        foreach (var choice in tab.ColumnChoices) choice.IsShown = true;
        await WaitForVersionsAsync(tab);
        WpfFixture.Capture(window, "columns-all");
        var bar = Find<ScrollBar>(window, bar => bar.Name == "ColumnsBar");
        Assert.True(bar.IsVisible && bar.Maximum > 0);
        Assert.Equal("dll|config|exe|dll|dll|dll", Show(tab, surface, CompareSide.Right, FolderColumn.Extension));
        Assert.Equal("HA", surface.GetText(tab.Browser!.Rows.Single(row => row.Item.Name == "Shop.config").Item, CompareSide.Left, FolderColumn.Attributes));
        var program = tab.Browser.Rows.Single(row => row.Item.Name == "Shop.exe").Item;
        Assert.Equal(Noon.AddDays(-10).ToLocalTime().ToString("g"), surface.GetText(program, CompareSide.Left, FolderColumn.Created));
        Assert.Equal(("2.10.0", "Shop for small companies", "Example Ltd"), (surface.GetText(program, CompareSide.Right, FolderColumn.ProductVersion),
            surface.GetText(program, CompareSide.Right, FolderColumn.Description), surface.GetText(program, CompareSide.Right, FolderColumn.Company)));
        Assert.Throws<InvalidOperationException>(() => surface.GetHeadingPosition(FolderColumn.Company, CompareSide.Left));

        // The last column is really there, and the names do not move.
        var name = surface.GetNamePosition(program, CompareSide.Right);
        bar.Value = bar.Maximum;
        await WaitForVersionsAsync(tab);
        WpfFixture.Capture(window, "columns-all-scrolled");
        Assert.Equal(name, surface.GetNamePosition(program, CompareSide.Right));
        surface.Press(surface.GetHeadingPosition(FolderColumn.Company, CompareSide.Right), 1, ModifierKeys.None);
        await WaitForVersionsAsync(tab);
        Assert.Equal((new FolderSort(FolderColumn.Company, CompareSide.Right, false), "plugins Shop.config Json.dll Shop.exe"),
            (tab.Browser.Sort, string.Join(' ', tab.Browser.Rows.Take(4).Select(row => row.Item.Name))));

        // Nobody could see any more why the rows are in this order.
        Choice(tab, FolderColumn.Company).IsShown = false;
        Assert.Equal((FolderColumn.Name, "plugins Json.dll Shop.config Shop.exe"), (tab.Browser.Sort.Column, string.Join(' ', tab.Browser.Rows.Take(4).Select(row => row.Item.Name))));
        foreach (var choice in tab.ColumnChoices) choice.IsShown = false;
        await WpfFixture.SettleAsync();
        Assert.Empty(tab.Columns);
        Assert.False(bar.IsVisible);
        Assert.Equal(0, surface.HorizontalOffset);
        WpfFixture.Capture(window, "columns-none");
    });

    [Fact]
    public Task ReadsAVersionAgainAfterCopying() => WithShop(async (_, _, tab, surface) =>
    {
        var program = tab.Browser!.Rows.Single(row => row.Item.Name == "Shop.exe").Item;
        surface.Press(surface.GetNamePosition(program, CompareSide.Right), 1, ModifierKeys.None);
        await tab.CopyToLeftCommand.ExecuteAsync(null);
        await WaitForVersionsAsync(tab);
        Assert.Equal("2.10.0.0", surface.GetText(program, CompareSide.Left, FolderColumn.Version));
        Assert.False(surface.IsNewer(program, CompareSide.Right, FolderColumn.Version));
    });
}
