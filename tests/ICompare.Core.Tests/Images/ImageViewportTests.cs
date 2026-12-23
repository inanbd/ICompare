using ICompare.Core.Images;

namespace ICompare.Core.Tests.Images;

public class ImageViewportTests
{
    private static ImageViewport Create(int width, int height)
    {
        var viewport = new ImageViewport();
        viewport.SetImage(width, height);
        viewport.SetView(800, 600);
        return viewport;
    }

    [Theory]
    [InlineData(1600, 600, 0.5)]
    [InlineData(400, 2400, 0.25)]
    [InlineData(500, 300, 1)]
    [InlineData(32, 32, 16)]
    [InlineData(200, 250, 2)]
    public void ShowsTheWholePictureAtFirst(int width, int height, double zoom)
    {
        var viewport = Create(width, height);
        Assert.Equal((zoom, true), (viewport.Zoom, viewport.IsFit));
        Assert.Equal(((800 - width * zoom) / 2, (600 - height * zoom) / 2), viewport.Origin);
        viewport.SetView(80, 60);
        Assert.True(viewport.Zoom < zoom);
        viewport.SetView(800, 600);
        Assert.Equal(zoom, viewport.Zoom);
    }

    [Fact]
    public void KeepsThePointUnderTheMouse()
    {
        var viewport = Create(4000, 3000);
        viewport.ZoomTo(1, 300, 200);
        var before = viewport.ToImage(300, 200);
        viewport.ZoomTo(3, 300, 200);
        var after = viewport.ToImage(300, 200);
        Assert.Equal((before.X, before.Y), (after.X, after.Y), new Close());
        Assert.False(viewport.IsFit);
        viewport.ZoomTo(1000, 0, 0);
        Assert.Equal(ImageViewport.MaxZoom, viewport.Zoom);
    }

    [Fact]
    public void DoesNotMoveThePictureAway()
    {
        var viewport = Create(4000, 300);
        viewport.ZoomTo(1, 0, 0);
        viewport.Pan(500, 500);
        Assert.Equal((0, 150), viewport.Origin);
        viewport.Pan(-300, -500);
        Assert.Equal((-300, 150), viewport.Origin);
        viewport.Pan(-1e6, 0);
        Assert.Equal((800 - 4000, 150), viewport.Origin);
    }

    [Fact]
    public void ShowsAnArea()
    {
        // Tiny areas are enlarged, and those that are easy to see are only moved to the middle.
        var viewport = Create(4000, 3000);
        viewport.Show(new PixelArea(2000, 1000, 4, 4));
        Assert.Equal(16, viewport.Zoom);
        var (x, y) = viewport.ToImage(400, 300);
        Assert.Equal((2002, 1002), (x, y), new Close());
        viewport.ZoomTo(2, 400, 300);
        viewport.Show(new PixelArea(100, 1000, 100, 100));
        Assert.Equal(2, viewport.Zoom);
        Assert.Equal(0, viewport.Origin.X);
        viewport.Show(new PixelArea(0, 0, 4000, 3000));
        Assert.InRange(viewport.Zoom, 0.05, 0.2);
    }

    private sealed class Close : IEqualityComparer<(double, double)>
    {
        public bool Equals((double, double) x, (double, double) y) => Math.Abs(x.Item1 - y.Item1) < 1e-6 && Math.Abs(x.Item2 - y.Item2) < 1e-6;

        public int GetHashCode((double, double) value) => 0;
    }
}
