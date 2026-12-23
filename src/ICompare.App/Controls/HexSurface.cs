using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using ICompare.Core;
using ICompare.Core.Binary;

namespace ICompare.App.Controls;

/// <summary>Shows the bytes of two files next to each other, each as a number and as a character.</summary>
public sealed class HexSurface : RowSurface
{
    private const double CenterWidth = 13;
    private const int GroupSize = 8;
    private const string Digits = "0123456789ABCDEF";

    /// <summary>How many bytes a row can have. The largest number that fits is used.</summary>
    private static readonly int[] RowSizes = [16, 8];

    public static readonly DependencyProperty SessionProperty = DependencyProperty.Register(
        nameof(Session), typeof(BinaryCompareSession), typeof(HexSurface),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnSessionChanged));

    private ByteRows? _shownRows;
    private long _dragged;

    public HexSurface()
        : base("Cascadia Mono, Consolas, Courier New")
    {
    }

    /// <summary>Raised when the user double-clicks a row that stands for hidden bytes.</summary>
    public event EventHandler<long>? HiddenBytesRequested;

    public BinaryCompareSession? Session
    {
        get => (BinaryCompareSession?)GetValue(SessionProperty);
        set => SetValue(SessionProperty, value);
    }

    public override bool HasHorizontalScrollBar => false;

    protected override long RowCount => Session?.Rows.RowCount ?? 0;

    protected override long CurrentRow => Session?.Rows.GetRow(Session.Caret) ?? 0;

    protected override double HeaderHeight => RowHeight + 6;

    protected override AutomationPeer OnCreateAutomationPeer() => new RowSurfacePeer(this, Describe);

    private static void OnSessionChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        var surface = (HexSurface)element;
        if (e.OldValue is BinaryCompareSession old)
        {
            old.Moved -= surface.OnMoved;
            old.RowsChanged -= surface.OnRowsChanged;
        }

        surface.Overview = null;
        surface._shownRows = null;
        if (e.NewValue is BinaryCompareSession current)
        {
            surface.FitRows();
            current.Moved += surface.OnMoved;
            current.RowsChanged += surface.OnRowsChanged;
            surface.Overview = new HexOverview(current);
            surface._shownRows = current.Rows;
        }

        surface.UpdateScrollRange();
        surface.ScrollToCurrent();
    }

    private void OnMoved(object? sender, EventArgs e)
    {
        ScrollToCurrent();
        InvalidateVisual();
    }

    private void OnRowsChanged(object? sender, EventArgs e)
    {
        // Keep the cursor at the same height if it is visible, or else the first row.
        var (old, rows) = (_shownRows!, Session!.Rows);
        long cell = Session.Caret;
        double offset = old.GetRow(cell) - TopRow;
        if ((offset < 0 || offset >= ViewportRows) && TopRow < old.RowCount) (cell, offset) = (old[(long)TopRow].Cell, 0);
        _shownRows = rows;
        UpdateScrollRange();
        TopRow = rows.GetRow(cell) - offset;
        InvalidateVisual();
    }

    protected override void UpdateScrollRange()
    {
        FitRows();
        base.UpdateScrollRange();
    }

    /// <summary>Changes the number of bytes in a row to what fits next to each other.</summary>
    private void FitRows()
    {
        if (Session is not { } session || ActualWidth == 0) return;
        double columns = PaneWidth / CharWidth;
        int size = RowSizes.FirstOrDefault(size => new Columns(OffsetDigits, size).Total <= columns, RowSizes[^1]);
        session.SetRows(size, session.ShowsOnlyDifferences);
    }

    private double PaneWidth => Math.Max(0, Math.Floor((ActualWidth - CenterWidth) / 2));

    private int OffsetDigits
    {
        get
        {
            long length = Session is null ? 0 : Math.Max(Session.GetLength(CompareSide.Left), Session.GetLength(CompareSide.Right));
            return length <= uint.MaxValue ? 8 : 12;
        }
    }

    /// <summary>Where things are in a pane, counted in characters.</summary>
    /// <remarks>The spaces are just small enough for 16 bytes on each side in a window of the usual size.</remarks>
    private readonly record struct Columns(int OffsetDigits, int BytesPerRow)
    {
        private const double Margin = 0.5;
        private const double Gap = 1.5;

        public double Offset => Margin;
        public double Bytes => Offset + OffsetDigits + Gap;
        public double Text => GetByte(BytesPerRow - 1) + 2 + Gap;
        public double Total => Text + BytesPerRow + Margin;

        /// <summary>Where the two digits of a byte start. There is some more space in the middle of a row.</summary>
        public double GetByte(int index) => Bytes + index * 3 + index / GroupSize * 0.5;
    }

    private double GetPaneLeft(CompareSide side) => side == CompareSide.Left ? 0 : PaneWidth + CenterWidth;

    /// <summary>The place of a byte among the numbers, including the space around it.</summary>
    private Rect GetNumberArea(CompareSide side, in Columns columns, int first, int last, double y)
    {
        double start = GetPaneLeft(side) + (columns.GetByte(first) - 0.5) * CharWidth;
        return new Rect(start, y, GetPaneLeft(side) + (columns.GetByte(last) + 2.5) * CharWidth - start, RowHeight);
    }

    private Rect GetTextArea(CompareSide side, in Columns columns, int first, int last, double y) =>
        new(GetPaneLeft(side) + (columns.Text + first) * CharWidth, y, (last - first + 1) * CharWidth, RowHeight);

    protected override void OnRender(DrawingContext drawing)
    {
        var colors = DiffColors.For(this);
        drawing.DrawRectangle(colors.Background, null, new Rect(RenderSize));
        if (Session is not { } session) return;

        var columns = new Columns(OffsetDigits, session.Rows.BytesPerRow);
        double gutter = (columns.Bytes - 0.75) * CharWidth;
        foreach (var side in (ReadOnlySpan<CompareSide>)[CompareSide.Left, CompareSide.Right])
        {
            drawing.DrawRectangle(colors.Gutter, null, new Rect(GetPaneLeft(side), 0, gutter, ActualHeight));
        }

        drawing.DrawRectangle(colors.Gutter, null, new Rect(PaneWidth, 0, CenterWidth, ActualHeight));

        long last = Math.Min(RowCount - 1, (long)TopRow + (long)Math.Ceiling(BodyHeight / RowHeight));
        for (long index = (long)TopRow; index <= last; index++)
        {
            double y = GetRowTop(index);
            var row = session.GetRow(index);
            if (row.HiddenBytes > 0)
            {
                DrawHiddenRow(drawing, colors, $"{row.HiddenBytes:N0} equal bytes", new Rect(0, y, ActualWidth, RowHeight));
                continue;
            }

            foreach (var side in (ReadOnlySpan<CompareSide>)[CompareSide.Left, CompareSide.Right])
            {
                drawing.PushClip(new RectangleGeometry(new Rect(GetPaneLeft(side), y, PaneWidth, RowHeight)));
                DrawSide(drawing, colors, columns, session, row, side, y);
                drawing.Pop();
            }
        }

        // The header comes last, so that it covers a row that is scrolled halfway out of view.
        drawing.DrawRectangle(colors.Gutter, null, new Rect(0, 0, ActualWidth, HeaderHeight));
        DrawHeader(drawing, colors, columns);
    }

    private void DrawHeader(DrawingContext drawing, DiffColors colors, in Columns columns)
    {
        short[] numbers = [.. Enumerable.Range(0, columns.BytesPerRow).Select(i => (short)i)];
        foreach (var side in (ReadOnlySpan<CompareSide>)[CompareSide.Left, CompareSide.Right])
        {
            var brush = Session!.Side == side ? colors.Text : colors.LineNumber;
            double left = GetPaneLeft(side), y = 3 + (RowHeight - Format("0", brush).Height) / 2;
            drawing.DrawText(Format("Offset", brush), new Point(left + columns.Offset * CharWidth, y));
            DrawNumbers(drawing, columns, numbers, brush, left, y);
            drawing.DrawText(Format("Text", brush), new Point(left + columns.Text * CharWidth, y));
        }
    }

    /// <summary>Draws the digits of the bytes in a row.</summary>
    private void DrawNumbers(DrawingContext drawing, in Columns columns, short[] bytes, Brush brush, double left, double y)
    {
        var digits = new StringBuilder();
        for (int start = 0; start < bytes.Length; start += GroupSize)
        {
            digits.Clear();
            foreach (short value in bytes.AsSpan(start, Math.Min(GroupSize, bytes.Length - start)))
            {
                if (value == ByteRow.NoByte) digits.Append("  ");
                else if (value == ByteRow.Unreadable) digits.Append("??");
                else digits.Append(Digits[value >> 4]).Append(Digits[value & 15]);
                digits.Append(' ');
            }

            drawing.DrawText(Format(digits.ToString(), brush), new Point(left + columns.GetByte(start) * CharWidth, y));
        }
    }

    private void DrawSide(
        DrawingContext drawing, DiffColors colors, in Columns columns, BinaryCompareSession session, ByteRow row, CompareSide side, double y)
    {
        short[] bytes = row.GetBytes(side), others = row.GetBytes(side == CompareSide.Left ? CompareSide.Right : CompareSide.Left);
        double left = GetPaneLeft(side);
        for (int start = 0; start < bytes.Length;)
        {
            var brush = GetBackground(start);
            int end = start + 1;
            while (end < bytes.Length && GetBackground(end) == brush) end++;
            if (brush is not null)
            {
                drawing.DrawRectangle(brush, null, GetNumberArea(side, columns, start, end - 1, y));
                drawing.DrawRectangle(brush, null, GetTextArea(side, columns, start, end - 1, y));
            }

            start = end;
        }

        double textY = y + (RowHeight - Format("0", colors.Text).Height) / 2;
        if (row.HasBytes(side))
        {
            string offset = row.GetOffset(side).ToString("X" + columns.OffsetDigits, CultureInfo.InvariantCulture);
            drawing.DrawText(Format(offset, colors.LineNumber), new Point(left + columns.Offset * CharWidth, textY));
        }

        DrawNumbers(drawing, columns, bytes, colors.Text, left, textY);
        drawing.DrawText(Format(string.Concat(bytes.Select(ToCharacter)), colors.Text), new Point(left + columns.Text * CharWidth, textY));

        // The cursor, and what belongs to it on the other side.
        long caret = session.Caret - row.Cell;
        if (caret < 0 || caret >= bytes.Length) return;
        var pen = new Pen(side == session.Side && IsKeyboardFocused ? colors.Accent : colors.LineNumber, 1);
        foreach (var area in (ReadOnlySpan<Rect>)[GetNumberArea(side, columns, (int)caret, (int)caret, y), GetTextArea(side, columns, (int)caret, (int)caret, y)])
        {
            drawing.DrawRectangle(null, pen, new Rect(area.X + 0.5, area.Y + 0.5, Math.Max(0, area.Width - 1), area.Height - 1));
        }

        Brush? GetBackground(int index)
        {
            long cell = row.Cell + index;
            bool isSelected = side == session.Side && session.SelectionStart != session.SelectionLast
                && cell >= session.SelectionStart && cell <= session.SelectionLast;
            if (isSelected) return colors.Selection;
            if (bytes[index] == ByteRow.NoByte) return colors.Gap;
            if (!row.IsDifference[index]) return null;
            if (others[index] == ByteRow.NoByte) return side == CompareSide.Left ? colors.LeftOnlyText : colors.RightOnlyText;

            // Equal bytes between changed ones are part of the difference, but less important.
            return bytes[index] == others[index] ? colors.Changed : colors.ChangedText;
        }
    }

    private static char ToCharacter(short value) => value switch
    {
        ByteRow.NoByte => ' ',
        ByteRow.Unreadable => '?',
        >= 0x20 and < 0x7F => (char)value,
        _ => '·',
    };

    /// <summary>Describes the current row for screen readers.</summary>
    private string Describe()
    {
        if (Session is not { } session || RowCount == 0) return "Comparison";
        var row = session.GetRow(CurrentRow);
        if (row.HiddenBytes > 0) return $"{row.HiddenBytes} equal bytes, not shown";
        bool isEqual = !row.IsDifference.Contains(true);
        return isEqual ? $"Equal at {Describe(CompareSide.Left)}" : $"Left {Describe(CompareSide.Left)}. Right {Describe(CompareSide.Right)}";

        string Describe(CompareSide side) => row.HasBytes(side)
            ? $"{row.GetOffset(side):X}: {string.Join(' ', row.GetBytes(side).Where(value => value >= 0).Select(value => value.ToString("X2", CultureInfo.InvariantCulture)))}"
            : "no bytes";
    }

    /// <summary>Finds the byte at a position, or the closest one.</summary>
    private (CompareSide Side, long Cell) Locate(Point position, CompareSide? side = null)
    {
        var session = Session!;
        var found = side ?? (position.X < PaneWidth + CenterWidth / 2 ? CompareSide.Left : CompareSide.Right);
        var columns = new Columns(OffsetDigits, session.Rows.BytesPerRow);
        double column = (position.X - GetPaneLeft(found)) / CharWidth;
        int index = 0;
        if (column >= columns.Text - 0.75)
        {
            index = (int)Math.Floor(column - columns.Text);
        }
        else
        {
            while (index + 1 < columns.BytesPerRow && column >= columns.GetByte(index + 1) - 0.5) index++;
        }

        var (cell, count, isHidden) = session.Rows[GetRow(position)];
        return (found, isHidden ? cell : cell + Math.Clamp(index, 0, count - 1));
    }

    /// <summary>The place where a byte is shown as a number, for example to click it in a test.</summary>
    internal Rect GetByteArea(CompareSide side, long offset, bool asText = false)
    {
        long cell = Session!.Layout.GetCell(side, offset), row = Session.Rows.GetRow(cell);
        int index = (int)(cell - Session.Rows[row].Cell);
        var columns = new Columns(OffsetDigits, Session.Rows.BytesPerRow);
        return asText ? GetTextArea(side, columns, index, index, GetRowTop(row)) : GetNumberArea(side, columns, index, index, GetRowTop(row));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        e.Handled = true;
        if (Press(e.GetPosition(this), e.ClickCount, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))) StartDragging();
    }

    /// <summary>Handles a click. Returns true if moving the mouse now selects bytes.</summary>
    internal bool Press(Point position, int clicks, bool extend)
    {
        if (Session is not { } session || RowCount == 0 || position.Y < HeaderHeight || IsBelowRows(position)) return false;
        long row = GetRow(position);
        if (session.Rows[row].IsHidden)
        {
            if (clicks == 2) HiddenBytesRequested?.Invoke(this, session.Rows[row].Cell);
            return false;
        }

        var (side, cell) = Locate(position);
        _dragged = cell;
        session.MoveTo(side, cell, extend);
        return true;
    }

    protected internal override void DragTo(Point position)
    {
        if (Session is not { } session || RowCount == 0) return;
        long cell = Locate(position, session.Side).Cell;
        bool isOutside = position.Y < HeaderHeight || position.Y > ActualHeight;
        if (cell == _dragged && !isOutside) return;
        _dragged = cell;
        session.MoveTo(session.Side, cell, extend: true);
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        Focus();
        var position = e.GetPosition(this);
        if (Session is not { } session || RowCount == 0 || IsBelowRows(position) || session.Rows[GetRow(position)].IsHidden) return;

        // Keep the selection if it was clicked, so that the menu applies to it.
        var (side, cell) = Locate(position);
        if (side != session.Side || cell < session.SelectionStart || cell > session.SelectionLast) session.MoveTo(side, cell);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        bool control = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) || e.Handled || Session is not { } session || RowCount == 0) return;

        var (rowStart, count, _) = session.Rows[CurrentRow];
        switch (e.Key)
        {
            case Key.Left when !control: session.MoveTo(session.Side, session.Caret - 1, shift); break;
            case Key.Right when !control: session.MoveTo(session.Side, session.Caret + 1, shift); break;
            case Key.Up when control: TopRow--; break;
            case Key.Down when control: TopRow++; break;
            case Key.Up: session.MoveRows(-1, shift); break;
            case Key.Down: session.MoveRows(1, shift); break;
            case Key.PageUp when !control: MovePage(-1, shift); break;
            case Key.PageDown when !control: MovePage(1, shift); break;
            case Key.Home when control: session.MoveTo(session.Side, 0, shift); break;
            case Key.End when control: session.MoveTo(session.Side, session.Layout.CellCount - 1, shift); break;
            case Key.Home: session.MoveTo(session.Side, rowStart, shift); break;
            case Key.End: session.MoveTo(session.Side, rowStart + count - 1, shift); break;

            // Shift+Tab still leaves the bytes, for people who use only the keyboard.
            case Key.Tab when !control && !shift:
                session.MoveTo(session.Side == CompareSide.Left ? CompareSide.Right : CompareSide.Left, session.Caret);
                break;
            default: return;
        }

        e.Handled = true;
    }

    private void MovePage(int direction, bool extend)
    {
        TopRow += direction * ViewportRows;
        Session!.MoveRows(direction * (long)ViewportRows, extend);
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
