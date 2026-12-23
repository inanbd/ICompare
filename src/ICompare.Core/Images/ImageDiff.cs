using System.Collections.Immutable;

namespace ICompare.Core.Images;

/// <summary>
/// How much each pixel of two pictures differs. The pictures are laid on top of each other at the top left corner, and
/// what only one of them covers is different.
/// </summary>
public sealed class ImageDiff
{
    /// <summary>The largest useful tolerance. Black and white still differ with it.</summary>
    public const int MaxTolerance = 254;

    /// <summary>Changes that are closer to each other than one or two of these squares belong to the same area.</summary>
    private const int CellSize = 16;

    /// <summary>For each pixel, the difference of the colour channel that differs most.</summary>
    private readonly byte[] _levels;

    private ImageDiff(int width, int height, byte[] levels)
    {
        Width = width;
        Height = height;
        _levels = levels;
    }

    /// <summary>The size that holds both pictures.</summary>
    public int Width { get; }

    public int Height { get; }

    public static ImageDiff Create(PixelImage left, PixelImage right, CancellationToken cancellationToken = default)
    {
        int width = Math.Max(left.Width, right.Width), height = Math.Max(left.Height, right.Height);
        int sharedWidth = Math.Min(left.Width, right.Width), sharedHeight = Math.Min(left.Height, right.Height);
        var levels = new byte[checked(width * height)];
        Parallelism.For(height, cancellationToken, (y, _) =>
        {
            var row = levels.AsSpan((int)y * width, width);
            int shared = y < sharedHeight ? sharedWidth : 0;
            if (shared > 0)
            {
                var leftRow = left.Pixels.AsSpan((int)y * left.Width, shared);
                var rightRow = right.Pixels.AsSpan((int)y * right.Width, shared);
                int x = leftRow.CommonPrefixLength(rightRow);
                for (; x < shared; x++)
                {
                    if (leftRow[x] != rightRow[x]) row[x] = GetLevel(leftRow[x], rightRow[x]);
                }
            }

            row[shared..].Fill(255);
        });
        return new ImageDiff(width, height, levels);
    }

    /// <summary>Finds the pixels that differ by more than a tolerance.</summary>
    public ImageDifferences Find(int tolerance, CancellationToken cancellationToken = default)
    {
        // Each square knows the bounds of the differences in it. Joined squares then give exact areas.
        int columns = (Width + CellSize - 1) / CellSize, rows = (Height + CellSize - 1) / CellSize;
        var cells = new PixelArea[columns * rows];
        long count = 0;
        Parallelism.For(rows, cancellationToken, (row, _) =>
        {
            long found = 0;
            for (int y = (int)row * CellSize; y < Math.Min(Height, (int)(row + 1) * CellSize); y++)
            {
                var levels = _levels.AsSpan(y * Width, Width);
                for (int x = 0; ;)
                {
                    int next = levels[x..].IndexOfAnyInRange((byte)(tolerance + 1), byte.MaxValue);
                    if (next < 0) break;
                    x += next;
                    found++;
                    ref var cell = ref cells[(int)row * columns + x / CellSize];
                    var pixel = new PixelArea(x, y, 1, 1);
                    cell = cell.Width == 0 ? pixel : cell.Union(pixel);
                    x++;
                }
            }

            Interlocked.Add(ref count, found);
        });
        return new ImageDifferences(tolerance, count, JoinCells(cells, columns, rows));
    }

    /// <summary>Paints the differences on a transparent background, the larger the stronger.</summary>
    /// <param name="color">0xRRGGBB</param>
    /// <returns>Pixels like those of a <see cref="PixelImage"/>.</returns>
    public uint[] Paint(int tolerance, uint color)
    {
        // Even the smallest difference has to stand out.
        var colors = new uint[256];
        for (uint level = (uint)tolerance + 1; level < colors.Length; level++)
        {
            uint alpha = 128 + level * 96 / 255;
            colors[level] = alpha << 24 | Fade(color >> 16, alpha) << 16 | Fade(color >> 8, alpha) << 8 | Fade(color, alpha);
        }

        var pixels = new uint[_levels.Length];
        Parallelism.For(Height, default, (row, _) =>
        {
            var levels = _levels.AsSpan((int)row * Width, Width);
            var output = pixels.AsSpan((int)row * Width, Width);
            for (int x = 0; x < levels.Length; x++) output[x] = colors[levels[x]];
        });
        return pixels;

        static uint Fade(uint channel, uint alpha) => (channel & 0xFF) * alpha / 255;
    }

    /// <summary>How much a pixel differs, from 0 to 255.</summary>
    public int GetLevel(int x, int y) => _levels[y * Width + x];

    private static byte GetLevel(uint left, uint right)
    {
        int level = 0;
        for (int shift = 0; shift < 32; shift += 8) level = Math.Max(level, Math.Abs((int)(left >> shift & 0xFF) - (int)(right >> shift & 0xFF)));
        return (byte)level;
    }

    /// <summary>Joins neighbouring squares with differences, also at the corners. Returns the areas from top to bottom.</summary>
    private static ImmutableArray<PixelArea> JoinCells(PixelArea[] cells, int columns, int rows)
    {
        var areas = new List<PixelArea>();
        var open = new Stack<int>();
        for (int start = 0; start < cells.Length; start++)
        {
            if (cells[start].Width == 0) continue;
            var area = cells[start];
            Take(start);
            while (open.TryPop(out int cell))
            {
                for (int row = Math.Max(0, cell / columns - 1); row <= Math.Min(rows - 1, cell / columns + 1); row++)
                {
                    for (int column = Math.Max(0, cell % columns - 1); column <= Math.Min(columns - 1, cell % columns + 1); column++)
                    {
                        int neighbour = row * columns + column;
                        if (cells[neighbour].Width == 0) continue;
                        area = area.Union(cells[neighbour]);
                        Take(neighbour);
                    }
                }
            }

            areas.Add(area);
        }

        return [.. areas.OrderBy(area => area.Y).ThenBy(area => area.X)];

        void Take(int cell)
        {
            cells[cell] = default;
            open.Push(cell);
        }
    }
}

/// <param name="Tolerance">Pixels that differ by no more than this count as equal.</param>
/// <param name="PixelCount">How many pixels differ.</param>
/// <param name="Areas">Where they are. Changes close to each other are in the same area.</param>
public sealed record ImageDifferences(int Tolerance, long PixelCount, ImmutableArray<PixelArea> Areas);
