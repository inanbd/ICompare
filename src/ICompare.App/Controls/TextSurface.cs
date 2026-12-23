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
/// Draws documents side by side in one element, so they can never scroll apart. Only visible rows are
/// read and drawn, which makes the size of the files irrelevant. What keys do to the text is decided by
/// <see cref="TextEditor"/>; this class only translates positions on screen.
/// </summary>
public abstract class TextSurface : RowSurface
{
    protected const double GutterPadding = 8;
    protected const double MarkWidth = 14;
    private const double TextMargin = 4;
    private const int MaxIrregularLength = 4000;

    public static readonly DependencyProperty HorizontalOffsetProperty = DependencyProperty.Register(
        nameof(HorizontalOffset), typeof(double), typeof(TextSurface),
        new FrameworkPropertyMetadata(0.0,
            FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            null, (_, value) => Math.Max(0, Math.Floor((double)value))));

    public static readonly DependencyProperty EditorProperty = DependencyProperty.Register(
        nameof(Editor), typeof(TextEditor), typeof(TextSurface),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnEditorChanged));

    public static readonly DependencyProperty MatchesProperty = DependencyProperty.Register(
        nameof(Matches), typeof(IReadOnlyDictionary<CompareSide, SearchResult>), typeof(TextSurface),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly DependencyPropertyKey ViewportColumnsKey = DependencyProperty.RegisterReadOnly(
        nameof(ViewportColumns), typeof(double), typeof(TextSurface), new PropertyMetadata(0.0));

    private static readonly DependencyPropertyKey MaxHorizontalOffsetKey = DependencyProperty.RegisterReadOnly(
        nameof(MaxHorizontalOffset), typeof(double), typeof(TextSurface), new PropertyMetadata(0.0));

    public static readonly DependencyProperty ViewportColumnsProperty = ViewportColumnsKey.DependencyProperty;
    public static readonly DependencyProperty MaxHorizontalOffsetProperty = MaxHorizontalOffsetKey.DependencyProperty;

    private readonly DrawingVisual _caret = new();
    private readonly DispatcherTimer _caretTimer = new();
    private readonly DispatcherTimer _dragTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private Band[] _bands = [];
    private ITextSession? _shownSession;
    private RowMap? _shownRows;
    private TextSelection _shownSelection;
    private DisplayRows? _rows;
    private int _longestLine;
    private (long Row, int Index) _dragged;

    protected TextSurface()
        : base("Cascadia Mono, Consolas, Courier New")
    {
        AddVisualChild(_caret);
        _caretTimer.Tick += (_, _) => _caret.Opacity = 1 - _caret.Opacity;
        _dragTimer.Tick += (_, _) => ScrollWhileDragging();
        Unloaded += (_, _) =>
        {
            _caretTimer.Stop();
            _dragTimer.Stop();
        };
    }

    /// <summary>Raised when the user double-clicks a row that stands for hidden lines.</summary>
    public event EventHandler<long>? HiddenLinesRequested;

    /// <summary>The documents to show, together with its cursor.</summary>
    public TextEditor? Editor
    {
        get => (TextEditor?)GetValue(EditorProperty);
        set => SetValue(EditorProperty, value);
    }

    /// <summary>What was found in each document. Documents without an entry have not been searched.</summary>
    public IReadOnlyDictionary<CompareSide, SearchResult>? Matches
    {
        get => (IReadOnlyDictionary<CompareSide, SearchResult>?)GetValue(MatchesProperty);
        set => SetValue(MatchesProperty, value);
    }

    /// <summary>Columns scrolled to the right, in all documents.</summary>
    public double HorizontalOffset
    {
        get => (double)GetValue(HorizontalOffsetProperty);
        set => SetValue(HorizontalOffsetProperty, value);
    }

    public double ViewportColumns => (double)GetValue(ViewportColumnsProperty);
    public double MaxHorizontalOffset => (double)GetValue(MaxHorizontalOffsetProperty);

    protected override long RowCount => Session?.Rows.RowCount ?? 0;

    protected override long CurrentRow => Editor?.Row ?? 0;

    protected ITextSession? Session => Editor?.Session;

    // The only child is the caret.
    protected override int VisualChildrenCount => 1;

    protected override Visual GetVisualChild(int index) => _caret;

    private static void OnEditorChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        var surface = (TextSurface)element;
        if (e.OldValue is TextEditor old) old.Moved -= surface.OnCursorMoved;
        if (e.NewValue is TextEditor current) current.Moved += surface.OnCursorMoved;
        surface.Refresh();
        surface._shownSelection = surface.Editor?.Selection ?? default;
        surface.ScrollToCurrent();
    }

    private void OnCursorMoved(object? sender, EventArgs e)
    {
        // Other rows with the same cursor mean that the text was compared again or lines were hidden. The
        // user may have scrolled away since, so follow the cursor only when it moved.
        bool hasOtherRows = Refresh();
        if (!hasOtherRows || Editor!.Selection != _shownSelection) ScrollToCurrent();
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

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    /// <summary>Describes a row for screen readers.</summary>
    protected abstract string Describe(DisplayRow row);

    protected override double BodyHeight => _bands.Length == 0 ? ActualHeight : _bands.Min(band => band.Area.Height);

    protected override void UpdateScrollRange()
    {
        _bands = ArrangeBands();
        base.UpdateScrollRange();
        UpdateHorizontalRange();
    }

    private void UpdateHorizontalRange()
    {
        double columns = _bands.SelectMany(band => band.Panes).Min(GetColumns);
        SetValue(ViewportColumnsKey, columns);
        SetValue(MaxHorizontalOffsetKey, Math.Max(0, _longestLine - columns));
    }

    /// <summary>How many characters fit into a pane.</summary>
    private double GetColumns(Pane pane) => Math.Max(1, Math.Floor(pane.Text.Width / CharWidth) - 1);

    /// <summary>The place of one document, with its line numbers in the gutter.</summary>
    protected readonly record struct Pane(CompareSide Side, Rect Gutter, Rect Text)
    {
        public Rect Area => Rect.Union(Gutter, Text);
    }

    /// <summary>Panes next to each other. All bands show the same rows.</summary>
    protected readonly record struct Band(Rect Area, Pane[] Panes);

    /// <summary>Finds a place for every document of the session, or of the ones to come.</summary>
    protected abstract Band[] ArrangeBands();

    /// <summary>Makes a pane whose gutter has room for the numbers of all lines.</summary>
    /// <param name="extraGutter">Space in the gutter before the numbers.</param>
    protected Pane CreatePane(CompareSide side, Rect area, double extraGutter = 0)
    {
        int lines = Session is not { } session ? 1 : session.Sides.Max(other => session.GetDocument(other).LineCount);
        double numbers = Math.Max(3, lines.ToString(CultureInfo.InvariantCulture).Length) * CharWidth;
        double gutter = Math.Min(extraGutter + numbers + 2 * GutterPadding + MarkWidth, area.Width);
        return new Pane(
            side, new Rect(area.X, area.Y, gutter, area.Height), new Rect(area.X + gutter, area.Y, area.Width - gutter, area.Height));
    }

    protected Pane GetPane(CompareSide side) => _bands.SelectMany(band => band.Panes).First(pane => pane.Side == side);

    protected Band? FindBand(Point position)
    {
        foreach (var band in _bands)
        {
            if (band.Area.Contains(position)) return band;
        }

        return null;
    }

    protected Pane? FindPane(Point position)
    {
        foreach (var pane in FindBand(position)?.Panes ?? [])
        {
            if (pane.Area.Contains(position)) return pane;
        }

        return null;
    }

    /// <summary>The row at a height in a band, or the closest one.</summary>
    protected long GetRow(Point position, Rect area) =>
        Math.Clamp((long)TopRow + (long)Math.Floor((position.Y - area.Y) / RowHeight), 0, Math.Max(0, RowCount - 1));

    private bool IsBelowRows(Point position, Rect area) => position.Y - area.Y >= (RowCount - TopRow) * RowHeight;

    /// <summary>The colour behind a line, or behind the gap where a document has none. Null for no colour.</summary>
    private protected abstract Brush? GetBackground(DiffColors colors, in DiffRow row, CompareSide side);

    /// <summary>The colour behind characters that differ.</summary>
    private protected abstract Brush GetHighlight(DiffColors colors, in DiffRow row, CompareSide side);

    /// <summary>A sign after the line number, for people who cannot tell the colours apart. Empty for none.</summary>
    private protected abstract (string Sign, Brush Brush) GetSign(DiffColors colors, in DiffRow row, CompareSide side);

    /// <summary>Draws what a row has besides its text.</summary>
    private protected abstract void DrawExtras(DrawingContext drawing, DiffColors colors, Band band, in DiffRow row, long index, double y);

    /// <summary>Handles a click outside the text and the line numbers. Returns false if there is nothing to click.</summary>
    protected abstract bool PressExtra(Point position, long row);

    /// <summary>True if the position is not for selecting text or lines.</summary>
    protected abstract bool IsExtra(Point position);

    protected override void OnRender(DrawingContext drawing)
    {
        var colors = DiffColors.For(this);
        drawing.DrawRectangle(colors.Background, null, new Rect(RenderSize));
        if (Editor is not { } editor || _rows is null) return;

        // After a change of size, WPF draws before it calls OnRenderSizeChanged.
        _bands = ArrangeBands();
        long first = (long)TopRow;
        int longest = _longestLine;
        foreach (var band in _bands)
        {
            drawing.PushClip(new RectangleGeometry(band.Area));
            drawing.DrawRectangle(colors.Gutter, null, band.Area);
            foreach (var pane in band.Panes) drawing.DrawRectangle(colors.Background, null, pane.Text);

            long last = Math.Min(RowCount - 1, first + (long)Math.Ceiling(band.Area.Height / RowHeight));
            for (long index = first; index <= last; index++)
            {
                double y = band.Area.Y + (index - first) * RowHeight;
                var row = _rows[index];
                if (row.Row.Kind == RowKind.Hidden)
                {
                    var area = new Rect(band.Area.X, y, band.Area.Width, RowHeight);
                    DrawHiddenRow(drawing, colors, row.Row.HiddenLines, area);
                    if (editor.Row == index) drawing.DrawRectangle(colors.CurrentRow, null, area);
                    continue;
                }

                foreach (var pane in band.Panes)
                {
                    DrawPane(drawing, colors, pane, row, editor, index, y);
                    longest = Math.Max(longest, row.GetLine(pane.Side)?.Text.Length ?? 0);
                }

                DrawExtras(drawing, colors, band, row.Row, index, y);
            }

            DrawHunkFrame(drawing, colors, band, editor.Row);
            drawing.Pop();
        }

        DrawCaret(colors, editor);
        if (longest != _longestLine)
        {
            // Lines are measured as they come into view, so the scroll range grows while scrolling.
            _longestLine = longest;
            Dispatcher.BeginInvoke(UpdateHorizontalRange);
        }
    }

    private void DrawHiddenRow(DrawingContext drawing, DiffColors colors, int lines, Rect area)
    {
        drawing.DrawRectangle(colors.Gutter, null, area);
        var text = Format($"⋯  {lines:N0} equal lines  (double-click to show all)", colors.LineNumber);
        text.MaxTextWidth = Math.Max(1, area.Width - 2 * GutterPadding);
        text.MaxLineCount = 1;
        text.Trimming = TextTrimming.CharacterEllipsis;
        drawing.DrawText(text, new Point(Math.Max(GutterPadding, (area.Width - text.Width) / 2), area.Y + (RowHeight - text.Height) / 2));
    }

    private void DrawPane(DrawingContext drawing, DiffColors colors, Pane pane, DisplayRow row, TextEditor editor, long index, double y)
    {
        bool isCurrent = editor.Row == index;
        var area = new Rect(pane.Text.X, y, pane.Text.Width, RowHeight);
        if (GetBackground(colors, row.Row, pane.Side) is { } background) drawing.DrawRectangle(background, null, area);
        if (isCurrent) drawing.DrawRectangle(colors.CurrentRow, null, area);
        if (row.GetLine(pane.Side) is not { } line) return;

        int number = row.Row.GetLine(pane.Side);
        var numberText = Format((number + 1).ToString(CultureInfo.InvariantCulture), isCurrent ? colors.Text : colors.LineNumber);
        double textY = y + (RowHeight - numberText.Height) / 2;
        drawing.PushClip(new RectangleGeometry(new Rect(pane.Gutter.X, y, pane.Gutter.Width, RowHeight)));
        drawing.DrawText(numberText, new Point(pane.Gutter.Right - MarkWidth - GutterPadding - numberText.Width, textY));
        var (sign, brush) = GetSign(colors, row.Row, pane.Side);
        if (sign.Length > 0) drawing.DrawText(Format(sign, brush), new Point(pane.Gutter.Right - MarkWidth - 2, textY));
        drawing.Pop();

        drawing.PushClip(new RectangleGeometry(area));
        DrawText(drawing, colors, line, GetHighlight(colors, row.Row, pane.Side), pane, number, editor.Selection, area, textY);
        drawing.Pop();
    }

    private void DrawText(
        DrawingContext drawing, DiffColors colors, DisplayLine line, Brush highlight, Pane pane, int number, TextSelection selection,
        Rect area, double textY)
    {
        var side = pane.Side;
        var origin = new Point(GetTextX(pane), textY);
        int visibleStart = 0, visibleEnd = Math.Min(line.Text.Length, MaxIrregularLength);
        if (line.IsUniform)
        {
            // Every character has the same width, so only the visible part of a long line is drawn.
            visibleStart = Math.Min((int)HorizontalOffset, line.Text.Length);
            visibleEnd = Math.Min(line.Text.Length, visibleStart + (int)(area.Width / CharWidth) + 2);
        }

        var text = visibleStart < visibleEnd ? Format(line.Text[visibleStart..visibleEnd], colors.Text) : null;
        foreach (var span in line.Highlights) Fill(highlight, span);
        foreach (var match in GetMatches(side, number)) Fill(colors.Match, line.ToColumns(new TextSpan(match.Start, match.Length)));
        if (!selection.IsEmpty && selection.Side == side && number >= selection.Start.Line && number <= selection.End.Line)
        {
            int from = number == selection.Start.Line ? selection.Start.Column : 0;
            int to = number == selection.End.Line ? selection.End.Column : line.Length;
            Fill(colors.Selection, line.ToColumns(new TextSpan(from, Math.Max(0, to - from))));
            if (number < selection.End.Line)
            {
                // Show that the line break is part of the selection.
                double end = origin.X + GetWidth(line, line.ToColumn(line.Length));
                drawing.DrawRectangle(colors.Selection, null, new Rect(end, area.Y, CharWidth / 2, RowHeight));
            }
        }

        if (text is not null) drawing.DrawText(text, new Point(origin.X + visibleStart * CharWidth, textY));

        void Fill(Brush brush, TextSpan columns)
        {
            int from = Math.Max(columns.Start, visibleStart), to = Math.Min(columns.End, visibleEnd);
            if (from >= to) return;
            if (line.IsUniform)
            {
                drawing.DrawRectangle(brush, null, new Rect(origin.X + from * CharWidth, area.Y, (to - from) * CharWidth, RowHeight));
            }
            else
            {
                drawing.DrawGeometry(brush, null, text!.BuildHighlightGeometry(origin, from, to - from));
            }
        }
    }

    // After an edit the matches are at the wrong places until the next search is done.
    private IEnumerable<TextMatch> GetMatches(CompareSide side, int line) =>
        Matches?.GetValueOrDefault(side) is { } result && ReferenceEquals(result.Document, Session!.GetDocument(side)) ? result.GetMatches(line) : [];

    /// <summary>Frames the current difference across all panes.</summary>
    private void DrawHunkFrame(DrawingContext drawing, DiffColors colors, Band band, long row)
    {
        var rows = Session!.Rows;
        int hunk = row < RowCount ? rows[row].Hunk : -1;
        if (hunk < 0) return;
        double top = band.Area.Y + (rows.GetHunkRow(hunk) - TopRow) * RowHeight;
        double bottom = top + rows.GetHunkRowCount(hunk) * RowHeight;
        foreach (double edge in (ReadOnlySpan<double>)[top, bottom - 1])
        {
            if (edge >= band.Area.Y - 1 && edge <= band.Area.Bottom) drawing.DrawRectangle(colors.Accent, null, new Rect(band.Area.X, edge, band.Area.Width, 1));
        }
    }

    /// <summary>Draws the caret on its own, so that blinking does not redraw the text.</summary>
    private void DrawCaret(DiffColors colors, TextEditor editor)
    {
        using var drawing = _caret.RenderOpen();
        if (!IsKeyboardFocused) return;
        long row = Session!.Rows.GetRow(editor.Side, editor.Selection.Caret.Line);
        if (row < TopRow || row > TopRow + ViewportRows + 1 || row >= RowCount || _rows![row].GetLine(editor.Side) is not { } line) return;

        var pane = GetPane(editor.Side);
        double x = GetTextX(pane) + GetWidth(line, line.ToColumn(editor.Selection.Caret.Column));
        double y = pane.Text.Y + (row - TopRow) * RowHeight;
        if (x < pane.Text.X || x > pane.Text.Right || y >= pane.Text.Bottom) return;
        double width = Math.Max(1, SystemParameters.CaretWidth);
        drawing.PushClip(new RectangleGeometry(pane.Text));
        drawing.DrawRectangle(colors.Text, null, new Rect(Math.Round(x), y + 1, width, RowHeight - 2));
        drawing.Pop();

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

    /// <summary>Where the first character of every line in a pane is drawn.</summary>
    private double GetTextX(Pane pane) => pane.Text.X + TextMargin - HorizontalOffset * CharWidth;

    /// <summary>The distance from the start of a line to a column.</summary>
    private double GetWidth(DisplayLine line, int column) => line.IsUniform
        ? column * CharWidth
        : Format(line.Text[..Math.Min(column, MaxIrregularLength)], Brushes.Black).WidthIncludingTrailingWhitespace;

    protected override bool ScrollToCurrent()
    {
        if (Editor is not { } editor || _rows is null || editor.Row >= RowCount || !base.ScrollToCurrent()) return false;

        var caret = editor.Selection.Caret;
        long row = editor.Row;
        if (_rows[row].GetLine(editor.Side) is not { } line || _rows[row].Row.GetLine(editor.Side) != caret.Line) return true;
        double column = GetWidth(line, line.ToColumn(caret.Column)) / CharWidth;
        _longestLine = Math.Max(_longestLine, (int)Math.Ceiling(column));
        UpdateHorizontalRange();
        double columns = GetColumns(GetPane(editor.Side));
        if (column < HorizontalOffset) HorizontalOffset = Math.Max(0, column - 8);
        else if (column > HorizontalOffset + columns) HorizontalOffset = Math.Min(MaxHorizontalOffset, Math.Ceiling(column - columns) + 8);
        return true;
    }

    /// <summary>The character boundary closest to a point, in the row at that height.</summary>
    private int GetIndex(Point position, Pane pane)
    {
        if (_rows![GetRow(position, pane.Text)].GetLine(pane.Side) is not { } line) return 0;
        double x = position.X - GetTextX(pane);
        if (line.IsUniform) return line.ToIndex((int)Math.Round(x / CharWidth));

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
        var pane = GetPane(side);
        return new Rect(GetTextX(pane) + start, pane.Text.Y + (row - TopRow) * RowHeight, end - start, RowHeight);
    }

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
    internal virtual bool Press(Point position, int clicks, bool extend)
    {
        if (Session is not { } session || Editor is not { } editor || FindBand(position) is not { } band) return false;
        if (IsBelowRows(position, band.Area)) return false;
        long row = GetRow(position, band.Area);
        if (session.Rows[row].Kind == RowKind.Hidden)
        {
            if (clicks == 2) HiddenLinesRequested?.Invoke(this, row);
            else editor.GoToRow(row);
            return false;
        }

        if (PressExtra(position, row) || IsExtra(position) || FindPane(position) is not { } pane) return false;
        bool isGutter = position.X < pane.Text.X;
        _dragged = (row, GetIndex(position, pane));
        editor.SetCaret(pane.Side, row, _dragged.Index, extend);
        if (extend || session.Rows[row].GetLine(pane.Side) < 0) return true;
        if (isGutter || clicks == 3) editor.SelectLine();
        else if (clicks == 2) editor.SelectWord();
        return clicks == 1 && !isGutter;
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        Focus();
        var position = e.GetPosition(this);
        if (Editor is not { } editor || IsExtra(position) || FindPane(position) is not { } pane) return;

        // Keep the selection if it was clicked, so that the menu applies to it.
        long row = GetRow(position, pane.Text);
        var clicked = new TextPosition(Session!.Rows[row].GetLine(pane.Side), GetIndex(position, pane));
        var selection = editor.Selection;
        if (pane.Side != selection.Side || clicked < selection.Start || clicked > selection.End) editor.SetCaret(pane.Side, row, clicked.Column, false);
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

        bool isText = Session is not null && FindPane(position) is { } pane && pane.Text.Contains(position)
            && !IsBelowRows(position, pane.Text) && Session.Rows[GetRow(position, pane.Text)].Kind != RowKind.Hidden;
        Cursor = isText ? Cursors.IBeam : GetExtraCursor(position);
    }

    /// <summary>The mouse cursor outside the text.</summary>
    protected virtual Cursor GetExtraCursor(Point position) => Cursors.Arrow;

    /// <summary>Extends the selection to the mouse.</summary>
    internal virtual void DragTo(Point position)
    {
        if (Editor is not { } editor || RowCount == 0) return;
        var pane = GetPane(editor.Side);
        var target = (GetRow(position, pane.Text), GetIndex(position, pane));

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

    protected override void ScrollHorizontally(double columns) => HorizontalOffset = Math.Clamp(HorizontalOffset + columns, 0, MaxHorizontalOffset);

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
    private sealed class Peer(TextSurface owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Document;

        protected override string GetClassNameCore() => owner.GetType().Name;

        protected override bool IsKeyboardFocusableCore() => true;

        protected override string GetNameCore()
        {
            if (owner._rows is null || owner.Editor is not { } editor || editor.Row >= owner.RowCount) return "Comparison";
            var row = owner._rows[editor.Row];
            return row.Row.Kind == RowKind.Hidden ? $"{row.Row.HiddenLines} equal lines, not shown" : owner.Describe(row);
        }
    }
}
