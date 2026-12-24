using System.Collections.Concurrent;
using ICompare.Core.Diff;

namespace ICompare.Core;

/// <summary>
/// Where the rows of a session are on screen. That is one below the other, unless lines are broken into parts.
/// Then a row takes up as many rows on screen as its longest line needs. Must be created again after a change.
/// </summary>
public sealed class RowLayout
{
    private const int RowsPerBlock = 1000;

    private readonly ITextSession _session;

    /// <summary>For every row, where it starts on screen, and the end of the last one. Null if lines are not broken.</summary>
    private readonly long[]? _starts;

    /// <param name="width">How many cells of a monospaced font fit into a row, or null to show every line in one row.</param>
    public RowLayout(ITextSession session, int? width = null)
    {
        _session = session;
        Rows = session.Rows;
        Width = width;
        if (width is null) return;

        // Every line has to be measured. That is no problem for documents, but it would be for files with millions of lines.
        _starts = new long[Rows.RowCount + 1];
        Parallel.ForEach(Partitioner.Create(0, Rows.RowCount, RowsPerBlock), range =>
        {
            for (long row = range.Item1; row < range.Item2; row++) _starts[row + 1] = Measure(Rows[row]);
        });
        for (int row = 1; row < _starts.Length; row++) _starts[row] += _starts[row - 1];
    }

    /// <summary>The rows that were current when the layout was made.</summary>
    public RowMap Rows { get; }

    public int? Width { get; }

    /// <summary>How many rows there are on screen.</summary>
    public long Count => _starts is null ? Rows.RowCount : _starts[^1];

    /// <summary>The row at a position on screen, and which part of its lines is there.</summary>
    public (long Row, int Part) this[long position]
    {
        get
        {
            if (_starts is null) return (position, 0);
            int row = Array.BinarySearch(_starts, position);
            if (row < 0) row = ~row - 1;
            return (row, (int)(position - _starts[row]));
        }
    }

    /// <summary>Where a row starts on screen. The row after the last one starts at the end.</summary>
    public long GetStart(long row) => _starts is null ? row : _starts[row];

    /// <summary>Where the cursor is on screen.</summary>
    /// <param name="index">Character in the line.</param>
    public long GetPosition(CompareSide side, int line, int index)
    {
        long row = Rows.GetRow(side, line);
        if (_starts is null || Rows[row].GetLine(side) != line) return GetStart(row);
        var display = DisplayRows.LoadLine(_session, side, line);
        return _starts[row] + display.FindPart(display.ToColumn(index), Width);
    }

    /// <summary>
    /// The nearest position at or after <paramref name="position"/> (at or before, if <paramref name="direction"/>
    /// is negative) with text of a side, or -1.
    /// </summary>
    public long FindText(CompareSide side, long position, int direction)
    {
        if (position < 0 || position >= Count) return -1;
        var (row, part) = this[position];
        if (Rows[row].GetLine(side) is >= 0 and var line)
        {
            // The line of the other side can have more parts.
            int count = CountParts(side, line);
            if (part < count) return position;
            if (direction < 0) return GetStart(row) + count - 1;
            row++;
        }

        long found = Rows.FindRowWithLine(side, row, direction);
        if (found < 0) return -1;
        return direction > 0 ? GetStart(found) : GetStart(found) + CountParts(side, Rows[found].GetLine(side)) - 1;
    }

    private int CountParts(CompareSide side, int line) => _starts is null ? 1 : DisplayRows.LoadLine(_session, side, line).GetParts(Width).Count;

    private int Measure(in DiffRow row)
    {
        int count = 1;
        foreach (var side in _session.Sides)
        {
            int line = row.GetLine(side);

            // No character needs more cells than bytes, except for tabs.
            if (line >= 0 && _session.GetDocument(side).GetLineLength(line) > Width / 4) count = Math.Max(count, CountParts(side, line));
        }

        return count;
    }
}
