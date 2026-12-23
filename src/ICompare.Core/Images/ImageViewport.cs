namespace ICompare.Core.Images;

/// <summary>The part of a picture that is visible, and how large it is shown.</summary>
public sealed class ImageViewport
{
    /// <summary>One pixel of the picture is never larger than this many pixels of the screen.</summary>
    public const double MaxZoom = 64;

    /// <summary>Pictures up to this size, such as icons, are enlarged to fill the view.</summary>
    private const int SmallSize = 256;

    // The point of the picture that is in the middle of the view.
    private double _centerX, _centerY;

    /// <summary>The size of the picture in pixels.</summary>
    public int ImageWidth { get; private set; }

    public int ImageHeight { get; private set; }

    /// <summary>The size of the view in pixels of the screen.</summary>
    public double ViewWidth { get; private set; }

    public double ViewHeight { get; private set; }

    /// <summary>How many pixels of the screen a pixel of the picture gets.</summary>
    public double Zoom { get; private set; } = 1;

    /// <summary>True as long as the whole picture is shown, also after the view changed its size.</summary>
    public bool IsFit { get; private set; } = true;

    /// <summary>Where the top left corner of the picture is in the view.</summary>
    public (double X, double Y) Origin => (ViewWidth / 2 - _centerX * Zoom, ViewHeight / 2 - _centerY * Zoom);

    public void SetImage(int width, int height)
    {
        if ((ImageWidth, ImageHeight) == (width, height)) return;
        (ImageWidth, ImageHeight) = (width, height);
        Fit();
    }

    public void SetView(double width, double height)
    {
        (ViewWidth, ViewHeight) = (width, height);
        if (IsFit) Fit();
        else Limit();
    }

    /// <summary>Shows the whole picture.</summary>
    public void Fit()
    {
        IsFit = true;
        Zoom = GetFitZoom();
        (_centerX, _centerY) = (ImageWidth / 2.0, ImageHeight / 2.0);
    }

    /// <summary>Changes the size and keeps one point of the view where it is.</summary>
    public void ZoomTo(double zoom, double viewX, double viewY)
    {
        var (x, y) = ToImage(viewX, viewY);
        IsFit = false;
        Zoom = Math.Clamp(zoom, Math.Min(GetFitZoom(), 1.0 / 16), MaxZoom);
        (_centerX, _centerY) = (x + (ViewWidth / 2 - viewX) / Zoom, y + (ViewHeight / 2 - viewY) / Zoom);
        Limit();
    }

    /// <summary>Moves the picture by a distance in pixels of the screen.</summary>
    public void Pan(double x, double y)
    {
        _centerX -= x / Zoom;
        _centerY -= y / Zoom;
        Limit();
    }

    /// <summary>Brings an area into the middle of the view. Changes the zoom only if the area would be too large or hard to see.</summary>
    public void Show(PixelArea area)
    {
        double fill = Math.Max(area.Width * Zoom / ViewWidth, area.Height * Zoom / ViewHeight);
        if (fill is < 0.04 or > 0.9)
        {
            double zoom = 0.4 * Math.Min(ViewWidth / area.Width, ViewHeight / area.Height);

            // Whole numbers keep all pixels the same size.
            zoom = zoom >= 1 ? Math.Floor(Math.Min(zoom, 16)) : zoom;
            if (fill < 0.04) zoom = Math.Max(zoom, Zoom);
            Zoom = zoom;
        }

        IsFit = false;
        (_centerX, _centerY) = (area.X + area.Width / 2.0, area.Y + area.Height / 2.0);
        Limit();
    }

    /// <summary>The point of the picture at a point of the view. It can be outside of the picture.</summary>
    public (double X, double Y) ToImage(double viewX, double viewY)
    {
        var (x, y) = Origin;
        return ((viewX - x) / Zoom, (viewY - y) / Zoom);
    }

    private double GetFitZoom()
    {
        if (ImageWidth == 0 || ImageHeight == 0 || ViewWidth <= 0 || ViewHeight <= 0) return 1;
        double zoom = Math.Min(ViewWidth / ImageWidth, ViewHeight / ImageHeight);
        if (zoom < 1) return zoom;
        return Math.Max(ImageWidth, ImageHeight) <= SmallSize ? Math.Min(Math.Floor(zoom), 16) : 1;
    }

    /// <summary>Does not let the picture be moved out of the view. A picture that is smaller than the view stays in the middle.</summary>
    private void Limit()
    {
        _centerX = LimitCenter(_centerX, ImageWidth, ViewWidth / Zoom);
        _centerY = LimitCenter(_centerY, ImageHeight, ViewHeight / Zoom);

        static double LimitCenter(double center, double size, double visible) =>
            size <= visible ? size / 2 : Math.Clamp(center, visible / 2, size - visible / 2);
    }
}
