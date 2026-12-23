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
/// <param name="Hunk">The difference that the row belongs to, or -1.</param>
/// <param name="HiddenLines">How many lines a <see cref="RowKind.Hidden"/> row stands for.</param>
/// <param name="BaseLine">Only in a merge.</param>
/// <param name="ResultLine">Only in a merge.</param>
public readonly record struct DiffRow(
    RowKind Kind, int LeftLine, int RightLine, int Hunk, int HiddenLines = 0, int BaseLine = -1, int ResultLine = -1)
{
    public int GetLine(CompareSide side) => side switch
    {
        CompareSide.Left => LeftLine,
        CompareSide.Right => RightLine,
        CompareSide.Base => BaseLine,
        _ => ResultLine,
    };
}

/// <summary>A line number for each side.</summary>
internal readonly record struct LineNumbers(int Left, int Right, int Base = 0, int Result = 0)
{
    public int this[CompareSide side] => side switch
    {
        CompareSide.Left => Left,
        CompareSide.Right => Right,
        CompareSide.Base => Base,
        _ => Result,
    };

    /// <summary>Goes on by a number of lines on some of the sides.</summary>
    public LineNumbers Skip(SideSet sides, int lines) => new(
        (sides & SideSet.Left) != 0 ? Left + lines : Left,
        (sides & SideSet.Right) != 0 ? Right + lines : Right,
        (sides & SideSet.Base) != 0 ? Base + lines : Base,
        (sides & SideSet.Result) != 0 ? Result + lines : Result);
}

[Flags]
internal enum SideSet : byte
{
    None = 0,
    Left = 1 << CompareSide.Left,
    Right = 1 << CompareSide.Right,
    Base = 1 << CompareSide.Base,
    Result = 1 << CompareSide.Result,
    Both = Left | Right,
    All = Both | Base | Result,
}

/// <summary>
/// Maps rows of the side-by-side view to lines. Only runs of rows are stored, so memory depends on the
/// number of differences and not on the size of the files.
/// </summary>
public sealed class RowMap
{
    /// <param name="First">The first line of the run on each side, or the next one on sides without a line.</param>
    private readonly record struct Run(long FirstRow, LineNumbers First, SideSet Sides, int Lines, RowKind Kind, int Hunk)
    {
        public int RowCount => Kind == RowKind.Hidden ? 1 : Lines;
        public long EndRow => FirstRow + RowCount;

        public bool HasLinesOn(CompareSide side) => (Sides & (SideSet)(1 << (int)side)) != 0;

        public int GetLine(CompareSide side, int offset) => HasLinesOn(side) ? First[side] + offset : -1;
    }

    private readonly List<Run> _runs = [];
    private readonly long[] _hunkRows;

    /// <param name="context">Show only this many equal lines around each difference, or all lines if null.</param>
    /// <param name="visibleLeftLine">An equal line that must be shown anyway, by its number on the left side.</param>
    public RowMap(TextDiff diff, int leftLineCount, int? context = null, int? visibleLeftLine = null)
    {
        _hunkRows = new long[diff.Hunks.Length];
        var next = new LineNumbers();
        for (int i = 0; i < diff.Hunks.Length; i++)
        {
            var hunk = diff.Hunks[i];
            AddEqual(next, SideSet.Both, hunk.LeftStart - next.Left, i > 0, true, context, visibleLeftLine - next.Left);
            StartHunk(i);
            foreach (var (kind, left, right, lines) in Arrange(hunk, diff.Alignments[i]))
            {
                var sides = kind switch { RowKind.LeftOnly => SideSet.Left, RowKind.RightOnly => SideSet.Right, _ => SideSet.Both };
                Add(kind, new LineNumbers(left, right), sides, lines, i);
            }

            next = new LineNumbers(hunk.LeftEnd, hunk.RightEnd);
        }

        AddEqual(next, SideSet.Both, leftLineCount - next.Left, diff.Hunks.Length > 0, false, context, visibleLeftLine - next.Left);
    }

    /// <summary>An empty map, to be filled from top to bottom.</summary>
    internal RowMap(int hunkCount) => _hunkRows = new long[hunkCount];

    public long RowCount { get; private set; }

    public int HunkCount => _hunkRows.Length;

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
                : new DiffRow(
                    run.Kind, run.GetLine(CompareSide.Left, offset), run.GetLine(CompareSide.Right, offset), run.Hunk,
                    BaseLine: run.GetLine(CompareSide.Base, offset), ResultLine: run.GetLine(CompareSide.Result, offset));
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
        return run.Kind == RowKind.Hidden ? run.FirstRow : run.FirstRow + line - run.First[side];
    }

    /// <summary>True if any of the lines from <paramref name="first"/> to <paramref name="last"/> is hidden.</summary>
    public bool IsAnyHidden(CompareSide side, int first, int last)
    {
        for (int run = FindRun(side, first); run < _runs.Count && _runs[run].First[side] <= last; run++)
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
    private int FindRun(CompareSide side, int line) => FindLastRun(run => run.First[side] <= line);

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

    /// <summary>
    /// Puts the lines of a hunk side by side: similar lines next to each other, and the lines between them from
    /// the top. A side without a line carries the number of its next one.
    /// </summary>
    internal static IEnumerable<(RowKind Kind, int Left, int Right, int Lines)> Arrange(DiffHunk hunk, IEnumerable<LinePair> pairs)
    {
        int left = 0, right = 0;
        foreach (var (leftEnd, rightEnd) in pairs.Append(new LinePair(hunk.LeftCount, hunk.RightCount)))
        {
            int both = Math.Min(leftEnd - left, rightEnd - right);
            if (both > 0) yield return (RowKind.Changed, hunk.LeftStart + left, hunk.RightStart + right, both);
            left += both;
            right += both;
            if (leftEnd > left) yield return (RowKind.LeftOnly, hunk.LeftStart + left, hunk.RightStart + right, leftEnd - left);
            left = leftEnd;
            if (rightEnd > right) yield return (RowKind.RightOnly, hunk.LeftStart + left, hunk.RightStart + right, rightEnd - right);
            right = rightEnd;

            // The pair itself. The end of the hunk is not one.
            if (left < hunk.LeftCount && right < hunk.RightCount)
            {
                yield return (RowKind.Changed, hunk.LeftStart + left++, hunk.RightStart + right++, 1);
            }
        }
    }

    /// <summary>Adds lines that are the same on all of the given sides.</summary>
    /// <param name="context">Show only this many of them next to a hunk, or all if null.</param>
    /// <param name="visible">Position of a line that must be shown in any case, counted from the first one.</param>
    internal void AddEqual(LineNumbers first, SideSet sides, int count, bool followsHunk, bool precedesHunk, int? context, int? visible)
    {
        if (context is not { } margin)
        {
            Add(RowKind.Equal, first, sides, count, -1);
            return;
        }

        int position = 0;
        if (followsHunk) Show(0, margin);
        if (visible is { } line && line >= 0 && line < count) Show(line - margin, line + margin + 1);
        if (precedesHunk) Show(count - margin, count);
        HideUntil(count);

        void Show(int from, int to)
        {
            HideUntil(Math.Clamp(from, position, count));
            to = Math.Clamp(to, position, count);
            Add(RowKind.Equal, first.Skip(sides, position), sides, to - position, -1);
            position = to;
        }

        void HideUntil(int end)
        {
            // Hiding a single line would not save any space.
            if (end - position > 1) Add(RowKind.Hidden, first.Skip(sides, position), SideSet.None, end - position, -1);
            else Add(RowKind.Equal, first.Skip(sides, position), sides, end - position, -1);
            position = end;
        }
    }

    /// <summary>Must be called before the rows of a hunk are added.</summary>
    internal void StartHunk(int hunk) => _hunkRows[hunk] = RowCount;

    /// <summary>Adds rows at the end. Their lines have to follow those of the rows before.</summary>
    /// <param name="first">On sides without a line in these rows, the next line.</param>
    internal void Add(RowKind kind, LineNumbers first, SideSet sides, int lines, int hunk)
    {
        if (lines == 0) return;
        if (kind != RowKind.Hidden && _runs.Count > 0 && _runs[^1] is var last && last.Kind == kind && last.Hunk == hunk && last.Sides == sides)
        {
            _runs[^1] = last with { Lines = last.Lines + lines };
        }
        else
        {
            _runs.Add(new Run(RowCount, first, sides, lines, kind, hunk));
        }

        RowCount = _runs[^1].EndRow;
    }
}
