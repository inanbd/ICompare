using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ICompare.App.Controls;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core;
using ICompare.Core.Diff;

namespace ICompare.App.Tests;

public sealed class MainWindowTests(WpfFixture wpf) : IClassFixture<WpfFixture>, IDisposable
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

    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-ui").FullName;
    private readonly FakeDialogs _dialogs = new();

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Write(string name, string text)
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>Opens the main window, optionally with a comparison, and closes it after the test.</summary>
    private Task WithWindow(string? left, string? right, Func<MainWindow, TextCompareViewModel, Task> test) => wpf.RunAsync(async () =>
    {
        var viewModel = new MainViewModel(_dialogs);
        var window = new MainWindow { DataContext = viewModel };
        window.Show();
        try
        {
            if (left is not null && right is not null)
            {
                viewModel.Open(Write("PriceCalculator.old.cs", left), Write("PriceCalculator.cs", right));
                await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is { HasSession: true, IsBusy: false });
            }

            await WpfFixture.SettleAsync();
            await test(window, viewModel.SelectedTab!);
        }
        finally
        {
            _dialogs.SaveChoice = SaveChoice.Discard;
            window.Close();
        }
    });

    private static T Find<T>(DependencyObject root) where T : DependencyObject
    {
        var queue = new Queue<DependencyObject>([root]);
        while (queue.TryDequeue(out var current))
        {
            if (current is T found) return found;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(current); i++) queue.Enqueue(VisualTreeHelper.GetChild(current, i));
        }

        throw new InvalidOperationException($"No {typeof(T).Name} found.");
    }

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
        Assert.Empty(_dialogs.Errors);
    });

    [Fact]
    public Task ShowsTheStartPage() => WithWindow(null, null, (window, tab) =>
    {
        WpfFixture.Capture(window, "start");
        Assert.False(tab.CompareCommand.CanExecute(null));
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
        Assert.Empty(_dialogs.Errors);
    });

    [Fact]
    public Task NavigationScrollsBothWays()
    {
        string left = string.Concat(Enumerable.Range(0, 100_000).Select(i => $"line {i}\r\n"));
        return WithWindow(left, left.Replace("line 50\r", "line fifty\r").Replace("line 90000\r", ""), async (window, tab) =>
        {
            var surface = Find<DiffSurface>(window);
            Assert.Equal(50, tab.SelectedRow);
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

        _dialogs.Confirms = false;
        await tab.SaveCommand.ExecuteAsync(null);
        Assert.True(tab.IsRightModified);

        _dialogs.Confirms = true;
        await tab.SaveCommand.ExecuteAsync(null);
        Assert.False(tab.IsRightModified);
        Assert.StartsWith("UTF-8", tab.RightFormat);
        Assert.Equal("é 漢\r\n", File.ReadAllText(tab.RightPath));
    });

    [Fact]
    public Task CopiesSelectedLinesToTheClipboard() => WithWindow("a\r\nb\r\nc", "a\r\nX\r\nc", (_, tab) =>
    {
        tab.CopyText(CompareSide.Right, 1, 2);
        Assert.Equal("X\r\nc\r\n", _dialogs.Clipboard);
        return Task.CompletedTask;
    });

    [Fact]
    public Task ReportsMissingFiles() => WithWindow(null, null, async (_, tab) =>
    {
        tab.LeftPath = Path.Combine(_folder, "missing.txt");
        tab.RightPath = $"\"{Write("there.txt", "text")}\"";
        await tab.CompareCommand.ExecuteAsync(null);
        Assert.False(tab.HasSession);
        Assert.Contains("missing.txt", Assert.Single(_dialogs.Errors));
    });

    [Fact]
    public Task KeepsATabOpenWhenClosingIsCancelled() => wpf.RunAsync(async () =>
    {
        var viewModel = new MainViewModel(_dialogs);
        viewModel.Open(Write("a.txt", "1\n"), Write("b.txt", "2\n"));
        var tab = viewModel.SelectedTab!;
        await WpfFixture.WaitUntilAsync(() => tab is { HasSession: true, IsBusy: false });
        tab.CopyAllToRightCommand.Execute(null);

        _dialogs.SaveChoice = SaveChoice.Cancel;
        await viewModel.CloseTabCommand.ExecuteAsync(null);
        Assert.Contains(tab, viewModel.Tabs);

        _dialogs.SaveChoice = SaveChoice.Save;
        await viewModel.CloseTabCommand.ExecuteAsync(null);
        Assert.DoesNotContain(tab, viewModel.Tabs);
        Assert.Equal("1\n", File.ReadAllText(Path.Combine(_folder, "b.txt")));
    });

    private static int CountColors(BitmapSource bitmap)
    {
        int stride = bitmap.PixelWidth * 4;
        var pixels = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, stride, 0);
        var colors = new HashSet<int>();
        for (int i = 0; i < pixels.Length; i += 4) colors.Add(BitConverter.ToInt32(pixels, i));
        return colors.Count;
    }
}
