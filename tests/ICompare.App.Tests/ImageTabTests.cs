using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ICompare.App.Controls;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core;
using ICompare.Core.Images;
using ICompare.Core.Text;

namespace ICompare.App.Tests;

[Collection(nameof(WpfFixture))]
public sealed class ImageTabTests(WpfFixture wpf) : WindowTests(wpf)
{
    /// <summary>Two versions of a sales chart. One bar is higher, and the title is different.</summary>
    private static BitmapSource DrawChart(bool isNew, int width = 900, int height = 600)
    {
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(new LinearGradientBrush(Color.FromRgb(0xF3, 0xF8, 0xFF), Color.FromRgb(0xD5, 0xE6, 0xFA), 90), null, new Rect(0, 0, width, height));
            var title = new FormattedText(isNew ? "Sales 2026" : "Sales 2025", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI Semibold"), 44, Brushes.MidnightBlue, 1);
            drawing.DrawText(title, new Point(60, 40));
            int[] values = [180, 240, 210, isNew ? 390 : 300, 340, 280];
            for (int i = 0; i < values.Length; i++)
            {
                drawing.DrawRectangle(i % 2 == 0 ? Brushes.SteelBlue : Brushes.DarkOrange, null, new Rect(70 + i * 130, 540 - values[i], 90, values[i]));
            }

            drawing.DrawLine(new Pen(Brushes.Black, 2), new Point(50, 541), new Point(850, 541));
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private string Save(string name, params BitmapSource[] pages) => Save(name, null, pages);

    private string Save(string name, Action<BitmapMetadata>? describe, params BitmapSource[] pages)
    {
        BitmapEncoder encoder = Path.GetExtension(name) switch
        {
            ".jpg" => new JpegBitmapEncoder { QualityLevel = 90 },
            ".tif" => new TiffBitmapEncoder(),
            _ => new PngBitmapEncoder(),
        };
        foreach (var page in pages)
        {
            var metadata = describe is null ? null : new BitmapMetadata(Path.GetExtension(name)[1..]);
            if (metadata is not null) describe!(metadata);
            encoder.Frames.Add(BitmapFrame.Create(page, null, metadata, null));
        }

        string path = Path.Combine(Folder, name);
        using var file = File.Create(path);
        encoder.Save(file);
        return path;
    }

    private Task WithPictures(Func<(string Left, string Right)> save, Func<MainWindow, ImageCompareViewModel, ImageSurface, Task> test) =>
        ShowAsync(async (window, viewModel) =>
        {
            var (left, right) = save();
            viewModel.Open(left, right);
            await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is { HasSession: true, IsBusy: false });
            await test(window, Assert.IsType<ImageCompareViewModel>(viewModel.SelectedTab), Find<ImageSurface>(window));
            Assert.Empty(Dialogs.Errors);
        });

    private Task WithCharts(Func<MainWindow, ImageCompareViewModel, ImageSurface, Task> test) =>
        WithPictures(() => (Save("chart.old.png", DrawChart(false)), Save("chart.png", DrawChart(true))), test);

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task ShowsPicturesNextToEachOther(string theme) => WithCharts(async (window, tab, surface) =>
    {
        Assert.True(surface.IsKeyboardFocused);
        window.ThemeMode = theme == "dark" ? ThemeMode.Dark : ThemeMode.Light;
        await WpfFixture.SettleAsync();
        surface.InvalidateVisual();
        await WpfFixture.SettleAsync();

        Assert.True(CountColors(WpfFixture.Capture(window, "picture-" + theme)) > 20, "The window looks empty.");
        Assert.StartsWith("PNG  900 × 600", tab.LeftFormat);
        Assert.Contains("% of the pixels differ, in 2 areas", tab.SummaryText);
        Assert.True(surface.Viewport.IsFit);
    });

    [Fact]
    public Task GoesThroughDifferences() => WithCharts(async (window, tab, surface) =>
    {
        tab.NextCommand.Execute(null);
        Assert.InRange(tab.Area!.Value.Y, 40, 100);
        tab.NextCommand.Execute(null);
        Assert.Equal(new PixelArea(460, 150, 90, 90), tab.Area);
        Assert.False(tab.NextCommand.CanExecute(null));
        Assert.StartsWith("Area 2 of 2   90 × 90 pixels", tab.PositionText);

        // Clicking a difference picks it, and clicking somewhere else picks none.
        ImageSurface.ZoomOutCommand.Execute(null, surface);
        await WpfFixture.SettleAsync();
        Click(surface, surface.GetPoint(CompareSide.Right, 700, 100));
        Assert.Null(tab.Area);
        Click(surface, surface.GetPoint(CompareSide.Right, 500, 200));
        Assert.Equal(1, tab.AreaIndex);
        tab.PreviousCommand.Execute(null);
        Assert.Equal(0, tab.AreaIndex);
        tab.SetPointer((500, 200));
        Assert.EndsWith("X 500, Y 200   #E9F2FD | #FF8C00   Difference 253", tab.PositionText);
        WpfFixture.Capture(window, "picture-area");
    });

    [Fact]
    public Task ZoomsAndMoves() => WithCharts(async (window, _, surface) =>
    {
        var viewport = surface.Viewport;
        Press(surface, Key.D1);
        Assert.Equal((1, "100%"), (viewport.Zoom, surface.ZoomText));
        Press(surface, Key.Add);
        Press(surface, Key.Add);
        Assert.Equal(1.5625, viewport.Zoom);

        // The picture follows the mouse, and both sides show the same part.
        Point left = surface.GetPoint(CompareSide.Left, 450, 300), right = surface.GetPoint(CompareSide.Right, 450, 300);
        Assert.Equal(left.Y, right.Y);
        surface.Press(left, 1);
        surface.DragTo(left + new Vector(-60, -40));
        surface.Release(left + new Vector(-60, -40));
        var moved = surface.GetPoint(CompareSide.Left, 450, 300);
        Assert.InRange((moved - left).X, -61, -59);
        Assert.InRange((moved - left).Y, -41, -39);

        for (int i = 0; i < 30; i++) Press(surface, Key.Add);
        Assert.Equal(ImageViewport.MaxZoom, viewport.Zoom);
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "picture-zoomed");
        surface.Press(left, 2);
        Assert.True(viewport.IsFit);
    });

    [Fact]
    public Task ShowsOtherLayouts() => WithCharts(async (window, tab, surface) =>
    {
        double before = surface.Viewport.Zoom;
        tab.Layout = PictureLayout.Slider;
        tab.HighlightDifferences = false;
        await WpfFixture.SettleAsync();
        Assert.True(surface.Viewport.Zoom >= before);
        var grip = new Point(surface.ActualWidth / 2, 50);
        var picture = surface.GetPoint(CompareSide.Left, 0, 0);
        surface.Press(grip, 1);
        surface.DragTo(new Point(surface.ActualWidth * 0.55, 50));
        surface.Release(new Point(surface.ActualWidth * 0.55, 50));
        Assert.Equal(picture, surface.GetPoint(CompareSide.Left, 0, 0));
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "picture-slider");

        tab.Layout = PictureLayout.Differences;
        await WpfFixture.SettleAsync();
        WpfFixture.Capture(window, "picture-differences");
    });

    [Fact]
    public Task IgnoresSmallDifferences() => WithPictures(() => (Save("a.png", DrawChart(true)), Save("a.jpg", DrawChart(true))), async (_, tab, _) =>
    {
        // JPEG changes most pixels a little.
        Assert.True(tab.Differences!.PixelCount > 1000);
        tab.Tolerance = 5;
        tab.Tolerance = 100;
        await WpfFixture.WaitUntilAsync(() => tab.Differences!.Tolerance == 100);
        Assert.Equal((0, "All differences are within the tolerance"), (tab.Differences.PixelCount, tab.SummaryText));
        Assert.False(tab.NextCommand.CanExecute(null));

        await tab.SwapCommand.ExecuteAsync(null);
        Assert.StartsWith("JPEG", tab.LeftFormat);
        Assert.Equal(100, tab.Differences.Tolerance);
    });

    [Fact]
    public Task TellsWhatCannotBeSeen() => WithPictures(
        () => (Save("a.png", DrawChart(true)), Save("b.png", data => data.SetQuery("/tEXt/{str=Description}", "New"), DrawChart(true))),
        async (window, tab, _) =>
        {
            Assert.Equal("The pictures look the same, but the files differ", tab.SummaryText);
            File.Copy(tab.LeftPath, tab.RightPath, overwrite: true);
            File.SetLastWriteTimeUtc(tab.RightPath, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            await tab.CheckForExternalChangesAsync();
            Assert.True(tab.IsOutdated);
            await tab.CompareCommand.ExecuteAsync(null);
            Assert.Equal((false, "The files are identical"), (tab.IsOutdated, tab.SummaryText));

            tab.RightPath = NoFile.Path;
            await tab.CompareCommand.ExecuteAsync(null);
            Assert.Equal("The picture exists only on the left", tab.SummaryText);
            await WpfFixture.SettleAsync();
            WpfFixture.Capture(window, "picture-one-side");
        });

    [Fact]
    public Task ComparesPicturesOfDifferentSizes() => WithPictures(() => (Save("a.png", DrawChart(true)), Save("b.png", DrawChart(true, 700, 620))), (window, tab, _) =>
    {
        Assert.Equal((900, 620), (tab.Session!.Diff.Width, tab.Session.Diff.Height));
        Assert.Contains("differ", tab.SummaryText);
        tab.SetPointer((899, 10));
        Assert.EndsWith("| –   Difference 255", tab.PositionText);
        WpfFixture.Capture(window, "picture-sizes");
        return Task.CompletedTask;
    });

    [Fact]
    public Task ShowsAllPages() => WithPictures(
        () => (Save("a.tif", DrawChart(false), DrawChart(false)), Save("b.tif", DrawChart(false), DrawChart(true), DrawChart(true))),
        async (_, tab, _) =>
        {
            Assert.Equal(["Page 1", "Page 2", "Page 3"], tab.Pages);
            Assert.Equal("The pictures look the same, but the files differ", tab.SummaryText);
            tab.Page = 1;
            await WpfFixture.WaitUntilAsync(() => tab.Session!.Page == 1 && !tab.IsBusy);
            Assert.Contains("in 2 areas", tab.SummaryText);
            tab.Page = 2;
            await WpfFixture.WaitUntilAsync(() => tab.Session!.Page == 2 && !tab.IsBusy);
            Assert.Equal("The page exists only on the right", tab.SummaryText);
        });

    [Fact]
    public Task TurnsPhotosTheRightWayUp() => WithPictures(
        () => (Save("a.jpg", data => data.SetQuery("/app1/ifd/{ushort=274}", (ushort)6), DrawChart(true)), Save("b.jpg", DrawChart(true))),
        (_, tab, _) =>
        {
            Assert.StartsWith("JPEG  600 × 900", tab.LeftFormat);
            Assert.StartsWith("JPEG  900 × 600", tab.RightFormat);
            return Task.CompletedTask;
        });

    [Fact]
    public Task ShowsTheBytesOfDamagedPictures() => ShowAsync(async (_, viewModel) =>
    {
        string damaged = Path.Combine(Folder, "damaged.png"), good = Save("good.png", DrawChart(true));
        File.WriteAllBytes(damaged, [.. File.ReadAllBytes(good).Take(20), .. new byte[500]]);
        viewModel.Open(damaged, good);
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is HexCompareViewModel { HasSession: true, IsBusy: false });
        Assert.Equal("Windows cannot read damaged.png as a picture. The bytes are shown instead.", viewModel.SelectedTab!.Notice);
        Assert.Empty(Dialogs.Errors);

        // Pictures can also be compared byte by byte on purpose, and back.
        viewModel.SelectedTab.LeftPath = good;
        viewModel.SelectedTab.FileView = TabKind.Image;
        await WpfFixture.WaitUntilAsync(() => viewModel.SelectedTab is ImageCompareViewModel { HasSession: true, IsBusy: false });
    });

    private static void Click(ImageSurface surface, Point point)
    {
        surface.Press(point, 1);
        surface.Release(point);
    }
}
