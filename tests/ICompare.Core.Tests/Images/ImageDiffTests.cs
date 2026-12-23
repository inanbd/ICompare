using ICompare.Core.Images;

namespace ICompare.Core.Tests.Images;

public class ImageDiffTests
{
    private const uint White = 0xFFFFFFFF;

    private static PixelImage Create(int width, int height, params (PixelArea Area, uint Color)[] shapes)
    {
        var pixels = new uint[width * height];
        Array.Fill(pixels, White);
        foreach (var (area, color) in shapes)
        {
            for (int y = area.Y; y < area.Bottom; y++) pixels.AsSpan(y * width + area.X, area.Width).Fill(color);
        }

        return new PixelImage(width, height, pixels);
    }

    [Fact]
    public void EqualPicturesHaveNoDifferences()
    {
        var found = ImageDiff.Create(Create(100, 50), Create(100, 50)).Find(0);
        Assert.Equal((0, 0), (found.PixelCount, found.Areas.Length));
    }

    [Fact]
    public void FindsAreasFromTopToBottom()
    {
        var left = Create(400, 300);
        var right = Create(400, 300, (new PixelArea(300, 200, 40, 30), 0xFFFF0000), (new PixelArea(10, 20, 5, 5), 0xFF00FF00), (new PixelArea(22, 20, 5, 5), 0xFF00FF00));
        var found = ImageDiff.Create(left, right).Find(0);

        // The two small squares are close to each other.
        Assert.Equal(40 * 30 + 50, found.PixelCount);
        Assert.Equal([new PixelArea(10, 20, 17, 5), new PixelArea(300, 200, 40, 30)], found.Areas.ToArray());
    }

    [Fact]
    public void IgnoresSmallDifferences()
    {
        var left = Create(50, 50);
        var right = Create(50, 50, (new PixelArea(0, 0, 10, 10), 0xFFFFFFF7), (new PixelArea(40, 40, 5, 5), 0xFFFFE0FF));
        var diff = ImageDiff.Create(left, right);
        Assert.Equal(125, diff.Find(0).PixelCount);
        Assert.Equal(125, diff.Find(7).PixelCount);
        Assert.Equal(25, diff.Find(8).PixelCount);
        Assert.Equal(0, diff.Find(31).PixelCount);
        Assert.Equal(1, ImageDiff.Create(Create(1, 1), Create(1, 1, (new PixelArea(0, 0, 1, 1), 0xFF000000))).Find(ImageDiff.MaxTolerance).PixelCount);
    }

    [Fact]
    public void WhatOnlyOnePictureCoversIsDifferent()
    {
        var diff = ImageDiff.Create(Create(100, 40), Create(60, 90));
        Assert.Equal((100, 90), (diff.Width, diff.Height));
        Assert.Equal(100 * 90 - 60 * 40, diff.Find(ImageDiff.MaxTolerance).PixelCount);
        Assert.Equal([new PixelArea(0, 0, 100, 90)], diff.Find(0).Areas.ToArray());
    }

    [Fact]
    public void AreasAreExactForRandomPixels()
    {
        var random = new Random(1);
        for (int round = 0; round < 30; round++)
        {
            int width = random.Next(1, 200), height = random.Next(1, 200);
            var changed = Enumerable.Range(0, random.Next(20)).Select(_ => (X: random.Next(width), Y: random.Next(height))).Distinct().ToList();
            var right = Create(width, height, [.. changed.Select(pixel => (new PixelArea(pixel.X, pixel.Y, 1, 1), 0xFF000000u))]);
            var found = ImageDiff.Create(Create(width, height), right).Find(0);
            Assert.Equal(changed.Count, found.PixelCount);
            Assert.Equal(changed.Count, changed.Count(pixel => found.Areas.Any(area => pixel.X >= area.X && pixel.X < area.Right && pixel.Y >= area.Y && pixel.Y < area.Bottom)));
            Assert.All(found.Areas, area => Assert.Contains(changed, pixel => pixel.X == area.X && pixel.Y < area.Bottom && pixel.Y >= area.Y));
        }
    }

    [Fact]
    public void PaintsDifferences()
    {
        var left = Create(3, 1, (new PixelArea(0, 0, 1, 1), 0xFF000000));
        var right = Create(3, 1, (new PixelArea(0, 0, 1, 1), 0xFF000000), (new PixelArea(2, 0, 1, 1), 0xFFFFFFF0));
        var diff = ImageDiff.Create(left, right);
        Assert.Equal([0u, 0u, 0x85850000u], diff.Paint(0, 0xFF0000));
        Assert.Equal([0u, 0u, 0u], diff.Paint(20, 0xFF0000));
        Assert.Equal((0, 15), (diff.GetLevel(0, 0), diff.GetLevel(2, 0)));
    }

    [Fact]
    public void ReadsColors()
    {
        var image = new PixelImage(2, 1, [0x80402000, 0xFF102030]);
        Assert.Equal(0x80804000u, image.GetColor(0, 0));
        Assert.Equal(0xFF102030u, image.GetColor(1, 0));
        Assert.Null(image.GetColor(2, 0));
        Assert.Null(image.GetColor(0, -1));
    }

    [Theory]
    [InlineData(1, "abc/def")]
    [InlineData(2, "cba/fed")]
    [InlineData(3, "fed/cba")]
    [InlineData(4, "def/abc")]
    [InlineData(5, "ad/be/cf")]
    [InlineData(6, "da/eb/fc")]
    [InlineData(7, "fc/eb/da")]
    [InlineData(8, "cf/be/ad")]
    public void TurnsPicturesTheRightWayUp(int orientation, string expected)
    {
        var image = new PixelImage(3, 2, [.. "abcdef".Select(letter => (uint)letter)]).Orient(orientation);
        Assert.Equal(expected, string.Join('/', image.Pixels.Chunk(image.Width).Select(row => string.Concat(row.Select(pixel => (char)pixel)))));
    }
}
