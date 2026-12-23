using ICompare.Core.Text;

namespace ICompare.Core.Binary;

/// <summary>
/// Lines up the bytes of both sides in a single row of cells. A cell holds a byte of each side, or of only one
/// where bytes were inserted or deleted.
/// </summary>
public sealed class ByteLayout
{
    private readonly long _leftLength;
    private readonly long _rightLength;

    /// <summary>The first cell of each difference.</summary>
    private readonly long[] _cells;

    public ByteLayout(ByteDiff diff, long leftLength, long rightLength)
    {
        Diff = diff;
        _leftLength = leftLength;
        _rightLength = rightLength;
        _cells = new long[diff.Hunks.Length];
        long added = 0;
        for (int i = 0; i < _cells.Length; i++)
        {
            var hunk = diff.Hunks[i];
            _cells[i] = hunk.LeftStart + added;
            added += hunk.CellCount - hunk.LeftCount;
        }

        CellCount = leftLength + added;
    }

    public ByteDiff Diff { get; }

    public long CellCount { get; }

    /// <summary>The first cell of a difference.</summary>
    public long GetHunkCell(int hunk) => _cells[hunk];

    /// <summary>The first difference that starts after a cell, or -1.</summary>
    public int FindHunkAfter(long cell)
    {
        int index = LowerBound(cell + 1);
        return index < _cells.Length ? index : -1;
    }

    /// <summary>The last difference that starts before a cell, or -1.</summary>
    public int FindHunkBefore(long cell) => LowerBound(cell) - 1;

    /// <summary>The difference that a cell belongs to, or -1.</summary>
    public int GetHunk(long cell)
    {
        int hunk = LowerBound(cell + 1) - 1;
        return hunk >= 0 && cell < _cells[hunk] + Diff.Hunks[hunk].CellCount ? hunk : -1;
    }

    /// <summary>
    /// The bytes that a run of cells shows. The run starts at <paramref name="cell"/> and ends where the sides are
    /// no longer lined up in the same way.
    /// </summary>
    /// <returns>For each side the offset of the first byte, or of the next one if the side has none in these cells.</returns>
    public (long Left, long Right, bool HasLeft, bool HasRight, long Length) GetRun(long cell)
    {
        int index = LowerBound(cell + 1) - 1;
        if (index >= 0)
        {
            var hunk = Diff.Hunks[index];
            long position = cell - _cells[index], gap = hunk.CellCount - Math.Min(hunk.LeftCount, hunk.RightCount);
            if (gap > 0 && position < hunk.Head)
            {
                return (hunk.LeftStart + position, hunk.RightStart + position, true, true, hunk.Head - position);
            }

            if (gap > 0 && position < hunk.Head + gap)
            {
                bool inLeft = hunk.LeftCount > hunk.RightCount;
                long skipped = position - hunk.Head;
                return (hunk.LeftStart + hunk.Head + (inLeft ? skipped : 0), hunk.RightStart + hunk.Head + (inLeft ? 0 : skipped),
                    inLeft, !inLeft, gap - skipped);
            }

            // After the gap both sides stay in step until the next difference.
            long behind = position - hunk.CellCount;
            long next = index + 1 < _cells.Length ? _cells[index + 1] : CellCount;
            return (hunk.LeftEnd + behind, hunk.RightEnd + behind, true, true, next - cell);
        }

        return (cell, cell, true, true, (_cells.Length > 0 ? _cells[0] : CellCount) - cell);
    }

    /// <summary>The offset of the byte in a cell, or of the next one if the side has no byte there.</summary>
    public (long Offset, bool HasByte) GetOffset(CompareSide side, long cell)
    {
        if (cell >= CellCount) return (side == CompareSide.Left ? _leftLength : _rightLength, false);
        var (left, right, hasLeft, hasRight, _) = GetRun(cell);
        return side == CompareSide.Left ? (left, hasLeft) : (right, hasRight);
    }

    /// <summary>The cell that shows a byte.</summary>
    public long GetCell(CompareSide side, long offset)
    {
        var hunks = Diff.Hunks;
        int low = 0, high = hunks.Length;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if (Start(hunks[middle]) <= offset) low = middle + 1;
            else high = middle;
        }

        if (low == 0) return offset;
        var hunk = hunks[low - 1];
        long position = offset - Start(hunk);
        bool isShorter = side == CompareSide.Left ? hunk.LeftCount < hunk.RightCount : hunk.RightCount < hunk.LeftCount;
        if (isShorter && position >= hunk.Head) position += Math.Abs(hunk.LeftCount - hunk.RightCount);
        return _cells[low - 1] + position;

        long Start(ByteHunk hunk) => side == CompareSide.Left ? hunk.LeftStart : hunk.RightStart;
    }

    private int LowerBound(long cell)
    {
        int index = Array.BinarySearch(_cells, cell);
        return index >= 0 ? index : ~index;
    }
}

/// <summary>Divides cells into rows. Rows without differences can be hidden.</summary>
public sealed class ByteRows
{
    /// <param name="FirstRow">The first row of the run on screen.</param>
    /// <param name="First">The first row of the run if nothing was hidden.</param>
    /// <param name="Count">The number of rows if nothing was hidden. A hidden run is shown as one row.</param>
    private readonly record struct Run(long FirstRow, long First, long Count, bool IsHidden)
    {
        public long EndRow => FirstRow + (IsHidden ? 1 : Count);
    }

    private readonly List<Run> _runs = [];

    /// <param name="context">Show only this many rows around each difference, or all rows if null.</param>
    /// <param name="visibleCell">A cell that must be shown in any case.</param>
    public ByteRows(ByteLayout layout, int bytesPerRow, int? context = null, long? visibleCell = null)
    {
        Layout = layout;
        BytesPerRow = bytesPerRow;
        long count = (layout.CellCount + bytesPerRow - 1) / bytesPerRow;
        if (context is not { } margin)
        {
            Show(0, count);
            return;
        }

        long? visible = visibleCell / bytesPerRow;
        for (int i = 0; i < layout.Diff.Hunks.Length; i++)
        {
            long cell = layout.GetHunkCell(i);
            long first = cell / bytesPerRow - margin, end = (cell + layout.Diff.Hunks[i].CellCount - 1) / bytesPerRow + margin + 1;
            if (visible < first) ShowVisible();
            if (visible < end) visible = null;
            Show(first, end);
        }

        ShowVisible();
        HideUntil(count);

        void ShowVisible()
        {
            if (visible is { } row) Show(row - margin, row + margin + 1);
            visible = null;
        }

        void Show(long from, long to)
        {
            long position = End;
            from = Math.Clamp(from, position, count);
            HideUntil(from);
            Add(Math.Min(to, count) - End, isHidden: false);
        }

        // Hiding a single row would not save any space.
        void HideUntil(long row) => Add(row - End, isHidden: row - End > 1);

        void Add(long rows, bool isHidden)
        {
            if (rows <= 0) return;
            if (_runs.Count > 0 && _runs[^1] is { IsHidden: false } last && !isHidden) _runs[^1] = last with { Count = last.Count + rows };
            else _runs.Add(new Run(RowCount, End, rows, isHidden));
        }
    }

    public ByteLayout Layout { get; }

    public int BytesPerRow { get; }

    public long RowCount => _runs.Count == 0 ? 0 : _runs[^1].EndRow;

    /// <summary>Where the rows added so far end if nothing was hidden.</summary>
    private long End => _runs.Count == 0 ? 0 : _runs[^1].First + _runs[^1].Count;

    /// <summary>The cells that a row shows, or stands for if they are hidden.</summary>
    public (long Cell, long Count, bool IsHidden) this[long row]
    {
        get
        {
            var run = Find(run => run.FirstRow <= row);
            if (run.IsHidden) return (run.First * BytesPerRow, Math.Min(run.Count * BytesPerRow, Layout.CellCount - run.First * BytesPerRow), true);
            long cell = (run.First + row - run.FirstRow) * BytesPerRow;
            return (cell, Math.Min(BytesPerRow, Layout.CellCount - cell), false);
        }
    }

    /// <summary>The row that shows a cell, or stands for it if it is hidden.</summary>
    public long GetRow(long cell)
    {
        if (_runs.Count == 0) return 0;
        long row = Math.Min(cell / BytesPerRow, End - 1);
        var run = Find(run => run.First <= row);
        return run.IsHidden ? run.FirstRow : run.FirstRow + row - run.First;
    }

    private Run Find(Func<Run, bool> isAtOrBefore)
    {
        int low = 0, high = _runs.Count - 1;
        while (low < high)
        {
            int middle = (low + high + 1) >>> 1;
            if (isAtOrBefore(_runs[middle])) low = middle;
            else high = middle - 1;
        }

        return _runs[low];
    }
}
