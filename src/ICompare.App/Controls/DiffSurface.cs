using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using ICompare.Core;
using ICompare.Core.Diff;

namespace ICompare.App.Controls;

public sealed class CopyTextEventArgs(CompareSide side, long firstRow, long lastRow) : EventArgs
{
    public CompareSide Side { get; } = side;
    public long FirstRow { get; } = firstRow;
    public long LastRow { get; } = lastRow;
}

/// <summary>
/// Draws both files side by side in one element, so they can never scroll apart. Only visible rows are
/// read and drawn, which makes the size of the files irrelevant.
/// </summary>
public sealed class DiffSurface : DiffElement
{
    private const double FontSize = 13;
    private const double CenterWidth = 48;
    private const double GutterPadding = 8;
    private const double MarkWidth = 14;
    private const int MaxIrregularLength = 4000;

    private static readonly Typeface Typeface =
        new(new FontFamily("Cascadia Mono, Consolas, Courier New"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private static readonly Typeface IconTypeface =
        new(new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    public static readonly DependencyProperty HorizontalOffsetProperty = DependencyProperty.Register(
        nameof(HorizontalOffset), typeof(double), typeof(DiffSurface),
        new FrameworkPropertyMetadata(0.0,
            FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            null, (_, value) => Math.Max(0, Math.Floor((double)value))));

    public static readonly DependencyProperty SelectedRowProperty = DependencyProperty.Register(
        nameof(SelectedRow), typeof(long), typeof(DiffSurface),
        new FrameworkPropertyMetadata(0L,
            FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            (element, _) => ((DiffSurface)element).OnSelectedRowChanged()));

    public static readonly DependencyProperty CopyToLeftCommandProperty = DependencyProperty.Register(
        nameof(CopyToLeftCommand), typeof(ICommand), typeof(DiffSurface));

    public static readonly DependencyProperty CopyToRightCommandProperty = DependencyProperty.Register(
        nameof(CopyToRightCommand), typeof(ICommand), typeof(DiffSurface));

    private static readonly DependencyPropertyKey ViewportRowsKey = DependencyProperty.RegisterReadOnly(
        nameof(ViewportRows), typeof(double), typeof(DiffSurface), new PropertyMetadata(0.0));

    private static readonly DependencyPropertyKey MaxTopRowKey = DependencyProperty.RegisterReadOnly(
        nameof(MaxTopRow), typeof(double), typeof(DiffSurface), new PropertyMetadata(0.0));

    private static readonly DependencyPropertyKey ViewportColumnsKey = DependencyProperty.RegisterReadOnly(
        nameof(ViewportColumns), typeof(double), typeof(DiffSurface), new PropertyMetadata(0.0));

    private static readonly DependencyPropertyKey MaxHorizontalOffsetKey = DependencyProperty.RegisterReadOnly(
        nameof(MaxHorizontalOffset), typeof(double), typeof(DiffSurface), new PropertyMetadata(0.0));

    public static readonly DependencyProperty ViewportRowsProperty = ViewportRowsKey.DependencyProperty;
    public static readonly DependencyProperty MaxTopRowProperty = MaxTopRowKey.DependencyProperty;
    public static readonly DependencyProperty ViewportColumnsProperty = ViewportColumnsKey.DependencyProperty;
    public static readonly DependencyProperty MaxHorizontalOffsetProperty = MaxHorizontalOffsetKey.DependencyProperty;

    private DisplayRows? _rows;
    private long _anchorRow;
    private bool _extendingSelection;
    private int _longestLine;
    private double _charWidth;
    private double _rowHeight;
    private double _wheelRemainder;

    public DiffSurface()
    {
        Focusable = true;
        FocusVisualStyle = null;
        ClipToBounds = true;
        MeasureFont();
    }

    /// <summary>Raised when the user copies the selected lines.</summary>
    public event EventHandler<CopyTextEventArgs>? CopyTextRequested;

    /// <summary>Columns scrolled to the right, on both sides.</summary>
    public double HorizontalOffset
    {
        get => (double)GetValue(HorizontalOffsetProperty);
        set => SetValue(HorizontalOffsetProperty, value);
    }

    public long SelectedRow
    {
        get => (long)GetValue(SelectedRowProperty);
        set => SetValue(SelectedRowProperty, value);
    }

    public ICommand? CopyToLeftCommand
    {
        get => (ICommand?)GetValue(CopyToLeftCommandProperty);
        set => SetValue(CopyToLeftCommandProperty, value);
    }

    public ICommand? CopyToRightCommand
    {
        get => (ICommand?)GetValue(CopyToRightCommandProperty);
        set => SetValue(CopyToRightCommandProperty, value);
    }

    public double ViewportRows => (double)GetValue(ViewportRowsProperty);
    public double MaxTopRow => (double)GetValue(MaxTopRowProperty);
    public double ViewportColumns => (double)GetValue(ViewportColumnsProperty);
    public double MaxHorizontalOffset => (double)GetValue(MaxHorizontalOffsetProperty);

    /// <summary>The side that was clicked last. Copying text uses it.</summary>
    public CompareSide ActiveSide { get; private set; }

    private long RowCount => Session?.Rows.RowCount ?? 0;

    private double PixelsPerDip => VisualTreeHelper.GetDpi(this).PixelsPerDip;

    protected override void OnSessionChanged()
    {
        _rows = Session is null ? null : new DisplayRows(Session);
        _anchorRow = Math.Clamp(_anchorRow, 0, Math.Max(0, RowCount - 1));
        UpdateScrollRange();
        base.OnSessionChanged();
    }

    protected override double CoerceTopRow(double value) => Math.Clamp(Math.Floor(value), 0, MaxTopRow);

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        UpdateScrollRange();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        MeasureFont();
        UpdateScrollRange();
        InvalidateVisual();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private void MeasureFont()
    {
        // A long sample keeps the rounding error per column far below a pixel.
        var sample = Format(new string('0', 100), Brushes.Black);
        _charWidth = sample.Width / 100;
        _rowHeight = Math.Ceiling(sample.Height * 1.15);
    }

    private void UpdateScrollRange()
    {
        double visible = Math.Max(1, Math.Floor(ActualHeight / _rowHeight));
        SetValue(ViewportRowsKey, visible);
        SetValue(MaxTopRowKey, Math.Max(0, RowCount - visible));
        CoerceValue(TopRowProperty);
        UpdateHorizontalRange();
    }

    private void UpdateHorizontalRange()
    {
        double columns = Math.Max(1, Math.Floor(GetPane(CompareSide.Left).Text.Width / _charWidth) - 1);
        SetValue(ViewportColumnsKey, columns);
        SetValue(MaxHorizontalOffsetKey, Math.Max(0, _longestLine - columns));
    }

    private readonly record struct Pane(Rect Gutter, Rect Text);

    private Pane GetPane(CompareSide side)
    {
        int lines = Session is null ? 1 : Math.Max(Session.Left.LineCount, Session.Right.LineCount);
        double gutter = Math.Max(3, lines.ToString(CultureInfo.InvariantCulture).Length) * _charWidth + 2 * GutterPadding + MarkWidth;
        double width = Math.Max(0, Math.Floor((ActualWidth - CenterWidth) / 2));
        double left = side == CompareSide.Left ? 0 : width + CenterWidth;
        gutter = Math.Min(gutter, width);
        return new Pane(new Rect(left, 0, gutter, ActualHeight), new Rect(left + gutter, 0, width - gutter, ActualHeight));
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var colors = DiffColors.For(this);
        drawing.DrawRectangle(colors.Background, null, new Rect(RenderSize));
        if (Session is not { } session || _rows is null) return;

        var left = GetPane(CompareSide.Left);
        var right = GetPane(CompareSide.Right);
        double centerLeft = left.Text.Right;
        drawing.DrawRectangle(colors.Gutter, null, left.Gutter);
        drawing.DrawRectangle(colors.Gutter, null, new Rect(centerLeft, 0, CenterWidth, ActualHeight));
        drawing.DrawRectangle(colors.Gutter, null, right.Gutter);

        long first = (long)TopRow;
        long last = Math.Min(RowCount - 1, first + (long)Math.Ceiling(ActualHeight / _rowHeight));
        int longest = _longestLine;
        for (long index = first; index <= last; index++)
        {
            double y = (index - first) * _rowHeight;
            var row = _rows[index];
            DrawSide(drawing, colors, left, row.Row.Kind, row.Left, row.Row.LeftLine, CompareSide.Left, y);
            DrawSide(drawing, colors, right, row.Row.Kind, row.Right, row.Row.RightLine, CompareSide.Right, y);
            longest = Math.Max(longest, Math.Max(row.Left?.Text.Length ?? 0, row.Right?.Text.Length ?? 0));

            if (row.Row.Hunk >= 0 && session.Rows.GetHunkRow(row.Row.Hunk) == index)
            {
                DrawIcon(drawing, "\uE72A", colors.Accent, centerLeft + CenterWidth * 0.25, y); // Forward
                DrawIcon(drawing, "\uE72B", colors.Accent, centerLeft + CenterWidth * 0.75, y); // Back
            }
        }

        DrawSelection(drawing, colors, first, last);
        if (longest != _longestLine)
        {
            // Lines are measured as they come into view, so the scroll range grows while scrolling.
            _longestLine = longest;
            Dispatcher.BeginInvoke(UpdateHorizontalRange);
        }
    }

    private void DrawSide(
        DrawingContext drawing, DiffColors colors, Pane pane, RowKind kind, DisplayLine? line, int number, CompareSide side, double y)
    {
        var area = new Rect(pane.Text.X, y, pane.Text.Width, _rowHeight);
        if (line is null)
        {
            drawing.DrawRectangle(colors.Gap, null, area);
            return;
        }

        var background = kind switch
        {
            RowKind.Changed => colors.Changed,
            RowKind.LeftOnly => colors.LeftOnly,
            RowKind.RightOnly => colors.RightOnly,
            _ => null,
        };
        if (background is not null) drawing.DrawRectangle(background, null, area);

        var numberText = Format((number + 1).ToString(CultureInfo.InvariantCulture), colors.LineNumber);
        double textY = y + (_rowHeight - numberText.Height) / 2;
        drawing.PushClip(new RectangleGeometry(new Rect(pane.Gutter.X, y, pane.Gutter.Width, _rowHeight)));
        drawing.DrawText(numberText, new Point(pane.Gutter.Right - MarkWidth - GutterPadding - numberText.Width, textY));
        if (kind != RowKind.Equal)
        {
            // A sign as well as a colour, for people who cannot tell the colours apart.
            string sign = kind switch { RowKind.LeftOnly => "−", RowKind.RightOnly => "+", _ => "≠" };
            drawing.DrawText(Format(sign, colors.GetMark(kind)), new Point(pane.Gutter.Right - MarkWidth - 2, textY));
        }

        drawing.Pop();
        drawing.PushClip(new RectangleGeometry(area));
        DrawText(drawing, colors, line, pane.Text, y, textY);
        drawing.Pop();
    }

    private void DrawText(DrawingContext drawing, DiffColors colors, DisplayLine line, Rect area, double y, double textY)
    {
        double x = area.X + 4 - HorizontalOffset * _charWidth;
        if (line.IsUniform)
        {
            // Every character has the same width, so only the visible part of a long line is drawn.
            int start = Math.Min((int)HorizontalOffset, line.Text.Length);
            int end = Math.Min(line.Text.Length, start + (int)(area.Width / _charWidth) + 2);
            foreach (var span in line.Highlights)
            {
                int from = Math.Max(span.Start, start), to = Math.Min(span.End, end);
                if (from < to) drawing.DrawRectangle(colors.ChangedText, null, new Rect(x + from * _charWidth, y, (to - from) * _charWidth, _rowHeight));
            }

            if (start < end) drawing.DrawText(Format(line.Text[start..end], colors.Text), new Point(x + start * _charWidth, textY));
            return;
        }

        string visible = line.Text.Length <= MaxIrregularLength ? line.Text : line.Text[..MaxIrregularLength];
        var text = Format(visible, colors.Text);
        var origin = new Point(x, textY);
        foreach (var span in line.Highlights)
        {
            int to = Math.Min(span.End, visible.Length);
            if (span.Start >= to) continue;
            drawing.DrawGeometry(colors.ChangedText, null, text.BuildHighlightGeometry(origin, span.Start, to - span.Start));
        }

        drawing.DrawText(text, origin);
    }

    private void DrawSelection(DrawingContext drawing, DiffColors colors, long first, long last)
    {
        long from = Math.Max(first, Math.Min(_anchorRow, SelectedRow));
        long to = Math.Min(last, Math.Max(_anchorRow, SelectedRow));
        if (from <= to)
        {
            var pane = GetPane(ActiveSide);
            double top = (from - first) * _rowHeight, height = (to - from + 1) * _rowHeight;
            drawing.DrawRectangle(colors.Selection, null, new Rect(pane.Gutter.X, top, pane.Gutter.Width + pane.Text.Width, height));
        }

        int hunk = SelectedRow < RowCount ? Session!.Rows[SelectedRow].Hunk : -1;
        if (hunk < 0) return;

        // Frame the current difference across both sides.
        double hunkTop = (Session!.Rows.GetHunkRow(hunk) - first) * _rowHeight;
        double hunkBottom = hunkTop + Session.Rows.GetHunkRowCount(hunk) * _rowHeight;
        foreach (double edge in (ReadOnlySpan<double>)[hunkTop, hunkBottom - 1])
        {
            if (edge >= -1 && edge <= ActualHeight) drawing.DrawRectangle(colors.Accent, null, new Rect(0, edge, ActualWidth, 1));
        }
    }

    private void DrawIcon(DrawingContext drawing, string glyph, Brush brush, double centerX, double y)
    {
        var icon = new FormattedText(glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, IconTypeface, 11, brush, PixelsPerDip);
        drawing.DrawText(icon, new Point(centerX - icon.Width / 2, y + (_rowHeight - icon.Height) / 2));
    }

    private FormattedText Format(string text, Brush brush) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface, FontSize, brush, null, TextFormattingMode.Display, PixelsPerDip);

    private void OnSelectedRowChanged()
    {
        if (!_extendingSelection) _anchorRow = SelectedRow;

        // Leave some context above and below a row that has to be scrolled to.
        double margin = Math.Min(5, Math.Floor(ViewportRows / 4));
        if (SelectedRow < TopRow) TopRow = SelectedRow - margin;
        else if (SelectedRow > TopRow + ViewportRows - 1) TopRow = SelectedRow - ViewportRows + 1 + margin;
    }

    private void Select(long row, bool extend)
    {
        if (RowCount == 0) return;
        row = Math.Clamp(row, 0, RowCount - 1);
        _extendingSelection = extend;
        SelectedRow = row;
        _extendingSelection = false;
        if (!extend) _anchorRow = row;
        InvalidateVisual();
    }

    private long GetRow(Point position) => (long)TopRow + (long)Math.Floor(position.Y / _rowHeight);

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        e.Handled = true;
        var position = e.GetPosition(this);
        long row = GetRow(position);
        if (Session is null || row >= RowCount) return;

        double centerLeft = GetPane(CompareSide.Left).Text.Right;
        if (position.X >= centerLeft && position.X < centerLeft + CenterWidth)
        {
            int hunk = Session.Rows[row].Hunk;
            if (hunk < 0 || Session.Rows.GetHunkRow(hunk) != row) return;
            var command = position.X < centerLeft + CenterWidth / 2 ? CopyToRightCommand : CopyToLeftCommand;
            if (command?.CanExecute(hunk) == true) command.Execute(hunk);
            return;
        }

        ActiveSide = position.X < centerLeft ? CompareSide.Left : CompareSide.Right;
        Select(row, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        CaptureMouse();
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        Focus();
        var position = e.GetPosition(this);
        ActiveSide = position.X < ActualWidth / 2 ? CompareSide.Left : CompareSide.Right;
        long row = GetRow(position);
        bool inSelection = row >= Math.Min(_anchorRow, SelectedRow) && row <= Math.Max(_anchorRow, SelectedRow);
        if (!inSelection && row < RowCount) Select(row, false);
        else InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (IsMouseCaptured) Select(GetRow(e.GetPosition(this)), true);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        ReleaseMouseCapture();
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

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        bool control = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) || e.Handled) return;

        switch (e.Key)
        {
            case Key.Up: Select(SelectedRow - 1, shift); break;
            case Key.Down: Select(SelectedRow + 1, shift); break;
            case Key.PageUp: Select(SelectedRow - (long)ViewportRows, shift); break;
            case Key.PageDown: Select(SelectedRow + (long)ViewportRows, shift); break;
            case Key.Home when control: Select(0, shift); break;
            case Key.End when control: Select(RowCount - 1, shift); break;
            case Key.Home: HorizontalOffset = 0; break;
            case Key.End: HorizontalOffset = MaxHorizontalOffset; break;
            case Key.Left: ScrollHorizontally(-4); break;
            case Key.Right: ScrollHorizontally(4); break;
            case Key.A when control:
                Select(0, false);
                SelectAllFromFirst();
                break;
            case Key.C when control: RequestCopyText(); break;
            default: return;
        }

        e.Handled = true;
    }

    private void SelectAllFromFirst()
    {
        double top = TopRow;
        Select(RowCount - 1, true);
        TopRow = top;
    }

    public void RequestCopyText()
    {
        if (RowCount == 0) return;
        CopyTextRequested?.Invoke(this, new CopyTextEventArgs(ActiveSide, Math.Min(_anchorRow, SelectedRow), Math.Max(_anchorRow, SelectedRow)));
    }

    /// <summary>Lets screen readers read the current row.</summary>
    private sealed class Peer(DiffSurface owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Document;

        protected override string GetClassNameCore() => nameof(DiffSurface);

        protected override bool IsKeyboardFocusableCore() => true;

        protected override string GetNameCore()
        {
            if (owner._rows is null || owner.SelectedRow >= owner.RowCount) return "Comparison";
            var row = owner._rows[owner.SelectedRow];
            return row.Row.Kind switch
            {
                RowKind.Equal => $"Equal: {row.Left!.Text}",
                RowKind.LeftOnly => $"Left only: {row.Left!.Text}",
                RowKind.RightOnly => $"Right only: {row.Right!.Text}",
                _ => $"Changed. Left: {row.Left!.Text}. Right: {row.Right!.Text}",
            };
        }
    }
}
