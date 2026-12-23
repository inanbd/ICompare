namespace ICompare.Core.Images;

/// <summary>A picture in memory.</summary>
/// <param name="pixels">
/// Rows from top to bottom, with 0xAARRGGBB for each pixel. The colours are multiplied by the opacity, so pixels that
/// cannot be seen are all the same.
/// </param>
public sealed class PixelImage(int width, int height, uint[] pixels)
{
    public int Width { get; } = width;

    public int Height { get; } = height;

    /// <summary>All pixels, row by row. They must not be changed.</summary>
    public uint[] Pixels { get; } = pixels.Length == (long)width * height ? pixels : throw new ArgumentException("The number of pixels does not match the size.");

    /// <summary>The colour of a pixel as it is stored in most files, without being multiplied, or null outside of the picture.</summary>
    public uint? GetColor(int x, int y)
    {
        if (x < 0 || y < 0 || x >= Width || y >= Height) return null;
        uint pixel = Pixels[(long)y * Width + x], alpha = pixel >> 24;
        if (alpha is 0 or 255) return pixel;
        return alpha << 24 | Restore(pixel >> 16) << 16 | Restore(pixel >> 8) << 8 | Restore(pixel);

        uint Restore(uint channel) => Math.Min(255, ((channel & 0xFF) * 255 + alpha / 2) / alpha);
    }

    /// <summary>Turns the picture the right way up. Cameras store how they were held instead of doing this themselves.</summary>
    /// <param name="orientation">The value from the Exif data of the file, from 1 (nothing to do) to 8.</param>
    public PixelImage Orient(int orientation)
    {
        if (orientation is < 2 or > 8) return this;
        bool swapsSides = orientation >= 5;
        var (width, height) = swapsSides ? (Height, Width) : (Width, Height);
        var pixels = new uint[Pixels.Length];
        Parallelism.For(height, default, (row, _) =>
        {
            int y = (int)row;
            for (int x = 0; x < width; x++)
            {
                var (sourceX, sourceY) = swapsSides ? (y, x) : (x, y);
                if (orientation is 2 or 3 or 7 or 8) sourceX = Width - 1 - sourceX;
                if (orientation is 3 or 4 or 6 or 7) sourceY = Height - 1 - sourceY;
                pixels[(long)y * width + x] = Pixels[(long)sourceY * Width + sourceX];
            }
        });
        return new PixelImage(width, height, pixels);
    }
}

/// <summary>A rectangle in a picture.</summary>
public readonly record struct PixelArea(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;

    public PixelArea Union(PixelArea other)
    {
        int x = Math.Min(X, other.X), y = Math.Min(Y, other.Y);
        return new PixelArea(x, y, Math.Max(Right, other.Right) - x, Math.Max(Bottom, other.Bottom) - y);
    }
}
