namespace ICompare.Core.Diff;

public enum RowKind : byte
{
    Equal,
    Changed,
    LeftOnly,
    RightOnly,

    /// <summary>Stands for equal lines that are not shown.</summary>
    Hidden,
}

/// <summary>One row of the side-by-side view. A line number of -1 is a gap.</summary>
/// <param name="HiddenLines">How many lines a <see cref="RowKind.Hidden"/> row stands for.</param>
public readonly record struct DiffRow(RowKind Kind, int LeftLine, int RightLine, int Hunk, int HiddenLines = 0)
{
    public int GetLine(CompareSide side) => side == CompareSide.Left ? LeftLine : RightLine;
}

/// <summary>
/// Maps rows of the side-by-side view to lines. Only runs of rows are stored, so memory depends on the
/// number of differences and not on the size of the files.
/// </summary>
public sealed class RowMap
{
    /// <param name="Left">First left line of the run, or the next one if the run has none.</param>
    private readonly record struct Run(long FirstRow, int Left, int Right, int Lines, RowKind Kind, int Hunk)
    {
        public int RowCount => Kind == RowKind.Hidden ? 1 : Lines;
        public long EndRow => FirstRow + RowCount;

        public bool HasLinesOn(CompareSide side) =>
            Kind is not RowKind.Hidden && Kind != (side == CompareSide.Left ? RowKind.RightOnly : RowKind.LeftOnly);
    }

    private readonly List<Run> _runs = [];
    private readonly long[] _hunkRows;

    /// <param name="context">Show only this many equal lines around each difference, or all lines if null.</param>
    /// <param name="visibleLeftLine">An equal line that must be shown anyway, by its number on the left side.</param>
    public RowMap(TextDiff diff, int leftLineCount, int rightLineCount, int? context = null, int? visibleLeftLine = null)
    {
        _hunkRows = new long[diff.Hunks.Length];
        int left = 0;
        for (int i = 0; i < diff.Hunks.Length; i++)
        {
            var hunk = diff.Hunks[i];
            AddEqual(left, hunk.RightStart - (hunk.LeftStart - left), hunk.LeftStart - left, i > 0, true);
            _hunkRows[i] = RowCount;
            AddHunk(hunk, diff.Alignments[i], i);
            left = hunk.LeftEnd;
        }

        int rest = leftLineCount - left;
        AddEqual(left, rightLineCount - rest, rest, diff.Hunks.Length > 0, false);

        void AddEqual(int leftStart, int rightStart, int count, bool followsHunk, bool precedesHunk)
        {
            if (context is not { } margin)
            {
                Add(RowKind.Equal, leftStart, rightStart, count, -1);
                return;
            }

            // Show lines next to a difference, and around the line that was asked for.
            int position = 0;
            if (followsHunk) Show(0, margin);
            if (visibleLeftLine - leftStart is { } visible && visible >= 0 && visible < count) Show(visible - margin, visible + margin + 1);
            if (precedesHunk) Show(count - margin, count);
            HideUntil(count);

            void Show(int from, int to)
            {
                HideUntil(Math.Clamp(from, position, count));
                to = Math.Clamp(to, position, count);
                Add(RowKind.Equal, leftStart + position, rightStart + position, to - position, -1);
                position = to;
            }

            void HideUntil(int end)
            {
                // Hiding a single line would not save any space.
                Add(end - position > 1 ? RowKind.Hidden : RowKind.Equal, leftStart + position, rightStart + position, end - position, -1);
                position = end;
            }
        }
    }

    public long RowCount { get; private set; }

    public DiffRow this[long row]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfNegative(row);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(row, RowCount);
            var run = _runs[FindRun(row)];
            int offset = (int)(row - run.FirstRow);
            return run.Kind == RowKind.Hidden
                ? new DiffRow(RowKind.Hidden, -1, -1, -1, run.Lines)
                : new DiffRow(run.Kind,
                    run.HasLinesOn(CompareSide.Left) ? run.Left + offset : -1,
                    run.HasLinesOn(CompareSide.Right) ? run.Right + offset : -1,
                    run.Hunk);
        }
    }

    /// <summary>The first row of a hunk.</summary>
    public long GetHunkRow(int hunk) => _hunkRows[hunk];

    /// <summary>The number of rows a hunk takes up.</summary>
    public long GetHunkRowCount(int hunk)
    {
        int run = FindRun(_hunkRows[hunk]);
        while (run < _runs.Count && _runs[run].Hunk == hunk) run++;
        return (run < _runs.Count ? _runs[run].FirstRow : RowCount) - _hunkRows[hunk];
    }

    /// <summary>The first hunk that starts after <paramref name="row"/>, or -1.</summary>
    public int FindHunkAfter(long row)
    {
        int index = LowerBound(row + 1);
        return index < _hunkRows.Length ? index : -1;
    }

    /// <summary>The last hunk that starts before <paramref name="row"/>, or -1.</summary>
    public int FindHunkBefore(long row) => LowerBound(row) - 1;

    /// <summary>The row that shows a line, or the row that stands for it if the line is hidden.</summary>
    public long GetRow(CompareSide side, int line)
    {
        var run = _runs[FindRun(side, line)];
        return run.Kind == RowKind.Hidden ? run.FirstRow : run.FirstRow + line - GetFirstLine(run, side);
    }

    /// <summary>True if any of the lines from <paramref name="first"/> to <paramref name="last"/> is hidden.</summary>
    public bool IsAnyHidden(CompareSide side, int first, int last)
    {
        for (int run = FindRun(side, first); run < _runs.Count && GetFirstLine(_runs[run], side) <= last; run++)
        {
            if (_runs[run].Kind == RowKind.Hidden) return true;
        }

        return false;
    }

    /// <summary>
    /// The nearest row at or after <paramref name="row"/> (at or before, if <paramref name="direction"/> is
    /// negative) that has a line on the given side, or -1.
    /// </summary>
    public long FindRowWithLine(CompareSide side, long row, int direction)
    {
        if (row < 0 || row >= RowCount) return -1;
        int run = FindRun(row);
        if (_runs[run].HasLinesOn(side)) return row;
        do run += direction;
        while (run >= 0 && run < _runs.Count && !_runs[run].HasLinesOn(side));
        if (run < 0 || run >= _runs.Count) return -1;
        return direction > 0 ? _runs[run].FirstRow : _runs[run].EndRow - 1;
    }

    private int LowerBound(long row)
    {
        int index = Array.BinarySearch(_hunkRows, row);
        return index >= 0 ? index : ~index;
    }

    private int FindRun(long row) => FindLastRun(run => run.FirstRow <= row);

    // Runs without lines on a side carry the number of the next line, so the last match is the one that contains the line.
    private int FindRun(CompareSide side, int line) => FindLastRun(run => GetFirstLine(run, side) <= line);

    private int FindLastRun(Func<Run, bool> isAtOrBefore)
    {
        int low = 0, high = _runs.Count - 1;
        while (low < high)
        {
            int middle = (low + high + 1) >>> 1;
            if (isAtOrBefore(_runs[middle])) low = middle;
            else high = middle - 1;
        }

        return low;
    }

    private static int GetFirstLine(Run run, CompareSide side) => side == CompareSide.Left ? run.Left : run.Right;

    private void AddHunk(DiffHunk hunk, IEnumerable<LinePair> pairs, int index)
    {
        int left = 0, right = 0;
        foreach (var pair in pairs)
        {
            AddGap(pair.Left, pair.Right);
            Add(RowKind.Changed, hunk.LeftStart + left++, hunk.RightStart + right++, 1, index);
        }

        AddGap(hunk.LeftCount, hunk.RightCount);

        void AddGap(int leftEnd, int rightEnd)
        {
            int both = Math.Min(leftEnd - left, rightEnd - right);
            Add(RowKind.Changed, hunk.LeftStart + left, hunk.RightStart + right, both, index);
            left += both;
            right += both;
            Add(RowKind.LeftOnly, hunk.LeftStart + left, hunk.RightStart + right, leftEnd - left, index);
            left = leftEnd;
            Add(RowKind.RightOnly, hunk.LeftStart + left, hunk.RightStart + right, rightEnd - right, index);
            right = rightEnd;
        }
    }

    private void Add(RowKind kind, int left, int right, int lines, int hunk)
    {
        if (lines == 0) return;
        if (kind is RowKind.Changed or RowKind.Equal && _runs.Count > 0 && _runs[^1] is var last && last.Kind == kind && last.Hunk == hunk)
        {
            _runs[^1] = last with { Lines = last.Lines + lines };
        }
        else
        {
            _runs.Add(new Run(RowCount, left, right, lines, kind, hunk));
        }

        RowCount = _runs[^1].EndRow;
    }
}
