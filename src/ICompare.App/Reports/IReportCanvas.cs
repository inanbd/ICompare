using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ICompare.Core.Reports;

namespace ICompare.App.Reports;

/// <summary>Something that the pages of a report can be drawn on.</summary>
internal interface IReportCanvas
{
    void FillRectangle(Color color, Rect area);

    void DrawText(Color color, GlyphRun text);

    void DrawPicture(ReportPicture picture, Rect area);
}

/// <summary>Draws with WPF, for printers.</summary>
internal sealed class DrawingCanvas(DrawingContext context) : IReportCanvas
{
    private static readonly Dictionary<Color, Brush> Brushes = [];

    public void FillRectangle(Color color, Rect area) => context.DrawRectangle(GetBrush(color), null, area);

    public void DrawText(Color color, GlyphRun text) => context.DrawGlyphRun(GetBrush(color), text);

    public void DrawPicture(ReportPicture picture, Rect area) => context.DrawImage(Decode(picture), area);

    public static BitmapSource Decode(ReportPicture picture)
    {
        var bitmap = BitmapDecoder.Create(new MemoryStream(picture.Data), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        bitmap.Freeze();
        return bitmap;
    }

    private static Brush GetBrush(Color color)
    {
        lock (Brushes)
        {
            if (Brushes.TryGetValue(color, out var known)) return known;
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return Brushes[color] = brush;
        }
    }
}
