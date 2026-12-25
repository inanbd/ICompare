using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ICompare.App.Controls;

/// <summary>
/// Base for lists that draw only the rows on screen, all of the same height. This keeps scrolling fast with
/// millions of rows. A scroll bar can be bound to the properties.
/// </summary>
public abstract class RowSurface : FrameworkElement
{
    /// <summary>Every character of these has the same width.</summary>
    internal const string CodeFonts = "Cascadia Mono, Consolas, Courier New";

    private const double FontSize = 13;

    private static readonly Typeface IconTypeface =
        new(new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    public static readonly DependencyProperty TopRowProperty = DependencyProperty.Register(
        nameof(TopRow), typeof(double), typeof(RowSurface),
        new FrameworkPropertyMetadata(0.0,
            FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            null, (element, value) => Math.Clamp(Math.Floor((double)value), 0, ((RowSurface)element).MaxTopRow)));

    public static readonly DependencyProperty HorizontalOffsetProperty = DependencyProperty.Register(
        nameof(HorizontalOffset), typeof(double), typeof(RowSurface),
        new FrameworkPropertyMetadata(0.0,
            FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            null, (_, value) => Math.Max(0, Math.Floor((double)value))));

    private static readonly DependencyPropertyKey ViewportRowsKey = DependencyProperty.RegisterReadOnly(
        nameof(ViewportRows), typeof(double), typeof(RowSurface), new PropertyMetadata(0.0));

    private static readonly DependencyPropertyKey MaxTopRowKey = DependencyProperty.RegisterReadOnly(
        nameof(MaxTopRow), typeof(double), typeof(RowSurface), new PropertyMetadata(0.0));

    private static readonly DependencyPropertyKey ViewportColumnsKey = DependencyProperty.RegisterReadOnly(
        nameof(ViewportColumns), typeof(double), typeof(RowSurface), new PropertyMetadata(0.0));

    private static readonly DependencyPropertyKey MaxHorizontalOffsetKey = DependencyProperty.RegisterReadOnly(
        nameof(MaxHorizontalOffset), typeof(double), typeof(RowSurface), new PropertyMetadata(0.0));

    private static readonly DependencyPropertyKey OverviewKey = DependencyProperty.RegisterReadOnly(
        nameof(Overview), typeof(Overview), typeof(RowSurface), new PropertyMetadata(null));

    public static readonly DependencyProperty ViewportRowsProperty = ViewportRowsKey.DependencyProperty;
    public static readonly DependencyProperty MaxTopRowProperty = MaxTopRowKey.DependencyProperty;
    public static readonly DependencyProperty ViewportColumnsProperty = ViewportColumnsKey.DependencyProperty;
    public static readonly DependencyProperty MaxHorizontalOffsetProperty = MaxHorizontalOffsetKey.DependencyProperty;
    public static readonly DependencyProperty OverviewProperty = OverviewKey.DependencyProperty;

    private readonly Typeface _typeface;
    private readonly DispatcherTimer _dragTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private double _wheelRemainder;
    private bool _scrollWhenSized;

    protected RowSurface(string fonts)
    {
        _typeface = new Typeface(new FontFamily(fonts), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        Focusable = true;
        FocusVisualStyle = null;
        ClipToBounds = true;
        DiffColors.RedrawOnChange(this);
        MeasureFont();

        // Goes on scrolling while the mouse is held still outside of the rows.
        _dragTimer.Tick += (_, _) => DragTo(Mouse.GetPosition(this));
        Unloaded += (_, _) => _dragTimer.Stop();
    }

    /// <summary>The first visible row. Always a whole number.</summary>
    public double TopRow
    {
        get => (double)GetValue(TopRowProperty);
        set => SetValue(TopRowProperty, value);
    }

    /// <summary>How many whole rows fit on screen.</summary>
    public double ViewportRows => (double)GetValue(ViewportRowsProperty);

    public double MaxTopRow => (double)GetValue(MaxTopRowProperty);

    /// <summary>Columns scrolled to the right.</summary>
    public double HorizontalOffset
    {
        get => (double)GetValue(HorizontalOffsetProperty);
        set => SetValue(HorizontalOffsetProperty, value);
    }

    public double ViewportColumns => (double)GetValue(ViewportColumnsProperty);

    public double MaxHorizontalOffset => (double)GetValue(MaxHorizontalOffsetProperty);

    /// <summary>False if rows always fit, so that there is no need for a scroll bar.</summary>
    public virtual bool HasHorizontalScrollBar => true;

    /// <summary>Where the differences are, for the strip next to the rows. Null if there is nothing to show.</summary>
    public Overview? Overview
    {
        get => (Overview?)GetValue(OverviewProperty);
        protected set => SetValue(OverviewKey, value);
    }

    protected abstract long RowCount { get; }

    /// <summary>The row that must be visible after moving with the keyboard.</summary>
    protected abstract long CurrentRow { get; }

    protected internal double RowHeight { get; private set; }

    protected double CharWidth { get; private set; }

    /// <summary>Space above the first row that does not scroll.</summary>
    protected virtual double HeaderHeight => 0;

    /// <summary>The height that rows can use.</summary>
    protected virtual double BodyHeight => ActualHeight - HeaderHeight;

    private double PixelsPerDip => VisualTreeHelper.GetDpi(this).PixelsPerDip;

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        UpdateScrollRange();
        if (!_scrollWhenSized) return;
        _scrollWhenSized = false;
        ScrollToCurrent();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        MeasureFont();
        UpdateScrollRange();
        InvalidateVisual();
    }

    private void MeasureFont()
    {
        // A long sample keeps the rounding error per column far below a pixel.
        var sample = Format(new string('0', 100), Brushes.Black);
        CharWidth = sample.Width / 100;
        RowHeight = Math.Ceiling(sample.Height * 1.15);
    }

    /// <summary>Must be called when the number of rows changed.</summary>
    protected virtual void UpdateScrollRange()
    {
        double visible = Math.Max(1, Math.Floor(BodyHeight / RowHeight));
        SetValue(ViewportRowsKey, visible);
        SetValue(MaxTopRowKey, Math.Max(0, RowCount - visible));
        CoerceValue(TopRowProperty);
    }

    /// <param name="viewport">How many columns are visible.</param>
    /// <param name="columns">How many there are.</param>
    protected void SetColumns(double viewport, double columns)
    {
        SetValue(ViewportColumnsKey, viewport);
        SetValue(MaxHorizontalOffsetKey, Math.Max(0, columns - viewport));
    }

    /// <summary>Scrolls the current row into view. Returns false if this has to wait until the element is shown.</summary>
    protected virtual bool ScrollToCurrent()
    {
        if (ActualHeight == 0)
        {
            // The first comparison is ready before the element is shown for the first time.
            _scrollWhenSized = true;
            return false;
        }

        // Scroll row by row when moving with the arrow keys, but show some context after a jump.
        long row = CurrentRow;
        double distance = row < TopRow ? TopRow - row : row - (TopRow + ViewportRows - 1);
        double margin = distance <= 2 ? 0 : Math.Min(5, Math.Floor(ViewportRows / 4));
        if (row < TopRow) TopRow = row - margin;
        else if (distance > 0) TopRow = row - ViewportRows + 1 + margin;
        return true;
    }

    /// <summary>The row at a height, or the closest one.</summary>
    protected long GetRow(Point position) =>
        Math.Clamp((long)TopRow + (long)Math.Floor((position.Y - HeaderHeight) / RowHeight), 0, Math.Max(0, RowCount - 1));

    protected bool IsBelowRows(Point position) => position.Y - HeaderHeight >= (RowCount - TopRow) * RowHeight;

    /// <summary>Where a row is drawn. Can be outside the element.</summary>
    protected double GetRowTop(double row) => HeaderHeight + (row - TopRow) * RowHeight;

    protected FormattedText Format(string text, Brush brush) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _typeface, FontSize, brush, null, TextFormattingMode.Display, PixelsPerDip);

    /// <summary>Draws a symbol from the Segoe icon fonts, centred in a row.</summary>
    protected void DrawIcon(DrawingContext drawing, string glyph, double size, Brush brush, double centerX, double y)
    {
        var icon = new FormattedText(glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, IconTypeface, size, brush, PixelsPerDip);
        drawing.DrawText(icon, new Point(centerX - icon.Width / 2, y + (RowHeight - icon.Height) / 2));
    }

    /// <summary>Draws a row that stands for others.</summary>
    /// <param name="text">What it stands for, like "20 equal lines".</param>
    protected void DrawHiddenRow(DrawingContext drawing, DiffColors colors, string text, Rect area)
    {
        const double padding = 8;
        drawing.DrawRectangle(colors.Gutter, null, area);
        var line = Format($"⋯  {text}  (double-click to show all)", colors.LineNumber);
        line.MaxTextWidth = Math.Max(1, area.Width - 2 * padding);
        line.MaxLineCount = 1;
        line.Trimming = TextTrimming.CharacterEllipsis;
        drawing.DrawText(line, new Point(area.X + Math.Max(padding, (area.Width - line.Width) / 2), area.Y + (RowHeight - line.Height) / 2));
    }

    /// <summary>Calls <see cref="DragTo"/> until the mouse button is released, also while the mouse is outside.</summary>
    protected void StartDragging()
    {
        CaptureMouse();
        _dragTimer.Start();
    }

    /// <summary>Extends the selection to the mouse. Also called while it does not move.</summary>
    protected internal virtual void DragTo(Point position)
    {
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragTimer.IsEnabled) DragTo(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragTimer.IsEnabled) ReleaseMouseCapture();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _dragTimer.Stop();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        e.Handled = true;

        // Touchpads send many small steps, so keep what is left after whole rows.
        int lines = SystemParameters.WheelScrollLines < 0 ? (int)ViewportRows : SystemParameters.WheelScrollLines;
        _wheelRemainder -= e.Delta / 120.0 * lines;
        double whole = Math.Truncate(_wheelRemainder);
        _wheelRemainder -= whole;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) ScrollHorizontally(whole * 2);
        else TopRow += whole;
    }

    private void ScrollHorizontally(double columns) => HorizontalOffset = Math.Clamp(HorizontalOffset + columns, 0, MaxHorizontalOffset);
}
