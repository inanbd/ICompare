using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using ICompare.Core;
using ICompare.Core.Diff;
using ICompare.Core.Tables;

namespace ICompare.App.Controls;

/// <summary>Shows two tables next to each other. Columns have the same width and place on both sides, and scroll together.</summary>
public sealed class TableSurface : RowSurface
{
    private const double CenterWidth = 13;
    private const double CellPadding = 6;
    private const double IconSize = 12;
    private const double MinWidthOfColumns = 24;

    /// <summary>Longer cells are cut off, until the user makes the column wider.</summary>
    private const double UsualMaxWidth = 280;

    /// <summary>How far from the edge of a column the mouse can change its width.</summary>
    private const double GripWidth = 4;

    public static readonly DependencyProperty SessionProperty = DependencyProperty.Register(
        nameof(Session), typeof(TableCompareSession), typeof(TableSurface),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnSessionChanged));

    public static readonly DependencyProperty MatchesProperty = DependencyProperty.Register(
        nameof(Matches), typeof(TableMatches), typeof(TableSurface), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>The widths of columns by their names, so that the user's own survive another comparison of the same tables.</summary>
    private readonly Dictionary<string, double> _widths = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Where each column ends, counted from the start of the first one.</summary>
    private double[] _ends = [];
    private RowMap? _shownRows;
    private TableDiff? _shownDiff;
    private long _shownCurrentRow;

    // The column whose width is being changed with the mouse, or -1.
    private int _resized = -1;
    private CompareSide _resizedSide;

    public TableSurface()
        : base("Segoe UI Variable Text, Segoe UI")
    {
    }

    /// <summary>Raised when the user double-clicks a row that stands for hidden rows.</summary>
    public event EventHandler<int>? HiddenRowsRequested;

    public TableCompareSession? Session
    {
        get => (TableCompareSession?)GetValue(SessionProperty);
        set => SetValue(SessionProperty, value);
    }

    /// <summary>Cells to mark, because they were searched for.</summary>
    public TableMatches? Matches
    {
        get => (TableMatches?)GetValue(MatchesProperty);
        set => SetValue(MatchesProperty, value);
    }

    protected override long RowCount => Session?.Rows.RowCount ?? 0;

    protected override long CurrentRow => Session?.CurrentRow ?? 0;

    protected override double HeaderHeight => RowHeight + 6;

    private double PaneWidth => Math.Max(0, Math.Floor((ActualWidth - CenterWidth) / 2));

    /// <summary>The space for the numbers of rows.</summary>
    private double GutterWidth => Math.Ceiling(Math.Max(3, Math.Max(CountDigits(CompareSide.Left), CountDigits(CompareSide.Right))) * CharWidth + 2 * CellPadding);

    private double CellsWidth => Math.Max(0, PaneWidth - GutterWidth);

    protected override AutomationPeer OnCreateAutomationPeer() => new SurfacePeer(this, Describe);

    private static void OnSessionChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        var surface = (TableSurface)element;
        var old = (TableCompareSession?)e.OldValue;
        if (old is not null)
        {
            old.Moved -= surface.OnMoved;
            old.RowsChanged -= surface.OnRowsChanged;
        }

        surface.Overview = null;
        surface._shownRows = null;
        surface._shownDiff = null;
        if (e.NewValue is TableCompareSession current)
        {
            bool areSameTables = old is not null && AreSame(old.Left, current.Left) && AreSame(old.Right, current.Right);
            if (!areSameTables) surface._widths.Clear();
            surface.HorizontalOffset = areSameTables ? surface.HorizontalOffset : 0;
            surface.Remember(current);
            current.Moved += surface.OnMoved;
            current.RowsChanged += surface.OnRowsChanged;
            surface.Overview = new TableOverview(current);
        }

        surface.UpdateScrollRange();
        surface.ScrollToCurrent();

        static bool AreSame(Table old, Table current) => (old.Path, old.Sheet) == (current.Path, current.Sheet);
    }

    /// <summary>Keeps what is needed to show the next change at the same place.</summary>
    private void Remember(TableCompareSession session)
    {
        if (_shownDiff != session.Diff) MeasureColumns(session);
        (_shownRows, _shownDiff, _shownCurrentRow) = (session.Rows, session.Diff, session.CurrentRow);
    }

    private void OnMoved(object? sender, EventArgs e)
    {
        _shownCurrentRow = CurrentRow;
        ScrollToCurrent();
        InvalidateVisual();
    }

    private void OnRowsChanged(object? sender, EventArgs e)
    {
        // Keep the cursor at the same height if it is visible, or else the first row.
        var (rows, old, isSameDiff) = (Session!.Rows, _shownRows!, _shownDiff == Session.Diff);
        double offset = _shownCurrentRow - TopRow;
        double top = CurrentRow - offset;
        bool isVisible = offset >= 0 && offset < ViewportRows;
        if (!isVisible && isSameDiff && TopRow < old.RowCount && old[(long)TopRow] is { LeftLine: >= 0 and var pair }) top = rows.GetRow(CompareSide.Left, pair);
        Remember(Session);
        UpdateScrollRange();
        TopRow = top;
        InvalidateVisual();
    }

    private int CountDigits(CompareSide side) => (Session?.GetTable(side).RowCount ?? 0).ToString("N0", CultureInfo.CurrentCulture).Length;

    protected override void UpdateScrollRange()
    {
        base.UpdateScrollRange();
        SetColumns(CellsWidth / CharWidth, Math.Ceiling(_ends.LastOrDefault() / CharWidth) + 1);
        HorizontalOffset = Math.Min(HorizontalOffset, Math.Ceiling(MaxHorizontalOffset));
    }

    /// <summary>Makes new columns as wide as what is in them.</summary>
    private void MeasureColumns(TableCompareSession session)
    {
        var columns = session.Diff.Columns;
        var longest = columns.All(column => _widths.ContainsKey(column.Name)) ? [] : session.GetLongestCells();
        double sum = 0;
        _ends = new double[columns.Length];
        for (int i = 0; i < columns.Length; i++)
        {
            if (!_widths.TryGetValue(columns[i].Name, out double width)) _widths[columns[i].Name] = width = Math.Min(UsualMaxWidth, Measure(columns[i], longest[i]));
            _ends[i] = sum += width;
        }
    }

    /// <summary>The width that a column needs for a cell and for its name with a symbol.</summary>
    private double Measure(TableColumn column, string cell)
    {
        double text = Math.Max(Format(Clean(cell, false), Brushes.Black).Width, FormatName(column.Name, Brushes.Black).Width + IconSize + CellPadding);
        return Math.Max(MinWidthOfColumns, Math.Ceiling(text) + 2 * CellPadding + 1);
    }

    private void Resize(int column, double width)
    {
        double change = Math.Max(MinWidthOfColumns, Math.Round(width)) - GetWidth(column);
        _widths[Session!.Diff.Columns[column].Name] = GetWidth(column) + change;
        for (int i = column; i < _ends.Length; i++) _ends[i] += change;
        UpdateScrollRange();
        InvalidateVisual();
    }

    private double GetWidth(int column) => _ends[column] - GetStart(column);

    private double GetStart(int column) => column == 0 ? 0 : _ends[column - 1];

    private double GetPaneLeft(CompareSide side) => side == CompareSide.Left ? 0 : PaneWidth + CenterWidth;

    /// <summary>Where the first column starts on screen. Can be outside of the pane.</summary>
    private double GetCellsLeft(CompareSide side) => GetPaneLeft(side) + GutterWidth - HorizontalOffset * CharWidth;

    /// <summary>The area without the lines between cells.</summary>
    private Rect GetArea(CompareSide side, int column, double y) => new(GetCellsLeft(side) + GetStart(column), y, GetWidth(column) - 1, RowHeight - 1);

    /// <summary>The place of a cell, for example to click it in a test.</summary>
    internal Rect GetCellArea(CompareSide side, int pair, int column) => GetArea(side, column, GetRowTop(Session!.Rows.GetRow(CompareSide.Left, pair)));

    internal Rect GetHeaderArea(CompareSide side, int column) => GetArea(side, column, 3);

    protected override bool ScrollToCurrent()
    {
        if (!base.ScrollToCurrent()) return false;
        if (Session is not { } session || session.Column >= _ends.Length) return true;
        double start = GetStart(session.Column) / CharWidth, end = _ends[session.Column] / CharWidth;
        if (start < HorizontalOffset || end - start > ViewportColumns) HorizontalOffset = start;
        else if (end > HorizontalOffset + ViewportColumns) HorizontalOffset = Math.Ceiling(end - ViewportColumns);
        return true;
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var colors = DiffColors.For(this);
        drawing.DrawRectangle(colors.Background, null, new Rect(RenderSize));
        if (Session is not { } session) return;

        var rows = new List<(TableRow Row, double Y)>();
        long last = Math.Min(RowCount - 1, (long)TopRow + (long)Math.Ceiling(BodyHeight / RowHeight));
        for (long index = (long)TopRow; index <= last; index++) rows.Add((session.GetRow(index), GetRowTop(index)));

        double gutter = GutterWidth, cells = CellsWidth;
        var matches = Matches?.Diff == session.Diff ? Matches : null;
        foreach (var side in (ReadOnlySpan<CompareSide>)[CompareSide.Left, CompareSide.Right])
        {
            double left = GetPaneLeft(side);
            drawing.DrawRectangle(colors.Gutter, null, new Rect(left, 0, gutter, ActualHeight));
            foreach (var (row, y) in rows)
            {
                if (row.GetRow(side) < 0) continue;
                var number = Format((row.GetRow(side) + 1).ToString("N0", CultureInfo.CurrentCulture), colors.LineNumber);
                drawing.DrawText(number, new Point(left + gutter - CellPadding - number.Width, GetTextTop(number, y)));
            }

            // Whole cells are drawn, also where they reach out of the pane.
            drawing.PushClip(new RectangleGeometry(new Rect(left + gutter, 0, cells, ActualHeight)));
            foreach (var (row, y) in rows)
            {
                if (row.HiddenRows == 0) DrawRow(drawing, colors, session, matches, row, side, y);
            }

            DrawHeader(drawing, colors, session, side);
            drawing.Pop();
            drawing.DrawRectangle(colors.Gutter, null, new Rect(left, 0, gutter, HeaderHeight));
        }

        drawing.DrawRectangle(colors.Gutter, null, new Rect(PaneWidth, 0, CenterWidth, ActualHeight));
        foreach (var (row, y) in rows)
        {
            if (row.HiddenRows > 0) DrawHiddenRow(drawing, colors, $"{row.HiddenRows:N0} equal rows", new Rect(0, y, ActualWidth, RowHeight));
        }
    }

    private void DrawHeader(DrawingContext drawing, DiffColors colors, TableCompareSession session, CompareSide side)
    {
        // Covers a row that is scrolled halfway out of view.
        drawing.DrawRectangle(colors.Gutter, null, new Rect(GetPaneLeft(side), 0, PaneWidth, HeaderHeight));
        foreach (int i in GetVisibleColumns())
        {
            var column = session.Diff.Columns[i];
            var area = GetHeaderArea(side, i);
            drawing.DrawRectangle(colors.Gap, null, new Rect(area.Right, 0, 1, HeaderHeight));
            if (column.GetIndex(side) < 0) continue;
            double width = area.Width - 2 * CellPadding;
            if ((column.IsKey ? "\uE8D7" : column.IsIgnored ? "\uED1A" : null) is { } icon)
            {
                DrawIcon(drawing, icon, IconSize, column.IsKey ? colors.Accent : colors.LineNumber, area.Right - CellPadding - IconSize / 2, 3);
                width -= IconSize + CellPadding;
            }

            var name = FormatName(column.Name, column.IsIgnored ? colors.LineNumber : colors.Text);
            DrawInside(drawing, name, area.X + CellPadding, 3, width);
        }
    }

    private void DrawRow(
        DrawingContext drawing, DiffColors colors, TableCompareSession session, TableMatches? matches, TableRow row, CompareSide side, double y)
    {
        var cells = row.GetCells(side);
        double cellsLeft = GetCellsLeft(side);
        bool exists = row.GetRow(side) >= 0;
        var background = !exists ? colors.Gap : row.Kind switch
        {
            RowKind.Changed => colors.Changed,
            RowKind.LeftOnly => colors.LeftOnly,
            RowKind.RightOnly => colors.RightOnly,
            _ => null,
        };
        if (background is not null) drawing.DrawRectangle(background, null, new Rect(cellsLeft, y, exists ? _ends.LastOrDefault() : Math.Max(PaneWidth, _ends.LastOrDefault()), RowHeight));
        bool isCurrent = row.Pair == session.Pair;
        if (isCurrent) drawing.DrawRectangle(colors.CurrentRow, null, new Rect(cellsLeft, y, _ends.LastOrDefault(), RowHeight));
        if (exists) drawing.DrawRectangle(colors.Gap, null, new Rect(cellsLeft, y + RowHeight - 1, _ends.LastOrDefault(), 1));

        foreach (int i in GetVisibleColumns())
        {
            var area = GetArea(side, i, y);
            if (exists)
            {
                bool isMatch = matches?.IndexOf(new TableMatch(row.Pair, side, i)) >= 0;
                var brush = isMatch ? colors.Match : cells[i] is null ? colors.Gap : row.IsDifferent[i] ? colors.ChangedText : null;
                if (brush is not null) drawing.DrawRectangle(brush, null, area);
                drawing.DrawRectangle(colors.Gap, null, new Rect(area.Right, y, 1, RowHeight));
                if (cells[i] is { Length: > 0 } cell)
                {
                    // Letters are at least a quarter as wide as digits, so the rest of a long text is not visible anyway.
                    int visible = (int)(area.Width / CharWidth * 4) + 1;
                    string text = Clean(cell.Length > visible ? cell[..visible] : cell, row.IsDifferent[i]);
                    DrawInside(drawing, Format(text, session.Diff.Columns[i].IsIgnored ? colors.LineNumber : colors.Text), area.X + CellPadding, y, area.Width - 2 * CellPadding);
                }
            }

            // The cursor, and what belongs to it on the other side.
            if (!isCurrent || i != session.Column) continue;
            var pen = new Pen(side == session.Side && IsKeyboardFocused ? colors.Accent : colors.LineNumber, side == session.Side ? 2 : 1);
            double inset = pen.Thickness / 2;
            drawing.DrawRectangle(null, pen, new Rect(area.X + inset, area.Y + inset, Math.Max(0, area.Width - 2 * inset), area.Height - 2 * inset));
        }
    }

    private void DrawInside(DrawingContext drawing, FormattedText text, double x, double y, double width)
    {
        if (width < 1) return;
        text.MaxTextWidth = width;
        text.MaxLineCount = 1;
        text.Trimming = TextTrimming.CharacterEllipsis;
        drawing.DrawText(text, new Point(x, GetTextTop(text, y)));
    }

    private double GetTextTop(FormattedText text, double y) => y + (RowHeight - 1 - text.Height) / 2;

    private FormattedText FormatName(string name, Brush brush)
    {
        var text = Format(name, brush);
        text.SetFontWeight(FontWeights.SemiBold);
        return text;
    }

    private IEnumerable<int> GetVisibleColumns()
    {
        double left = HorizontalOffset * CharWidth, right = left + CellsWidth;
        for (int i = 0; i < _ends.Length && GetStart(i) < right; i++)
        {
            if (_ends[i] > left) yield return i;
        }
    }

    /// <summary>Makes a text fit on one line.</summary>
    /// <param name="showsSpaces">Makes spaces at the start and at the end visible, because they can be the only difference.</param>
    private static string Clean(string cell, bool showsSpaces)
    {
        int first = cell.Length - cell.AsSpan().TrimStart(' ').Length, last = cell.AsSpan().TrimEnd(' ').Length;
        return string.Create(cell.Length, (cell, first, last, showsSpaces), static (output, state) =>
        {
            for (int i = 0; i < output.Length; i++)
            {
                char c = state.cell[i];
                output[i] = c switch
                {
                    '\n' => '↵',
                    ' ' when state.showsSpaces && (i < state.first || i >= state.last) => '·',
                    _ => char.IsControl(c) ? ' ' : c,
                };
            }
        });
    }

    /// <summary>Describes the current row for screen readers.</summary>
    private string Describe()
    {
        if (Session is not { } session || RowCount == 0) return "Comparison";
        var row = session.GetPair(session.Pair);
        string name = session.Column < session.Diff.Columns.Length ? session.Diff.Columns[session.Column].Name : "";
        string? left = row.Left.ElementAtOrDefault(session.Column), right = row.Right.ElementAtOrDefault(session.Column);
        return row.Kind switch
        {
            RowKind.LeftOnly => $"Row {row.LeftRow + 1}, only on the left. {name}: {left}",
            RowKind.RightOnly => $"Row {row.RightRow + 1}, only on the right. {name}: {right}",
            RowKind.Changed when row.IsDifferent[session.Column] => $"Row {row.LeftRow + 1}, changed. {name}: left {left}, right {right}",
            RowKind.Changed => $"Row {row.LeftRow + 1}, changed in {string.Join(", ", session.Diff.Columns.Where((_, i) => row.IsDifferent[i]).Select(column => column.Name))}. {name}: {left}",
            _ => $"Row {row.LeftRow + 1}, equal. {name}: {left ?? right}",
        };
    }

    /// <summary>Finds the column at a position, or the closest one.</summary>
    private (CompareSide Side, int Column) Locate(Point position)
    {
        var side = position.X < PaneWidth + CenterWidth / 2 ? CompareSide.Left : CompareSide.Right;
        double x = position.X - GetCellsLeft(side);
        int column = Array.FindIndex(_ends, end => x < end);
        return (side, column < 0 ? Math.Max(0, _ends.Length - 1) : column);
    }

    /// <summary>The column whose right edge is at a position in the header, or -1.</summary>
    private int FindGrip(Point position)
    {
        if (position.Y >= HeaderHeight || Session is null) return -1;
        var side = position.X < PaneWidth + CenterWidth / 2 ? CompareSide.Left : CompareSide.Right;
        if (position.X < GetPaneLeft(side) + GutterWidth) return -1;
        double x = position.X - GetCellsLeft(side);
        return Array.FindLastIndex(_ends, end => Math.Abs(end - x) <= GripWidth);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor = _resized >= 0 || FindGrip(e.GetPosition(this)) >= 0 ? Cursors.SizeWE : null;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        e.Handled = true;
        if (Press(e.GetPosition(this), e.ClickCount)) StartDragging();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _resized = -1;
    }

    /// <summary>Handles a click. Returns true if moving the mouse now changes the width of a column.</summary>
    internal bool Press(Point position, int clicks)
    {
        if (Session is not { } session) return false;
        _resized = FindGrip(position);
        if (_resized >= 0 && clicks == 2)
        {
            var columns = session.Diff.Columns;
            Resize(_resized, Measure(columns[_resized], session.GetLongestCells()[_resized]));
            _resized = -1;
        }

        var (side, column) = Locate(position);
        _resizedSide = side;
        if (_resized >= 0) return true;
        if (RowCount == 0 || IsBelowRows(position)) return false;
        if (position.Y < HeaderHeight)
        {
            session.MoveTo(side, session.Pair, column);
            return false;
        }

        var row = session.Rows[GetRow(position)];
        if (row.Kind != RowKind.Hidden) session.MoveTo(side, row.LeftLine, column);
        else if (clicks == 2) HiddenRowsRequested?.Invoke(this, session.GetRow(GetRow(position)).Pair);
        return false;
    }

    protected internal override void DragTo(Point position)
    {
        if (_resized < 0 || _resized >= _ends.Length) return;
        Resize(_resized, position.X - GetCellsLeft(_resizedSide) - GetStart(_resized));
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        Focus();

        // The menu applies to the cell or to the column that was clicked.
        Press(e.GetPosition(this), 1);
        _resized = -1;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        bool control = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if ((Keyboard.Modifiers & (ModifierKeys.Alt | ModifierKeys.Shift)) != 0 || e.Handled || Session is not { } session || RowCount == 0) return;
        switch (e.Key)
        {
            case Key.Left when !control: session.MoveTo(session.Side, session.Pair, session.Column - 1); break;
            case Key.Right when !control: session.MoveTo(session.Side, session.Pair, session.Column + 1); break;
            case Key.Up when control: TopRow--; break;
            case Key.Down when control: TopRow++; break;
            case Key.Up: session.MoveRows(-1); break;
            case Key.Down: session.MoveRows(1); break;
            case Key.PageUp when !control: MovePage(-1); break;
            case Key.PageDown when !control: MovePage(1); break;
            case Key.Home when control: session.MoveTo(session.Side, 0, session.Column); break;
            case Key.End when control: session.MoveTo(session.Side, session.Diff.PairCount - 1, session.Column); break;
            case Key.Home: session.MoveTo(session.Side, session.Pair, 0); break;
            case Key.End: session.MoveTo(session.Side, session.Pair, session.Diff.Columns.Length - 1); break;

            // Shift+Tab still leaves the table, for people who use only the keyboard.
            case Key.Tab when !control:
                session.MoveTo(session.Side == CompareSide.Left ? CompareSide.Right : CompareSide.Left, session.Pair, session.Column);
                break;
            default: return;
        }

        e.Handled = true;
    }

    private void MovePage(int direction)
    {
        TopRow += direction * ViewportRows;
        Session!.MoveRows(direction * (long)ViewportRows);
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        InvalidateVisual();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        InvalidateVisual();
    }
}
