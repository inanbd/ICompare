using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ICompare.App.Imaging;
using ICompare.Core.Images;
using ICompare.Core.Reports;

namespace ICompare.App.Reports;

/// <summary>Puts two pictures and their differences in a report.</summary>
internal static class PictureReport
{
    /// <summary>Larger pictures are made smaller, so that the report can still be sent.</summary>
    private const double MaxPixels = 12_000_000;

    /// <summary>More frames than this would hide the picture.</summary>
    private const int MaxFrames = 200;

    private const int Quality = 92;

    private static readonly Brush Frame = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0x00, 0xA0)));

    /// <param name="highlight">The differences, painted in a strong colour on nothing.</param>
    public static IReadOnlyList<ReportPart> Create(PicturePair pair, ImageDifferences differences, BitmapSource highlight, CancellationToken cancellationToken)
    {
        var parts = new List<ReportPart>();
        Add("Left", pair.Left);
        Add("Right", pair.Right);
        cancellationToken.ThrowIfCancellationRequested();
        if (pair.Left.Bitmap is not null && pair.Right.Bitmap is not null && differences.PixelCount > 0)
            parts.Add(Paint("Differences", pair.Diff.Width, pair.Diff.Height, IsPhoto(pair.Left) || IsPhoto(pair.Right), DrawDifferences));
        return parts;

        void Add(string caption, Picture picture)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (picture.Bitmap is { } bitmap)
                parts.Add(Paint(caption, bitmap.PixelWidth, bitmap.PixelHeight, IsPhoto(picture), (context, _) => context.DrawImage(bitmap, new Rect(0, 0, bitmap.PixelWidth, bitmap.PixelHeight))));
        }

        // The picture itself is only there to show where the differences are.
        void DrawDifferences(DrawingContext context, double scale)
        {
            context.DrawRectangle(Brushes.White, null, new Rect(0, 0, pair.Diff.Width, pair.Diff.Height));
            context.PushOpacity(0.3);
            context.DrawImage(pair.Left.Bitmap, new Rect(0, 0, pair.Left.Bitmap!.PixelWidth, pair.Left.Bitmap.PixelHeight));
            context.Pop();
            context.DrawImage(highlight, new Rect(0, 0, highlight.PixelWidth, highlight.PixelHeight));

            // Nobody would find a single pixel without a frame around it.
            double width = Math.Max(1, Math.Max(pair.Diff.Width, pair.Diff.Height) / 500.0 / scale);
            var pen = Freeze(new Pen(Frame, width));
            foreach (var area in differences.Areas.Take(MaxFrames)) context.DrawRectangle(null, pen, Rect.Inflate(new Rect(area.X, area.Y, area.Width, area.Height), 3 * width, 3 * width));
        }
    }

    private static bool IsPhoto(Picture picture) => picture.IsOpaque && picture.Format.StartsWith("JPEG", StringComparison.Ordinal);

    private static ReportPicture Paint(string caption, int width, int height, bool isPhoto, Action<DrawingContext, double> draw)
    {
        double scale = Math.Min(1, Math.Sqrt(MaxPixels / ((double)width * height)));
        int newWidth = Math.Max(1, (int)(width * scale)), newHeight = Math.Max(1, (int)(height * scale));
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, scale < 1 ? BitmapScalingMode.HighQuality : BitmapScalingMode.NearestNeighbor);
        using (var context = visual.RenderOpen())
        {
            context.PushTransform(new ScaleTransform((double)newWidth / width, (double)newHeight / height));
            draw(context, scale);
        }

        var bitmap = new RenderTargetBitmap(newWidth, newHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        BitmapEncoder encoder = isPhoto ? new JpegBitmapEncoder { QualityLevel = Quality } : new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var data = new MemoryStream();
        encoder.Save(data);
        return new ReportPicture($"{caption}, {width} × {height}{(scale < 1 ? ", made smaller for this report" : "")}", data.ToArray(), newWidth, newHeight);
    }

    private static T Freeze<T>(T value) where T : Freezable
    {
        value.Freeze();
        return value;
    }
}
