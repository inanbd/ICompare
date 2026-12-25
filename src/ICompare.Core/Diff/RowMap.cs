namespace ICompare.Core.Diff;

public enum RowKind : byte
{
    Equal,
    Changed,
    LeftOnly,
    RightOnly,

    /// <summary>Stands for lines that are not shown, because they are equal or their differences do not count.</summary>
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
    /// <param name="Hunk">The difference that the rows belong to. For a hidden row, one that it stands for.</param>
    private readonly record struct Run(long FirstRow, LineNumbers First, SideSet Sides, int Lines, RowKind Kind, int Hunk)
    {
        public int RowCount => Kind == RowKind.Hidden ? 1 : Lines;
        public long EndRow => FirstRow + RowCount;

        public bool HasLinesOn(CompareSide side) => (Sides & (SideSet)(1 << (int)side)) != 0;

        public int GetLine(CompareSide side, int offset) => HasLinesOn(side) ? First[side] + offset : -1;
    }

    private readonly List<Run> _runs = [];
    private readonly long[] _hunkRows;

    /// <summary>The last difference that does not count and has a row of its own.</summary>
    private int _lastShown = -1;

    /// <param name="context">Show only differences that count, with this many lines around each, or all lines if null.</param>
    /// <param name="visible">A line that must be shown anyway.</param>
    public RowMap(TextDiff diff, int leftLineCount, int? context = null, (CompareSide Side, int Line)? visible = null)
    {
        _hunkRows = new long[diff.Hunks.Length];

        // Rows since the last difference that counts. Some of them may have to be hidden.
        var between = new List<Run>();
        var next = new LineNumbers();
        bool followsHunk = false;
        for (int i = 0; i < diff.Hunks.Length; i++)
        {
            var hunk = diff.Hunks[i];
            bool canHide = hunk.IsUnimportant && context is not null;
            between.Add(new Run(0, next, SideSet.Both, hunk.LeftStart - next.Left, RowKind.Equal, -1));
            if (!canHide)
            {
                AddBetween(between, followsHunk, true, context, visible);
                between.Clear();
                StartHunk(i);
                followsHunk = true;
            }

            foreach (var (kind, left, right, lines) in Arrange(hunk, diff.Alignments[i]))
            {
                var sides = kind switch { RowKind.LeftOnly => SideSet.Left, RowKind.RightOnly => SideSet.Right, _ => SideSet.Both };
                if (canHide) between.Add(new Run(0, new LineNumbers(left, right), sides, lines, kind, i));
                else Add(kind, new LineNumbers(left, right), sides, lines, i);
            }

            next = new LineNumbers(hunk.LeftEnd, hunk.RightEnd);
        }

        between.Add(new Run(0, next, SideSet.Both, leftLineCount - next.Left, RowKind.Equal, -1));
        AddBetween(between, followsHunk, false, context, visible);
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

    /// <summary>The number of rows a hunk takes up. None if it is hidden.</summary>
    public long GetHunkRowCount(int hunk)
    {
        int run = FindRun(_hunkRows[hunk]);
        while (run < _runs.Count && _runs[run].Hunk == hunk && _runs[run].Kind != RowKind.Hidden) run++;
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

    /// <summary>True if a hidden row stands for differences that do not count, and not only for equal lines.</summary>
    public bool HidesDifferences(long row) => _runs[FindRun(row)] is { Kind: RowKind.Hidden, Hunk: >= 0 };

    /// <summary>The first line that a hidden row stands for, or the next one if there is none on that side.</summary>
    public int GetHiddenLine(CompareSide side, long row) => _runs[FindRun(row)].First[side];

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

    /// <summary>The first hunk at or after a row. Several that are hidden can be in the same one.</summary>
    private int LowerBound(long row)
    {
        int low = 0, high = _hunkRows.Length;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if (_hunkRows[middle] < row) low = middle + 1;
            else high = middle;
        }

        return low;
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
    /// <param name="visible">A line that must be shown in any case.</param>
    internal void AddEqual(
        LineNumbers first, SideSet sides, int count, bool followsHunk, bool precedesHunk, int? context, (CompareSide Side, int Line)? visible) =>
        AddBetween([new Run(0, first, sides, count, RowKind.Equal, -1)], followsHunk, precedesHunk, context, visible);

    /// <summary>Adds the rows between two differences that count.</summary>
    private void AddBetween(List<Run> runs, bool followsHunk, bool precedesHunk, int? context, (CompareSide Side, int Line)? visible)
    {
        long count = runs.Sum(run => (long)run.Lines);
        if (context is not { } margin)
        {
            foreach (var run in runs) Add(run.Kind, run.First, run.Sides, run.Lines, run.Hunk);
            return;
        }

        // The place that has been reached: a run, a line in it, and the number of rows before.
        int current = 0, offset = 0;
        long position = 0;
        if (followsHunk) Show(0, margin);
        if (FindVisible() is { } row) Show(row - margin, row + margin + 1);
        if (precedesHunk) Show(count - margin, count);
        HideUntil(count);

        long? FindVisible()
        {
            if (visible is not { } line) return null;
            long before = 0;
            foreach (var run in runs)
            {
                int index = line.Line - run.First[line.Side];
                if (run.HasLinesOn(line.Side) && index >= 0 && index < run.Lines) return before + index;
                before += run.Lines;
            }

            return null;
        }

        void Show(long from, long to)
        {
            HideUntil(Math.Clamp(from, position, count));
            GoOnTo(Math.Clamp(to, position, count), (run, start, lines) =>
            {
                if (run.Hunk >= 0 && run.Hunk != _lastShown)
                {
                    StartHunk(run.Hunk);
                    _lastShown = run.Hunk;
                }

                Add(run.Kind, run.First.Skip(run.Sides, start), run.Sides, lines, run.Hunk);
            });
        }

        void HideUntil(long end)
        {
            // Hiding a single line would not save any space.
            if (end - position <= 1)
            {
                if (end > position) Show(position, end);
                return;
            }

            LineNumbers? first = null;
            int hunk = -1;
            int hidden = (int)Math.Min(int.MaxValue, end - position);
            GoOnTo(end, (run, start, _) =>
            {
                first ??= run.First.Skip(run.Sides, start);
                if (run.Hunk < 0) return;
                hunk = run.Hunk;
                if (hunk != _lastShown) StartHunk(hunk);
            });
            Add(RowKind.Hidden, first!.Value, SideSet.None, hidden, hunk);
        }

        void GoOnTo(long end, Action<Run, int, int> use)
        {
            while (position < end)
            {
                var run = runs[current];
                int lines = (int)Math.Min(run.Lines - offset, end - position);
                if (lines > 0) use(run, offset, lines);
                position += lines;
                offset += lines;
                if (offset < run.Lines) continue;
                current++;
                offset = 0;
            }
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
