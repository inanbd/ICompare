using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ICompare.App.Imaging;
using ICompare.App.ViewModels;
using ICompare.Core;
using ICompare.Core.Images;

namespace ICompare.App.Controls;

/// <summary>Shows two pictures that are moved and enlarged together.</summary>
/// <remarks>Everything is measured in pixels of the screen, so that at 100% each pixel of a picture is exactly one of them.</remarks>
public sealed class ImageSurface : FrameworkElement
{
    public static readonly RoutedCommand ZoomInCommand = new(nameof(ZoomInCommand), typeof(ImageSurface));
    public static readonly RoutedCommand ZoomOutCommand = new(nameof(ZoomOutCommand), typeof(ImageSurface));
    public static readonly RoutedCommand FitCommand = new(nameof(FitCommand), typeof(ImageSurface));
    public static readonly RoutedCommand ActualSizeCommand = new(nameof(ActualSizeCommand), typeof(ImageSurface));

    public static readonly DependencyProperty PicturesProperty = DependencyProperty.Register(
        nameof(Pictures), typeof(PicturePair), typeof(ImageSurface), new PropertyMetadata(null, OnViewChanged));

    public static readonly DependencyProperty LayoutProperty = DependencyProperty.Register(
        nameof(Layout), typeof(PictureLayout), typeof(ImageSurface), new PropertyMetadata(PictureLayout.SideBySide, OnViewChanged));

    public static readonly DependencyProperty HighlightProperty = DependencyProperty.Register(
        nameof(Highlight), typeof(BitmapSource), typeof(ImageSurface), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty HighlightsDifferencesProperty = DependencyProperty.Register(
        nameof(HighlightsDifferences), typeof(bool), typeof(ImageSurface), new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DifferencesProperty = DependencyProperty.Register(
        nameof(Differences), typeof(ImageDifferences), typeof(ImageSurface), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AreaProperty = DependencyProperty.Register(
        nameof(Area), typeof(PixelArea?), typeof(ImageSurface), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnAreaChanged));

    private static readonly DependencyPropertyKey ZoomTextKey = DependencyProperty.RegisterReadOnly(
        nameof(ZoomText), typeof(string), typeof(ImageSurface), new PropertyMetadata(""));

    public static readonly DependencyProperty ZoomTextProperty = ZoomTextKey.DependencyProperty;

    private const double PaneGap = 12;
    private const double ZoomStep = 1.25;

    /// <summary>What changed must still be visible under the paint.</summary>
    private const double HighlightOpacity = 0.55;

    /// <summary>How far away from the line of the slider it can be grabbed.</summary>
    private const double GripSize = 8;

    /// <summary>With more areas than this, frames around them would only hide the picture.</summary>
    private const int MaxFrames = 1000;

    private static readonly Pen FramePen = CreatePen(Color.FromRgb(0xFF, 0x00, 0xA0), 1);
    private static readonly Pen CurrentFramePen = CreatePen(Color.FromRgb(0xFF, 0x00, 0xA0), 3);
    private static readonly Brush Checkerboard = CreateCheckerboard();

    private readonly ImageViewport _viewport = new();

    /// <summary>Where the line of the slider is, as a part of the width.</summary>
    private double _split = 0.5;

    // While a mouse button is down
    private Point? _dragged;
    private bool _dragsSplit, _hasMoved, _isPickingArea;

    public ImageSurface()
    {
        Focusable = true;
        ClipToBounds = true;
        DiffColors.RedrawOnChange(this);
        AddCommand(ZoomInCommand, () => ZoomBy(ZoomStep));
        AddCommand(ZoomOutCommand, () => ZoomBy(1 / ZoomStep));
        AddCommand(FitCommand, Fit);
        AddCommand(ActualSizeCommand, () => ZoomTo(1, Middle));
    }

    /// <summary>Raised when the mouse is over another pixel, and with null when it is over none.</summary>
    public event EventHandler<(int X, int Y)?>? PointerMoved;

    /// <summary>Raised when the user clicks a pixel.</summary>
    public event EventHandler<(int X, int Y)>? Picked;

    public PicturePair? Pictures
    {
        get => (PicturePair?)GetValue(PicturesProperty);
        set => SetValue(PicturesProperty, value);
    }

    public PictureLayout Layout
    {
        get => (PictureLayout)GetValue(LayoutProperty);
        set => SetValue(LayoutProperty, value);
    }

    /// <summary>The differences, painted on a transparent background.</summary>
    public BitmapSource? Highlight
    {
        get => (BitmapSource?)GetValue(HighlightProperty);
        set => SetValue(HighlightProperty, value);
    }

    public bool HighlightsDifferences
    {
        get => (bool)GetValue(HighlightsDifferencesProperty);
        set => SetValue(HighlightsDifferencesProperty, value);
    }

    public ImageDifferences? Differences
    {
        get => (ImageDifferences?)GetValue(DifferencesProperty);
        set => SetValue(DifferencesProperty, value);
    }

    /// <summary>The current difference. It is moved into the view when it changes.</summary>
    public PixelArea? Area
    {
        get => (PixelArea?)GetValue(AreaProperty);
        set => SetValue(AreaProperty, value);
    }

    /// <summary>The zoom in percent.</summary>
    public string ZoomText => (string)GetValue(ZoomTextProperty);

    internal ImageViewport Viewport => _viewport;

    private bool HasTwoPanes => Layout == PictureLayout.SideBySide;

    private double PixelsPerUnit => VisualTreeHelper.GetDpi(this).DpiScaleX;

    private double PixelWidth => Math.Round(ActualWidth * PixelsPerUnit);

    private double PixelHeight => Math.Round(ActualHeight * PixelsPerUnit);

    private double PaneWidth => HasTwoPanes ? Math.Max(1, Math.Floor((PixelWidth - PaneGap) / 2)) : PixelWidth;

    private Point Middle => new(PaneWidth / 2, PixelHeight / 2);

    private double SplitX => Math.Round(PixelWidth * _split);

    protected override AutomationPeer OnCreateAutomationPeer() => new SurfacePeer(this, Describe);

    /// <summary>The place in this element where the middle of a pixel is shown.</summary>
    internal Point GetPoint(CompareSide side, int x, int y)
    {
        var (left, top) = GetOrigin();
        double pane = HasTwoPanes && side == CompareSide.Right ? PaneWidth + PaneGap : 0;
        return new Point((pane + left + (x + 0.5) * _viewport.Zoom) / PixelsPerUnit, (top + (y + 0.5) * _viewport.Zoom) / PixelsPerUnit);
    }

    private static void OnViewChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        var surface = (ImageSurface)element;
        if (surface.Pictures is { } pictures) surface._viewport.SetImage(pictures.Diff.Width, pictures.Diff.Height);
        surface.UpdateViewport();
    }

    private static void OnAreaChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        var surface = (ImageSurface)element;
        if (e.NewValue is not PixelArea area || surface.PixelWidth == 0) return;

        // What the user clicked is visible already.
        if (!surface._isPickingArea) surface._viewport.Show(area);
        surface.OnMoved();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        UpdateViewport();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateViewport();
    }

    private void UpdateViewport()
    {
        if (PixelWidth > 0 && PixelHeight > 0) _viewport.SetView(PaneWidth, PixelHeight);
        OnMoved();
    }

    private void OnMoved()
    {
        SetValue(ZoomTextKey, $"{_viewport.Zoom * 100:0.#}%");

        // Enlarged pixels must stay sharp squares.
        RenderOptions.SetBitmapScalingMode(this, _viewport.Zoom >= 1 ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
        InvalidateVisual();
    }

    private void AddCommand(RoutedCommand command, Action execute) =>
        CommandBindings.Add(new CommandBinding(command, (_, _) => execute(), (_, e) => e.CanExecute = Pictures is not null));

    private void Fit()
    {
        _viewport.Fit();
        OnMoved();
    }

    /// <param name="point">What stays in its place, in pixels of the screen from the corner of a pane.</param>
    private void ZoomTo(double zoom, Point point)
    {
        _viewport.ZoomTo(zoom, point.X, point.Y);
        OnMoved();
    }

    private void ZoomBy(double factor, Point? point = null)
    {
        double zoom = _viewport.Zoom * factor;

        // Do not miss 100% by a little because of where the steps started.
        if ((_viewport.Zoom < 1 && zoom > 0.9) || (_viewport.Zoom > 1 && zoom < 1.1)) zoom = 1;
        ZoomTo(zoom, point ?? Middle);
    }

    private void Pan(double x, double y)
    {
        _viewport.Pan(x, y);
        OnMoved();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var colors = DiffColors.For(this);
        drawing.DrawRectangle(colors.Gutter, null, new Rect(RenderSize));
        if (Pictures is not { } pictures) return;

        drawing.PushTransform(new ScaleTransform(1 / PixelsPerUnit, 1 / PixelsPerUnit));
        var view = new Rect(0, 0, PixelWidth, PixelHeight);
        switch (Layout)
        {
            case PictureLayout.SideBySide:
                double width = PaneWidth;
                DrawPane(drawing, pictures.Left, new Rect(0, 0, width, PixelHeight), 0);
                DrawPane(drawing, pictures.Right, new Rect(width + PaneGap, 0, width, PixelHeight), width + PaneGap);
                drawing.DrawRectangle(colors.Background, null, new Rect(width, 0, PaneGap, PixelHeight));
                break;
            case PictureLayout.Slider:
                double split = SplitX;
                DrawPane(drawing, pictures.Left, new Rect(0, 0, split, PixelHeight), 0);
                DrawPane(drawing, pictures.Right, new Rect(split, 0, PixelWidth - split, PixelHeight), 0);
                drawing.DrawRectangle(colors.Accent, null, new Rect(split - 1, 0, 2, PixelHeight));
                drawing.DrawEllipse(colors.Accent, new Pen(colors.Background, 2), new Point(split, PixelHeight / 2), GripSize, GripSize);
                break;
            default:
                drawing.PushOpacity(0.25);
                DrawPicture(drawing, pictures.Left.Bitmap is null ? pictures.Right : pictures.Left, 0);
                drawing.Pop();
                DrawDifferences(drawing, 0, 1);
                break;
        }

        drawing.Pop();

        void DrawPane(DrawingContext output, Picture picture, Rect area, double left)
        {
            output.PushClip(new RectangleGeometry(area));
            DrawPicture(output, picture, left);
            if (HighlightsDifferences && pictures.Left.Bitmap is not null && pictures.Right.Bitmap is not null) DrawDifferences(output, left, HighlightOpacity);
            output.Pop();
        }
    }

    private void DrawPicture(DrawingContext drawing, Picture picture, double left)
    {
        if (picture.Bitmap is not { } bitmap) return;
        var area = GetArea(new PixelArea(0, 0, bitmap.PixelWidth, bitmap.PixelHeight), left);
        if (!picture.IsOpaque) drawing.DrawRectangle(Checkerboard, null, area);
        drawing.DrawImage(bitmap, area);
    }

    private void DrawDifferences(DrawingContext drawing, double left, double opacity)
    {
        if (Highlight is { } highlight)
        {
            drawing.PushOpacity(opacity);
            drawing.DrawImage(highlight, GetArea(new PixelArea(0, 0, highlight.PixelWidth, highlight.PixelHeight), left));
            drawing.Pop();
        }

        // Single pixels in a large picture could not be found without a frame.
        if (Differences is not { Areas: { Length: > 0 and <= MaxFrames } areas }) return;
        foreach (var area in areas)
        {
            bool isCurrent = area == Area;
            var frame = GetArea(area, left);
            frame.Inflate(isCurrent ? 5.5 : 4.5, isCurrent ? 5.5 : 4.5);
            drawing.DrawRectangle(null, isCurrent ? CurrentFramePen : FramePen, frame);
        }
    }

    private Rect GetArea(PixelArea area, double left)
    {
        var (x, y) = GetOrigin();
        double zoom = _viewport.Zoom;
        return new Rect(left + x + area.X * zoom, y + area.Y * zoom, area.Width * zoom, area.Height * zoom);
    }

    /// <summary>Where the pictures start in their panes. Whole pixels of the screen keep them sharp.</summary>
    private (double X, double Y) GetOrigin()
    {
        var (x, y) = _viewport.Origin;
        return (Math.Round(x), Math.Round(y));
    }

    /// <summary>Finds a point in a pane, in pixels of the screen.</summary>
    private Point ToPane(Point position)
    {
        var point = new Point(position.X * PixelsPerUnit, position.Y * PixelsPerUnit);
        if (HasTwoPanes && point.X >= PaneWidth + PaneGap / 2) point.X -= PaneWidth + PaneGap;
        return point;
    }

    private (int X, int Y) ToPixel(Point position)
    {
        var (x, y) = GetOrigin();
        var point = ToPane(position);
        return ((int)Math.Floor((point.X - x) / _viewport.Zoom), (int)Math.Floor((point.Y - y) / _viewport.Zoom));
    }

    private bool IsOverSplit(Point position) => Layout == PictureLayout.Slider && Math.Abs(position.X * PixelsPerUnit - SplitX) <= GripSize;

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (Pictures is null || e.Handled) return;
        ZoomBy(Math.Pow(ZoomStep, e.Delta / 120.0), ToPane(e.GetPosition(this)));
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        Press(e.GetPosition(this), e.ClickCount);
        if (_dragged is not null) CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var position = e.GetPosition(this);
        if (_dragged is not null) DragTo(position);
        Cursor = _dragsSplit || (_dragged is null && IsOverSplit(position)) ? Cursors.SizeWE : _hasMoved ? Cursors.ScrollAll : null;
        PointerMoved?.Invoke(this, Pictures is null ? null : ToPixel(position));
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        PointerMoved?.Invoke(this, null);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        Release(e.GetPosition(this));
        ReleaseMouseCapture();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        StopDragging();
    }

    internal void Press(Point position, int clicks)
    {
        if (Pictures is null) return;
        if (clicks == 2)
        {
            StopDragging();
            if (_viewport.IsFit) ZoomTo(1, ToPane(position));
            else Fit();
            return;
        }

        (_dragged, _dragsSplit, _hasMoved) = (position, IsOverSplit(position), false);
    }

    internal void DragTo(Point position)
    {
        if (_dragged is not { } last) return;
        var distance = position - last;
        if (!_hasMoved && Math.Abs(distance.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(distance.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        (_dragged, _hasMoved) = (position, true);
        if (_dragsSplit) MoveSplit(position.X / ActualWidth);
        else Pan(distance.X * PixelsPerUnit, distance.Y * PixelsPerUnit);
    }

    internal void Release(Point position)
    {
        bool isClick = _dragged is not null && !_hasMoved && !_dragsSplit;
        StopDragging();
        if (!isClick) return;
        _isPickingArea = true;
        Picked?.Invoke(this, ToPixel(position));
        _isPickingArea = false;
    }

    private void StopDragging() => (_dragged, _dragsSplit, _hasMoved) = (null, false, false);

    private void MoveSplit(double split)
    {
        _split = Math.Clamp(split, 0, 1);
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || Pictures is null || (Keyboard.Modifiers & ~ModifierKeys.Shift) != 0) return;
        bool movesSplit = Layout == PictureLayout.Slider && Keyboard.Modifiers == ModifierKeys.Shift;
        double step = PixelHeight / 10;
        e.Handled = true;
        switch (e.Key)
        {
            case Key.Left when movesSplit: MoveSplit(_split - 0.02); break;
            case Key.Right when movesSplit: MoveSplit(_split + 0.02); break;
            case Key.Left: Pan(step, 0); break;
            case Key.Right: Pan(-step, 0); break;
            case Key.Up: Pan(0, step); break;
            case Key.Down: Pan(0, -step); break;
            case Key.OemPlus or Key.Add: ZoomBy(ZoomStep); break;
            case Key.OemMinus or Key.Subtract: ZoomBy(1 / ZoomStep); break;
            case Key.D0 or Key.NumPad0: Fit(); break;
            case Key.D1 or Key.NumPad1: ZoomTo(1, Middle); break;
            default: e.Handled = false; break;
        }
    }

    /// <summary>Describes the current area for screen readers.</summary>
    private string Describe() => Area is { } area ? $"Difference at {area.X}, {area.Y}, {area.Width} by {area.Height} pixels" : "Pictures";

    private static Pen CreatePen(Color color, double thickness)
    {
        var pen = new Pen(new SolidColorBrush(color), thickness);
        pen.Freeze();
        return pen;
    }

    /// <summary>What is behind transparent pictures.</summary>
    private static DrawingBrush CreateCheckerboard()
    {
        const double size = 8;
        var squares = new GeometryGroup { Children = { new RectangleGeometry(new Rect(0, 0, size, size)), new RectangleGeometry(new Rect(size, size, size, size)) } };
        var drawing = new DrawingGroup
        {
            Children =
            {
                new GeometryDrawing(Brushes.White, null, new RectangleGeometry(new Rect(0, 0, 2 * size, 2 * size))),
                new GeometryDrawing(new SolidColorBrush(Color.FromRgb(0xDD, 0xDD, 0xDD)), null, squares),
            },
        };
        var brush = new DrawingBrush(drawing) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 2 * size, 2 * size), ViewportUnits = BrushMappingMode.Absolute };
        brush.Freeze();
        return brush;
    }
}
