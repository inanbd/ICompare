using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICompare.Core;
using ICompare.Core.Checking;
using ICompare.Core.Diff;
using ICompare.Core.Editing;
using ICompare.Core.Syntax;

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

    /// <summary>So many characters of a wrong word are underlined.</summary>
    private const int MaxUnderlined = 60;

    /// <summary>In cells. Narrower panes cut lines off, instead of having one word in every row.</summary>
    private const int MinPartWidth = 12;

    public static readonly DependencyProperty EditorProperty = DependencyProperty.Register(
        nameof(Editor), typeof(TextEditor), typeof(TextSurface),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnEditorChanged));

    public static readonly DependencyProperty MatchesProperty = DependencyProperty.Register(
        nameof(Matches), typeof(IReadOnlyDictionary<CompareSide, SearchResult>), typeof(TextSurface),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SyntaxProperty = DependencyProperty.Register(
        nameof(Syntax), typeof(SyntaxHighlighter), typeof(TextSurface),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnSyntaxChanged));

    public static readonly DependencyProperty ProblemsProperty = DependencyProperty.Register(
        nameof(Problems), typeof(ProblemFinder), typeof(TextSurface),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnProblemsChanged));

    public static readonly DependencyProperty BreaksLinesProperty = DependencyProperty.Register(
        nameof(BreaksLines), typeof(bool), typeof(TextSurface),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, (element, _) => ((TextSurface)element).UpdateScrollRange()));

    private readonly DrawingVisual _caret = new();
    private readonly DispatcherTimer _caretTimer = new();
    private Band[] _bands = [];
    private ITextSession? _shownSession;
    private RowLayout? _layout;
    private TextSelection _shownSelection;
    private DisplayRows? _rows;
    private int _longestLine;
    private (long Position, int Index) _dragged;

    protected TextSurface()
        : base(CodeFonts)
    {
        AddVisualChild(_caret);
        _caretTimer.Tick += (_, _) => _caret.Opacity = 1 - _caret.Opacity;
        Unloaded += (_, _) => _caretTimer.Stop();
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

    /// <summary>What to show in colour. Null for plain text.</summary>
    public SyntaxHighlighter? Syntax
    {
        get => (SyntaxHighlighter?)GetValue(SyntaxProperty);
        set => SetValue(SyntaxProperty, value);
    }

    /// <summary>The mistakes to underline. Null for none.</summary>
    public ProblemFinder? Problems
    {
        get => (ProblemFinder?)GetValue(ProblemsProperty);
        set => SetValue(ProblemsProperty, value);
    }

    /// <summary>Shows long lines in several rows instead of cutting them off. Only for documents, which are not that large.</summary>
    public bool BreaksLines
    {
        get => (bool)GetValue(BreaksLinesProperty);
        set => SetValue(BreaksLinesProperty, value);
    }

    public override bool HasHorizontalScrollBar => !BreaksLines;

    protected override long RowCount => _layout?.Count ?? 0;

    protected override long CurrentRow => Editor is { } editor && _layout is { } layout ? editor.GetPosition(layout) : 0;

    protected ITextSession? Session => Editor?.Session;

    // The only child is the caret.
    protected override int VisualChildrenCount => 1;

    protected override Visual GetVisualChild(int index) => _caret;

    private static void OnSyntaxChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        var surface = (TextSurface)element;
        if (e.OldValue is SyntaxHighlighter old) old.Changed -= surface.OnLooksChanged;
        if (e.NewValue is SyntaxHighlighter current) current.Changed += surface.OnLooksChanged;
    }

    private static void OnProblemsChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        var surface = (TextSurface)element;
        if (e.OldValue is ProblemFinder old) old.Changed -= surface.OnLooksChanged;
        if (e.NewValue is ProblemFinder current) current.Changed += surface.OnLooksChanged;
    }

    private void OnLooksChanged(object? sender, EventArgs e) => InvalidateVisual();

    private static void OnEditorChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        var surface = (TextSurface)element;
        if (e.OldValue is TextEditor old) old.Moved -= surface.OnCursorMoved;
        if (e.NewValue is TextEditor current) current.Moved += surface.OnCursorMoved;
        surface.Overview = surface.Session is { } session ? new TextOverview(session) : null;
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
        if (ReferenceEquals(_shownSession, Session) && ReferenceEquals(_layout?.Rows, Session?.Rows)) return false;
        UpdateScrollRange();
        return true;
    }

    /// <summary>Arranges the rows again if there are others, or if lines have to be broken at other places.</summary>
    private void UpdateLayoutOfRows()
    {
        // Before there is a size, breaking lines would only be a waste of time.
        int? width = BreaksLines && ActualWidth > 0 ? Math.Max(MinPartWidth, (int)GetColumns()) : null;
        bool isSameSession = ReferenceEquals(_shownSession, Session), hasSameRows = isSameSession && ReferenceEquals(_layout?.Rows, Session?.Rows);
        if (hasSameRows && _layout?.Width == width) return;

        var (side, line, index, offset) = isSameSession ? FindAnchor() : (default, -1, 0, 0);
        if (!isSameSession) _longestLine = 0;
        if (!hasSameRows) _rows = Session is null ? null : new DisplayRows(Session);
        _shownSession = Session;
        _layout = Session is null ? null : new RowLayout(Session, width);
        if (_layout is null) return;
        Editor!.Layout = _layout;
        ((TextOverview)Overview!).Layout = _layout;
        base.UpdateScrollRange();
        if (line >= 0) TopRow = _layout.GetPosition(side, line, index) - offset;
    }

    /// <summary>Picks a place in the text that should stay where it is: the cursor if it is visible, or else the first line.</summary>
    /// <returns>The line, or -1 if there is none, the character in it, and how many rows it is below the top.</returns>
    private (CompareSide Side, int Line, int Index, double Offset) FindAnchor()
    {
        if (_layout is not { } layout || Editor is not { } editor) return (default, -1, 0, 0);
        var side = editor.Side;
        double top = Math.Min(TopRow, layout.Count - 1);
        var caret = _shownSelection.Caret;
        if (side == _shownSelection.Side && layout.Rows.GetRow(side, caret.Line) is var row && row < layout.Rows.RowCount && layout.Rows[row].GetLine(side) >= 0)
        {
            long position = layout.GetPosition(side, caret.Line, caret.Column);
            if (position >= top && position < top + ViewportRows) return (side, caret.Line, caret.Column, position - top);
        }

        long first = layout.FindText(side, (long)top, 1);
        if (first < 0) return (side, -1, 0, 0);
        var (firstRow, part) = layout[first];
        int line = layout.Rows[firstRow].GetLine(side);
        int index = part == 0 || _rows![firstRow].GetLine(side) is not { } display ? 0 : display.ToIndex(display.GetParts(layout.Width)[part].Start);
        return (side, line, index, first - top);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    /// <summary>Describes a row for screen readers.</summary>
    protected abstract string Describe(DisplayRow row);

    protected override double BodyHeight => _bands.Length == 0 ? ActualHeight : _bands.Min(band => band.Area.Height);

    protected override void UpdateScrollRange()
    {
        _bands = ArrangeBands();
        UpdateLayoutOfRows();
        base.UpdateScrollRange();
        UpdateHorizontalRange();
    }

    private void UpdateHorizontalRange()
    {
        SetColumns(GetColumns(), BreaksLines ? 0 : _longestLine);
        if (BreaksLines) HorizontalOffset = 0;
    }

    /// <summary>How many characters fit into every pane.</summary>
    private double GetColumns() => _bands.SelectMany(band => band.Panes).Min(GetColumns);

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

    /// <summary>The row on screen at a height in a band, or the closest one.</summary>
    private long GetPosition(Point position, Rect area) =>
        Math.Clamp((long)TopRow + (long)Math.Floor((position.Y - area.Y) / RowHeight), 0, Math.Max(0, RowCount - 1));

    private bool IsBelowRows(Point position, Rect area) => position.Y - area.Y >= (RowCount - TopRow) * RowHeight;

    /// <summary>The colour behind a line, or behind the gap where a document has none. Null for no colour.</summary>
    private protected abstract Brush? GetBackground(DiffColors colors, DisplayRow row, CompareSide side);

    /// <summary>The colour behind characters that differ.</summary>
    private protected abstract Brush GetHighlight(DiffColors colors, DisplayRow row, CompareSide side);

    /// <summary>A sign after the line number, for people who cannot tell the colours apart. Empty for none.</summary>
    private protected abstract (string Sign, Brush Brush) GetSign(DiffColors colors, DisplayRow row, CompareSide side);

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
            for (long position = first; position <= last; position++)
            {
                double y = band.Area.Y + (position - first) * RowHeight;
                var (index, part) = _layout![position];
                var row = _rows[index];
                if (row.Row.Kind == RowKind.Hidden)
                {
                    var area = new Rect(band.Area.X, y, band.Area.Width, RowHeight);
                    DrawHiddenRow(drawing, colors, DescribeHidden(row.Row, index), area);
                    if (editor.Row == index) drawing.DrawRectangle(colors.CurrentRow, null, area);
                    continue;
                }

                foreach (var pane in band.Panes)
                {
                    DrawPane(drawing, colors, pane, row, part, editor.Row == index, editor.Selection, y);
                    longest = Math.Max(longest, row.GetLine(pane.Side)?.Text.Length ?? 0);
                }

                if (part == 0) DrawExtras(drawing, colors, band, row.Row, index, y);
            }

            DrawHunkFrame(drawing, colors, band, editor.Row);
            drawing.Pop();
        }

        DrawCaret(colors, editor);
        if (longest != _longestLine && !BreaksLines)
        {
            // Lines are measured as they come into view, so the scroll range grows while scrolling.
            _longestLine = longest;
            Dispatcher.BeginInvoke(UpdateHorizontalRange);
        }
    }

    private string DescribeHidden(in DiffRow row, long index) =>
        $"{row.HiddenLines:N0} {(Session!.Rows.HidesDifferences(index) ? "equal or unimportant" : "equal")} lines";

    /// <param name="part">Which part of the lines to draw. The other side can have more of them.</param>
    private void DrawPane(DrawingContext drawing, DiffColors colors, Pane pane, DisplayRow row, int part, bool isCurrent, TextSelection selection, double y)
    {
        var area = new Rect(pane.Text.X, y, pane.Text.Width, RowHeight);
        if (GetBackground(colors, row, pane.Side) is { } background) drawing.DrawRectangle(background, null, area);
        if (isCurrent) drawing.DrawRectangle(colors.CurrentRow, null, area);
        if (row.GetLine(pane.Side) is not { } line || line.GetParts(_layout!.Width) is var parts && part >= parts.Count) return;

        int number = row.Row.GetLine(pane.Side);
        TextProblem[] problems = Problems is { } finder ? [.. finder.GetProblems(pane.Side, number)] : [];
        var numberText = Format((number + 1).ToString(CultureInfo.InvariantCulture), problems.Length > 0 ? colors.Problem : isCurrent ? colors.Text : colors.LineNumber);
        double textY = y + (RowHeight - numberText.Height) / 2;
        if (part == 0)
        {
            drawing.PushClip(new RectangleGeometry(new Rect(pane.Gutter.X, y, pane.Gutter.Width, RowHeight)));
            drawing.DrawText(numberText, new Point(pane.Gutter.Right - MarkWidth - GutterPadding - numberText.Width, textY));
            var (sign, brush) = GetSign(colors, row, pane.Side);
            if (sign.Length > 0) drawing.DrawText(Format(sign, brush), new Point(pane.Gutter.Right - MarkWidth - 2, textY));
            drawing.Pop();
        }

        drawing.PushClip(new RectangleGeometry(area));
        DrawText(drawing, colors, line, parts[part], GetHighlight(colors, row, pane.Side), pane, number, selection, area, textY);
        foreach (var problem in problems) Underline(drawing, colors, line, parts[part], pane, problem.Position.Column, y);
        drawing.Pop();
    }

    /// <summary>Draws a wavy line under the word where a mistake is, or behind the end of the line.</summary>
    private void Underline(DrawingContext drawing, DiffColors colors, DisplayLine line, TextSpan part, Pane pane, int index, double y)
    {
        const double Step = 2, Height = 2;
        int start = line.ToColumn(Math.Clamp(index, 0, line.Length)), end = start + 1;
        if (start < part.Start || start > part.End || (start == part.End && part.End < line.Text.Length)) return;
        while (end < part.End && end - start < MaxUnderlined && IsWord(line.Text[end - 1]) && IsWord(line.Text[end])) end++;

        double left = GetTextX(pane) + GetWidth(line, part.Start, start), bottom = y + RowHeight - 1.5;
        double right = end <= part.End ? GetTextX(pane) + GetWidth(line, part.Start, end) : left + CharWidth;
        if (right < pane.Text.X || left > pane.Text.Right) return;
        var wave = new StreamGeometry();
        using (var context = wave.Open())
        {
            context.BeginFigure(new Point(left, bottom), false, false);
            bool isUp = true;
            for (double x = left + Step; x < right + Step; x += Step, isUp = !isUp) context.LineTo(new Point(x, isUp ? bottom - Height : bottom), true, true);
        }

        drawing.DrawGeometry(null, new Pen(colors.Problem, 1.25), wave);

        static bool IsWord(char c) => char.IsLetterOrDigit(c) || c == '_';
    }

    /// <param name="part">What is in this row, if the line is broken into parts.</param>
    private void DrawText(
        DrawingContext drawing, DiffColors colors, DisplayLine line, TextSpan part, Brush highlight, Pane pane, int number, TextSelection selection,
        Rect area, double textY)
    {
        var side = pane.Side;
        var origin = new Point(GetTextX(pane), textY);
        int visibleStart = part.Start, visibleEnd = Math.Min(part.End, part.Start + MaxIrregularLength);
        if (line.IsUniform)
        {
            // Every character has the same width, so only the visible part of a long line is drawn.
            visibleStart = Math.Min(part.Start + (int)HorizontalOffset, part.End);
            visibleEnd = Math.Min(part.End, visibleStart + (int)(area.Width / CharWidth) + 2);
        }

        var text = visibleStart < visibleEnd ? Format(line.Text[visibleStart..visibleEnd], colors.Text) : null;
        foreach (var span in line.PaleHighlights) Fill(colors.UnimportantText, span);
        foreach (var span in line.Highlights) Fill(highlight, span);
        foreach (var match in GetMatches(side, number)) Fill(colors.Match, line.ToColumns(new TextSpan(match.Start, match.Length)));
        if (!selection.IsEmpty && selection.Side == side && number >= selection.Start.Line && number <= selection.End.Line)
        {
            int from = number == selection.Start.Line ? selection.Start.Column : 0;
            int to = number == selection.End.Line ? selection.End.Column : line.Length;
            Fill(colors.Selection, line.ToColumns(new TextSpan(from, Math.Max(0, to - from))));
            if (number < selection.End.Line && part.End == line.Text.Length)
            {
                // Show that the line break is part of the selection.
                double end = origin.X + GetWidth(line, part.Start, line.ToColumn(line.Length));
                drawing.DrawRectangle(colors.Selection, null, new Rect(end, area.Y, CharWidth / 2, RowHeight));
            }
        }

        if (text is not null)
        {
            Colour(text);
            drawing.DrawText(text, new Point(origin.X + (visibleStart - part.Start) * CharWidth, textY));
        }

        void Colour(FormattedText visible)
        {
            if (Syntax is not { } syntax) return;
            foreach (var token in syntax.GetTokens(side, number))
            {
                // A column is never before its character, so there is no need to look at all of a long line.
                if (token.Start >= visibleEnd) break;
                var columns = line.ToColumns(new TextSpan(token.Start, token.Length));
                int from = Math.Max(columns.Start, visibleStart), to = Math.Min(columns.End, visibleEnd);
                if (from < to) visible.SetForegroundBrush(colors.GetText(token.Kind), from - visibleStart, to - from);
            }
        }

        void Fill(Brush brush, TextSpan columns)
        {
            int from = Math.Max(columns.Start, visibleStart), to = Math.Min(columns.End, visibleEnd);
            if (from >= to) return;
            if (line.IsUniform)
            {
                drawing.DrawRectangle(brush, null, new Rect(origin.X + (from - part.Start) * CharWidth, area.Y, (to - from) * CharWidth, RowHeight));
            }
            else
            {
                drawing.DrawGeometry(brush, null, text!.BuildHighlightGeometry(origin, from - visibleStart, to - from));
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
        int hunk = row < rows.RowCount ? rows[row].Hunk : -1;
        if (hunk < 0) return;
        long first = rows.GetHunkRow(hunk);
        double top = band.Area.Y + (_layout!.GetStart(first) - TopRow) * RowHeight;
        double bottom = band.Area.Y + (_layout.GetStart(first + rows.GetHunkRowCount(hunk)) - TopRow) * RowHeight;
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
        var caret = editor.Selection.Caret;
        long row = Session!.Rows.GetRow(editor.Side, caret.Line);
        if (row >= Session.Rows.RowCount || _layout!.GetPosition(editor.Side, caret.Line, caret.Column) is var position
            && (position < TopRow || position > TopRow + ViewportRows + 1)) return;
        if (_rows![row].GetLine(editor.Side) is not { } line) return;

        var pane = GetPane(editor.Side);
        double x = GetTextX(pane) + GetX(line, line.ToColumn(caret.Column));
        double y = pane.Text.Y + (position - TopRow) * RowHeight;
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

    /// <summary>The distance between two columns of a line.</summary>
    private double GetWidth(DisplayLine line, int from, int to) => line.IsUniform
        ? (to - from) * CharWidth
        : Format(line.Text[from..Math.Min(to, from + MaxIrregularLength)], Brushes.Black).WidthIncludingTrailingWhitespace;

    /// <summary>The distance to a column from the start of the row that it is in.</summary>
    private double GetX(DisplayLine line, int column) => GetWidth(line, line.GetParts(_layout!.Width)[line.FindPart(column, _layout.Width)].Start, column);

    protected override bool ScrollToCurrent()
    {
        if (Editor is not { } editor || _rows is null || _layout is not { } layout || editor.Row >= layout.Rows.RowCount || !base.ScrollToCurrent()) return false;

        var caret = editor.Selection.Caret;
        long row = editor.Row;
        if (BreaksLines)
        {
            // Show all of a long paragraph if there is enough room.
            long start = layout.GetStart(row), end = layout.GetStart(row + 1);
            if (end - start <= ViewportRows && end > TopRow + ViewportRows) TopRow = end - ViewportRows;
            return true;
        }

        if (_rows[row].GetLine(editor.Side) is not { } line || _rows[row].Row.GetLine(editor.Side) != caret.Line) return true;
        double column = GetX(line, line.ToColumn(caret.Column)) / CharWidth;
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
        var (row, index) = _layout![GetPosition(position, pane.Text)];
        if (_rows![row].GetLine(pane.Side) is not { } line) return 0;
        var parts = line.GetParts(_layout.Width);
        if (index >= parts.Count) return line.Length;

        // The place after the last character of a part is already the start of the next one.
        var part = parts[index];
        int start = part.Start, last = index == parts.Count - 1 ? part.End : part.End - 1;
        double x = position.X - GetTextX(pane);
        if (line.IsUniform) return line.ToIndex(Math.Clamp(start + (int)Math.Round(x / CharWidth), start, last));

        int low = start, high = Math.Min(last, start + MaxIrregularLength);
        while (low < high)
        {
            int middle = (low + high) / 2;
            if ((GetWidth(line, start, middle) + GetWidth(line, start, middle + 1)) / 2 < x) low = middle + 1;
            else high = middle;
        }

        return line.ToIndex(low);
    }

    /// <summary>The area of a character, for example to click it in a test.</summary>
    internal Rect GetCharacterArea(CompareSide side, int line, int index)
    {
        long row = Session!.Rows.GetRow(side, line);
        var display = _rows![row].GetLine(side)!;
        int column = display.ToColumn(index);
        var pane = GetPane(side);
        return new Rect(
            GetTextX(pane) + GetX(display, column), pane.Text.Y + (_layout!.GetPosition(side, line, index) - TopRow) * RowHeight,
            GetWidth(display, column, display.ToColumn(index + 1)), RowHeight);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        e.Handled = true;
        if (Press(e.GetPosition(this), e.ClickCount, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))) StartDragging();
    }

    /// <summary>Handles a click. Returns true if moving the mouse now selects text.</summary>
    internal virtual bool Press(Point position, int clicks, bool extend)
    {
        if (Session is not { } session || Editor is not { } editor || FindBand(position) is not { } band) return false;
        if (IsBelowRows(position, band.Area)) return false;
        long clicked = GetPosition(position, band.Area), row = _layout![clicked].Row;
        if (session.Rows[row].Kind == RowKind.Hidden)
        {
            if (clicks == 2) HiddenLinesRequested?.Invoke(this, row);
            else editor.GoToRow(row);
            return false;
        }

        if (PressExtra(position, row) || IsExtra(position) || FindPane(position) is not { } pane) return false;
        bool isGutter = position.X < pane.Text.X;
        _dragged = (clicked, GetIndex(position, pane));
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
        long row = _layout![GetPosition(position, pane.Text)].Row;
        var clicked = new TextPosition(Session!.Rows[row].GetLine(pane.Side), GetIndex(position, pane));
        var selection = editor.Selection;
        if (pane.Side != selection.Side || clicked < selection.Start || clicked > selection.End) editor.SetCaret(pane.Side, row, clicked.Column, false);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (IsMouseCaptured) return;
        var position = e.GetPosition(this);
        bool isText = Session is not null && FindPane(position) is { } pane && pane.Text.Contains(position)
            && !IsBelowRows(position, pane.Text) && Session.Rows[_layout![GetPosition(position, pane.Text)].Row].Kind != RowKind.Hidden;
        Cursor = isText ? Cursors.IBeam : GetExtraCursor(position);
    }

    /// <summary>The mouse cursor outside the text.</summary>
    protected virtual Cursor GetExtraCursor(Point position) => Cursors.Arrow;

    protected internal override void DragTo(Point position)
    {
        if (Editor is not { } editor || RowCount == 0) return;
        var pane = GetPane(editor.Side);
        var target = (Position: GetPosition(position, pane.Text), Index: GetIndex(position, pane));

        // WPF also reports a move after every redraw.
        if (target == _dragged) return;
        _dragged = target;
        editor.SetCaret(editor.Side, _layout![target.Position].Row, target.Index, extend: true);
    }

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
            if (owner._rows is null || owner.Editor is not { } editor || editor.Row >= editor.Session.Rows.RowCount) return "Comparison";
            var row = owner._rows[editor.Row];
            return row.Row.Kind == RowKind.Hidden ? $"{owner.DescribeHidden(row.Row, editor.Row)}, not shown" : owner.Describe(row);
        }
    }
}
