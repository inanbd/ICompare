using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICompare.Core;
using ICompare.Core.Diff;
using ICompare.Core.Editing;

namespace ICompare.App.Controls;

/// <summary>
/// Draws both files side by side in one element, so they can never scroll apart. Only visible rows are
/// read and drawn, which makes the size of the files irrelevant. What keys do to the text is decided by
/// <see cref="TextEditor"/>; this class only translates positions on screen.
/// </summary>
public sealed class DiffSurface : DiffElement
{
    private const double FontSize = 13;
    private const double CenterWidth = 48;
    private const double GutterPadding = 8;
    private const double MarkWidth = 14;
    private const double TextMargin = 4;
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

    public static readonly DependencyProperty EditorProperty = DependencyProperty.Register(
        nameof(Editor), typeof(TextEditor), typeof(DiffSurface),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnEditorChanged));

    public static readonly DependencyProperty LeftMatchesProperty = DependencyProperty.Register(
        nameof(LeftMatches), typeof(SearchResult), typeof(DiffSurface),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RightMatchesProperty = DependencyProperty.Register(
        nameof(RightMatches), typeof(SearchResult), typeof(DiffSurface),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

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

    private readonly DrawingVisual _caret = new();
    private readonly DispatcherTimer _caretTimer = new();
    private readonly DispatcherTimer _dragTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private TextCompareSession? _shownSession;
    private RowMap? _shownRows;
    private TextSelection _shownSelection;
    private DisplayRows? _rows;
    private int _longestLine;
    private double _charWidth;
    private double _rowHeight;
    private double _wheelRemainder;
    private (long Row, int Index) _dragged;
    private bool _scrollWhenSized;

    public DiffSurface()
    {
        Focusable = true;
        FocusVisualStyle = null;
        ClipToBounds = true;
        AddVisualChild(_caret);
        _caretTimer.Tick += (_, _) => _caret.Opacity = 1 - _caret.Opacity;
        _dragTimer.Tick += (_, _) => ScrollWhileDragging();
        Unloaded += (_, _) =>
        {
            _caretTimer.Stop();
            _dragTimer.Stop();
        };
        MeasureFont();
    }

    /// <summary>Raised when the user double-clicks a row that stands for hidden lines.</summary>
    public event EventHandler<long>? HiddenLinesRequested;

    public TextEditor? Editor
    {
        get => (TextEditor?)GetValue(EditorProperty);
        set => SetValue(EditorProperty, value);
    }

    public SearchResult? LeftMatches
    {
        get => (SearchResult?)GetValue(LeftMatchesProperty);
        set => SetValue(LeftMatchesProperty, value);
    }

    public SearchResult? RightMatches
    {
        get => (SearchResult?)GetValue(RightMatchesProperty);
        set => SetValue(RightMatchesProperty, value);
    }

    /// <summary>Columns scrolled to the right, on both sides.</summary>
    public double HorizontalOffset
    {
        get => (double)GetValue(HorizontalOffsetProperty);
        set => SetValue(HorizontalOffsetProperty, value);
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

    private long RowCount => Session?.Rows.RowCount ?? 0;

    protected override int VisualChildrenCount => 1;

    protected override Visual GetVisualChild(int index) => _caret;

    private double PixelsPerDip => VisualTreeHelper.GetDpi(this).PixelsPerDip;

    protected override void OnSessionChanged()
    {
        Refresh();
        base.OnSessionChanged();
    }

    private static void OnEditorChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        var surface = (DiffSurface)element;
        if (e.OldValue is TextEditor old) old.Moved -= surface.OnCursorMoved;
        if (e.NewValue is not TextEditor current) return;
        current.Moved += surface.OnCursorMoved;
        surface.Refresh();
        surface._shownSelection = current.Selection;
        surface.ScrollToCaret();
    }

    private void OnCursorMoved(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(Editor?.Session, Session)) return;

        // Other rows with the same cursor mean that the text was compared again or lines were hidden. The
        // user may have scrolled away since, so follow the cursor only when it moved.
        bool hasOtherRows = Refresh();
        if (!hasOtherRows || Editor!.Selection != _shownSelection) ScrollToCaret();
        _shownSelection = Editor!.Selection;
        InvalidateVisual();
    }

    /// <summary>Picks up the session's current rows, keeping the same lines on screen. Returns false if nothing changed.</summary>
    private bool Refresh()
    {
        if (ReferenceEquals(_shownSession, Session) && ReferenceEquals(_shownRows, Session?.Rows)) return false;
        var (side, line, offset) = FindAnchor();
        if (!ReferenceEquals(_shownSession, Session)) _longestLine = 0;
        _shownSession = Session;
        _shownRows = Session?.Rows;
        _rows = Session is null ? null : new DisplayRows(Session);
        UpdateScrollRange();
        if (line >= 0) TopRow = Session!.Rows.GetRow(side, line) - offset;
        return true;
    }

    /// <summary>Picks a line that should stay where it is: the one with the cursor if it is visible, or else the first one.</summary>
    /// <returns>The line, or -1 if there is none, and how many rows it is below the top.</returns>
    private (CompareSide Side, int Line, double Offset) FindAnchor()
    {
        if (_shownRows is not { } rows || !ReferenceEquals(_shownSession, Session) || Editor is not { } editor) return (default, -1, 0);
        var side = editor.Side;
        double top = Math.Min(TopRow, rows.RowCount - 1);
        long row = Math.Min(rows.RowCount - 1, rows.GetRow(side, _shownSelection.Caret.Line));
        if (side != _shownSelection.Side || row < top || row >= top + ViewportRows || rows[row].GetLine(side) < 0)
        {
            row = rows.FindRowWithLine(side, (long)top, 1);
        }

        return row < 0 ? (side, -1, 0) : (side, rows[row].GetLine(side), row - top);
    }

    protected override double CoerceTopRow(double value) => Math.Clamp(Math.Floor(value), 0, MaxTopRow);

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        UpdateScrollRange();
        if (!_scrollWhenSized) return;
        _scrollWhenSized = false;
        ScrollToCaret();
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

        // The two properties are bound separately, so one can still belong to the previous comparison.
        var editor = ReferenceEquals(Editor?.Session, session) ? Editor : null;
        long first = (long)TopRow;
        long last = Math.Min(RowCount - 1, first + (long)Math.Ceiling(ActualHeight / _rowHeight));
        int longest = _longestLine;
        for (long index = first; index <= last; index++)
        {
            double y = (index - first) * _rowHeight;
            var row = _rows[index];
            if (row.Row.Kind == RowKind.Hidden)
            {
                DrawHiddenRow(drawing, colors, row.Row.HiddenLines, y);
                if (editor?.Row == index) drawing.DrawRectangle(colors.CurrentRow, null, new Rect(0, y, ActualWidth, _rowHeight));
                continue;
            }

            DrawSide(drawing, colors, left, row, CompareSide.Left, editor, index, y);
            DrawSide(drawing, colors, right, row, CompareSide.Right, editor, index, y);
            longest = Math.Max(longest, Math.Max(row.Left?.Text.Length ?? 0, row.Right?.Text.Length ?? 0));

            if (row.Row.Hunk >= 0 && session.Rows.GetHunkRow(row.Row.Hunk) == index)
            {
                DrawIcon(drawing, "\uE72A", colors.Accent, centerLeft + CenterWidth * 0.25, y); // Forward
                DrawIcon(drawing, "\uE72B", colors.Accent, centerLeft + CenterWidth * 0.75, y); // Back
            }
        }

        if (editor is not null) DrawHunkFrame(drawing, colors, editor.Row, first);
        DrawCaret(colors, editor);
        if (longest != _longestLine)
        {
            // Lines are measured as they come into view, so the scroll range grows while scrolling.
            _longestLine = longest;
            Dispatcher.BeginInvoke(UpdateHorizontalRange);
        }
    }

    private void DrawHiddenRow(DrawingContext drawing, DiffColors colors, int lines, double y)
    {
        drawing.DrawRectangle(colors.Gutter, null, new Rect(0, y, ActualWidth, _rowHeight));
        var text = Format($"⋯  {lines:N0} equal lines  (double-click to show all)", colors.LineNumber);
        text.MaxTextWidth = Math.Max(1, ActualWidth - 2 * GutterPadding);
        text.MaxLineCount = 1;
        text.Trimming = TextTrimming.CharacterEllipsis;
        drawing.DrawText(text, new Point(Math.Max(GutterPadding, (ActualWidth - text.Width) / 2), y + (_rowHeight - text.Height) / 2));
    }

    private void DrawSide(
        DrawingContext drawing, DiffColors colors, Pane pane, DisplayRow row, CompareSide side, TextEditor? editor, long index, double y)
    {
        var kind = row.Row.Kind;
        bool isCurrent = editor?.Row == index;
        var area = new Rect(pane.Text.X, y, pane.Text.Width, _rowHeight);
        if (row.GetLine(side) is not { } line)
        {
            drawing.DrawRectangle(colors.Gap, null, area);
            if (isCurrent) drawing.DrawRectangle(colors.CurrentRow, null, area);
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
        if (isCurrent) drawing.DrawRectangle(colors.CurrentRow, null, area);

        int number = row.Row.GetLine(side);
        var numberText = Format((number + 1).ToString(CultureInfo.InvariantCulture), isCurrent ? colors.Text : colors.LineNumber);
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
        DrawText(drawing, colors, line, side, number, editor?.Selection, area, textY);
        drawing.Pop();
    }

    private void DrawText(
        DrawingContext drawing, DiffColors colors, DisplayLine line, CompareSide side, int number, TextSelection? selection, Rect area, double textY)
    {
        var origin = new Point(GetTextX(side), textY);
        int visibleStart = 0, visibleEnd = Math.Min(line.Text.Length, MaxIrregularLength);
        if (line.IsUniform)
        {
            // Every character has the same width, so only the visible part of a long line is drawn.
            visibleStart = Math.Min((int)HorizontalOffset, line.Text.Length);
            visibleEnd = Math.Min(line.Text.Length, visibleStart + (int)(area.Width / _charWidth) + 2);
        }

        var text = visibleStart < visibleEnd ? Format(line.Text[visibleStart..visibleEnd], colors.Text) : null;
        foreach (var span in line.Highlights) Fill(colors.ChangedText, span);
        foreach (var match in GetMatches(side, number)) Fill(colors.Match, line.ToColumns(new TextSpan(match.Start, match.Length)));
        if (selection is { IsEmpty: false } selected && selected.Side == side && number >= selected.Start.Line && number <= selected.End.Line)
        {
            int from = number == selected.Start.Line ? selected.Start.Column : 0;
            int to = number == selected.End.Line ? selected.End.Column : line.Length;
            Fill(colors.Selection, line.ToColumns(new TextSpan(from, Math.Max(0, to - from))));
            if (number < selected.End.Line)
            {
                // Show that the line break is part of the selection.
                double end = origin.X + GetWidth(line, line.ToColumn(line.Length));
                drawing.DrawRectangle(colors.Selection, null, new Rect(end, area.Y, _charWidth / 2, _rowHeight));
            }
        }

        if (text is not null) drawing.DrawText(text, new Point(origin.X + visibleStart * _charWidth, textY));

        void Fill(Brush brush, TextSpan columns)
        {
            int from = Math.Max(columns.Start, visibleStart), to = Math.Min(columns.End, visibleEnd);
            if (from >= to) return;
            if (line.IsUniform)
            {
                drawing.DrawRectangle(brush, null, new Rect(origin.X + from * _charWidth, area.Y, (to - from) * _charWidth, _rowHeight));
            }
            else
            {
                drawing.DrawGeometry(brush, null, text!.BuildHighlightGeometry(origin, from, to - from));
            }
        }
    }

    private IEnumerable<TextMatch> GetMatches(CompareSide side, int line)
    {
        var result = side == CompareSide.Left ? LeftMatches : RightMatches;

        // After an edit the matches are at the wrong places until the next search is done.
        return result is not null && ReferenceEquals(result.Document, Session!.GetDocument(side)) ? result.GetMatches(line) : [];
    }

    /// <summary>Frames the current difference across both sides.</summary>
    private void DrawHunkFrame(DrawingContext drawing, DiffColors colors, long row, long first)
    {
        int hunk = row < RowCount ? Session!.Rows[row].Hunk : -1;
        if (hunk < 0) return;
        double top = (Session!.Rows.GetHunkRow(hunk) - first) * _rowHeight;
        double bottom = top + Session.Rows.GetHunkRowCount(hunk) * _rowHeight;
        foreach (double edge in (ReadOnlySpan<double>)[top, bottom - 1])
        {
            if (edge >= -1 && edge <= ActualHeight) drawing.DrawRectangle(colors.Accent, null, new Rect(0, edge, ActualWidth, 1));
        }
    }

    /// <summary>Draws the caret on its own, so that blinking does not redraw the text.</summary>
    private void DrawCaret(DiffColors colors, TextEditor? editor)
    {
        using var drawing = _caret.RenderOpen();
        if (editor is null || !IsKeyboardFocused) return;
        long row = Session!.Rows.GetRow(editor.Side, editor.Selection.Caret.Line);
        if (row < TopRow || row > TopRow + ViewportRows + 1 || row >= RowCount || _rows![row].GetLine(editor.Side) is not { } line) return;

        double x = GetTextX(editor.Side) + GetWidth(line, line.ToColumn(editor.Selection.Caret.Column));
        var area = GetPane(editor.Side).Text;
        if (x < area.X || x > area.Right) return;
        double width = Math.Max(1, SystemParameters.CaretWidth);
        drawing.DrawRectangle(colors.Text, null, new Rect(Math.Round(x), (row - TopRow) * _rowHeight + 1, width, _rowHeight - 2));

        // Keep it visible while the user types.
        _caret.Opacity = 1;
        if (_caretTimer.IsEnabled) StartBlinking();
    }

    private void StartBlinking()
    {
        // Windows returns 0xFFFFFFFF if the user turned blinking off, and 0 if there is no setting.
        uint time = GetCaretBlinkTime();
        _caretTimer.Stop();
        if (time is 0 or uint.MaxValue) return;
        _caretTimer.Interval = TimeSpan.FromMilliseconds(time);
        _caretTimer.Start();
    }

    [DllImport("user32.dll")]
    private static extern uint GetCaretBlinkTime();

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        StartBlinking();
        InvalidateVisual();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        _caretTimer.Stop();
        InvalidateVisual();
    }

    private void DrawIcon(DrawingContext drawing, string glyph, Brush brush, double centerX, double y)
    {
        var icon = new FormattedText(glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, IconTypeface, 11, brush, PixelsPerDip);
        drawing.DrawText(icon, new Point(centerX - icon.Width / 2, y + (_rowHeight - icon.Height) / 2));
    }

    private FormattedText Format(string text, Brush brush) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface, FontSize, brush, null, TextFormattingMode.Display, PixelsPerDip);

    /// <summary>Where the first character of every line on a side is drawn.</summary>
    private double GetTextX(CompareSide side) => GetPane(side).Text.X + TextMargin - HorizontalOffset * _charWidth;

    /// <summary>The distance from the start of a line to a column.</summary>
    private double GetWidth(DisplayLine line, int column) => line.IsUniform
        ? column * _charWidth
        : Format(line.Text[..Math.Min(column, MaxIrregularLength)], Brushes.Black).WidthIncludingTrailingWhitespace;

    private void ScrollToCaret()
    {
        if (Editor is not { } editor || _rows is null || editor.Row >= RowCount) return;
        if (ActualHeight == 0)
        {
            // The first comparison is ready before the element is shown for the first time.
            _scrollWhenSized = true;
            return;
        }

        // Scroll line by line when moving with the arrow keys, but show some context after a jump.
        long row = editor.Row;
        double distance = row < TopRow ? TopRow - row : row - (TopRow + ViewportRows - 1);
        double margin = distance <= 2 ? 0 : Math.Min(5, Math.Floor(ViewportRows / 4));
        if (row < TopRow) TopRow = row - margin;
        else if (distance > 0) TopRow = row - ViewportRows + 1 + margin;

        var caret = editor.Selection.Caret;
        if (_rows[row].GetLine(editor.Side) is not { } line || _rows[row].Row.GetLine(editor.Side) != caret.Line) return;
        double column = GetWidth(line, line.ToColumn(caret.Column)) / _charWidth;
        _longestLine = Math.Max(_longestLine, (int)Math.Ceiling(column));
        UpdateHorizontalRange();
        if (column < HorizontalOffset) HorizontalOffset = Math.Max(0, column - 8);
        else if (column > HorizontalOffset + ViewportColumns) HorizontalOffset = Math.Min(MaxHorizontalOffset, Math.Ceiling(column - ViewportColumns) + 8);
    }

    private long GetRow(Point position) =>
        Math.Clamp((long)TopRow + (long)Math.Floor(position.Y / _rowHeight), 0, Math.Max(0, RowCount - 1));

    /// <summary>The character boundary closest to a point, in the row at that height.</summary>
    internal int GetIndex(Point position, CompareSide side)
    {
        if (_rows![GetRow(position)].GetLine(side) is not { } line) return 0;
        double x = position.X - GetTextX(side);
        if (line.IsUniform) return line.ToIndex((int)Math.Round(x / _charWidth));

        int low = 0, high = Math.Min(line.Text.Length, MaxIrregularLength);
        while (low < high)
        {
            int middle = (low + high) / 2;
            if ((GetWidth(line, middle) + GetWidth(line, middle + 1)) / 2 < x) low = middle + 1;
            else high = middle;
        }

        return line.ToIndex(low);
    }

    /// <summary>The area of a character, for example to click it in a test.</summary>
    internal Rect GetCharacterArea(CompareSide side, int line, int index)
    {
        long row = Session!.Rows.GetRow(side, line);
        var display = _rows![row].GetLine(side)!;
        double start = GetWidth(display, display.ToColumn(index)), end = GetWidth(display, display.ToColumn(index + 1));
        return new Rect(GetTextX(side) + start, (row - TopRow) * _rowHeight, end - start, _rowHeight);
    }

    private CompareSide GetSide(Point position) =>
        position.X < GetPane(CompareSide.Left).Text.Right + CenterWidth / 2 ? CompareSide.Left : CompareSide.Right;

    private bool IsInCenter(Point position) =>
        position.X >= GetPane(CompareSide.Left).Text.Right && position.X < GetPane(CompareSide.Right).Gutter.X;

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        e.Handled = true;
        if (Press(e.GetPosition(this), e.ClickCount, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)))
        {
            CaptureMouse();
            _dragTimer.Start();
        }
    }

    /// <summary>Handles a click. Returns true if moving the mouse now selects text.</summary>
    internal bool Press(Point position, int clicks, bool extend)
    {
        if (Session is not { } session || Editor is not { } editor || position.Y >= (RowCount - TopRow) * _rowHeight) return false;
        long row = GetRow(position);
        if (session.Rows[row].Kind == RowKind.Hidden)
        {
            if (clicks == 2) HiddenLinesRequested?.Invoke(this, row);
            else editor.GoToRow(row);
            return false;
        }

        if (IsInCenter(position))
        {
            int hunk = session.Rows[row].Hunk;
            if (hunk < 0 || session.Rows.GetHunkRow(hunk) != row) return false;
            var command = GetSide(position) == CompareSide.Left ? CopyToRightCommand : CopyToLeftCommand;
            if (command?.CanExecute(hunk) == true) command.Execute(hunk);
            return false;
        }

        var side = GetSide(position);
        bool isGutter = position.X < GetPane(side).Text.X;
        _dragged = (row, GetIndex(position, side));
        editor.SetCaret(side, row, _dragged.Index, extend);
        if (extend || session.Rows[row].GetLine(side) < 0) return true;
        if (isGutter || clicks == 3) editor.SelectLine();
        else if (clicks == 2) editor.SelectWord();
        return clicks == 1 && !isGutter;
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        Focus();
        var position = e.GetPosition(this);
        if (Editor is not { } editor || RowCount == 0 || IsInCenter(position)) return;

        // Keep the selection if it was clicked, so that the menu applies to it.
        long row = GetRow(position);
        var side = GetSide(position);
        var clicked = new TextPosition(Session!.Rows[row].GetLine(side), GetIndex(position, side));
        var selection = editor.Selection;
        if (side != selection.Side || clicked < selection.Start || clicked > selection.End) editor.SetCaret(side, row, clicked.Column, false);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var position = e.GetPosition(this);
        if (IsMouseCaptured)
        {
            DragTo(position);
            return;
        }

        bool isText = !IsInCenter(position) && position.X >= GetPane(GetSide(position)).Text.X && position.Y < (RowCount - TopRow) * _rowHeight;
        Cursor = isText && Session!.Rows[GetRow(position)].Kind != RowKind.Hidden ? Cursors.IBeam : Cursors.Arrow;
    }

    /// <summary>Extends the selection to the mouse.</summary>
    internal void DragTo(Point position)
    {
        if (Editor is not { } editor || RowCount == 0) return;
        var target = (GetRow(position), GetIndex(position, editor.Side));

        // WPF also reports a move after every redraw.
        if (target == _dragged) return;
        _dragged = target;
        editor.SetCaret(editor.Side, target.Item1, target.Item2, extend: true);
    }

    /// <summary>Scrolls on while the mouse is held still outside the text.</summary>
    private void ScrollWhileDragging()
    {
        var position = Mouse.GetPosition(this);
        if (Editor is not null && !GetPane(Editor.Side).Text.Contains(position)) DragTo(position);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        ReleaseMouseCapture();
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

    protected override void OnTextInput(TextCompositionEventArgs e)
    {
        base.OnTextInput(e);

        // Shortcuts such as Ctrl+Enter also arrive here, as control characters.
        string text = string.Concat(e.Text.Where(c => !char.IsControl(c)));
        if (Editor is null || text.Length == 0) return;
        Editor.Type(text);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        bool control = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) || e.Handled || Editor is not { } editor) return;

        switch (e.Key)
        {
            case Key.Left: editor.MoveHorizontally(-1, control, shift); break;
            case Key.Right: editor.MoveHorizontally(1, control, shift); break;
            case Key.Up when control: TopRow--; break;
            case Key.Down when control: TopRow++; break;
            case Key.Up: editor.MoveVertically(-1, shift); break;
            case Key.Down: editor.MoveVertically(1, shift); break;
            case Key.PageUp when !control: MovePage(-1, shift); break;
            case Key.PageDown when !control: MovePage(1, shift); break;
            case Key.Home when control: editor.MoveToDocumentStart(shift); break;
            case Key.End when control: editor.MoveToDocumentEnd(shift); break;
            case Key.Home: editor.MoveToLineStart(shift); break;
            case Key.End: editor.MoveToLineEnd(shift); break;
            case Key.Back: editor.Delete(-1, control); break;
            case Key.Delete: editor.Delete(1, control); break;
            case Key.Enter when !control: editor.InsertNewLine(); break;

            // Shift+Tab still leaves the text, for people who use only the keyboard.
            case Key.Tab when !control && !shift: editor.InsertTab(); break;
            default: return;
        }

        e.Handled = true;
    }

    private void MovePage(int direction, bool extend)
    {
        TopRow += direction * ViewportRows;
        Editor!.MoveVertically(direction * (long)ViewportRows, extend);
    }

    /// <summary>Lets screen readers read the current row.</summary>
    private sealed class Peer(DiffSurface owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Document;

        protected override string GetClassNameCore() => nameof(DiffSurface);

        protected override bool IsKeyboardFocusableCore() => true;

        protected override string GetNameCore()
        {
            if (owner._rows is null || owner.Editor is not { } editor || editor.Row >= owner.RowCount) return "Comparison";
            var row = owner._rows[editor.Row];
            return row.Row.Kind switch
            {
                RowKind.Equal => $"Equal: {row.Left!.Text}",
                RowKind.LeftOnly => $"Left only: {row.Left!.Text}",
                RowKind.RightOnly => $"Right only: {row.Right!.Text}",
                RowKind.Hidden => $"{row.Row.HiddenLines} equal lines, not shown",
                _ => $"Changed. Left: {row.Left!.Text}. Right: {row.Right!.Text}",
            };
        }
    }
}
