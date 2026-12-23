namespace ICompare.Core.Diff;

public enum RowKind : byte
{
    Equal,
    Changed,
    LeftOnly,
    RightOnly,
}

/// <summary>One row of the side-by-side view. A line number of -1 is a gap.</summary>
public readonly record struct DiffRow(RowKind Kind, int LeftLine, int RightLine, int Hunk);

/// <summary>
/// Maps rows of the side-by-side view to lines. Only runs of rows are stored, so memory depends on the
/// number of differences and not on the size of the files.
/// </summary>
public sealed class RowMap
{
    private readonly record struct Run(long FirstRow, int Count, int Left, int Right, RowKind Kind, int Hunk);

    private readonly List<Run> _runs = [];
    private readonly long[] _hunkRows;

    public RowMap(TextDiff diff, int leftLineCount, int rightLineCount)
    {
        _hunkRows = new long[diff.Hunks.Length];
        int left = 0;
        for (int i = 0; i < diff.Hunks.Length; i++)
        {
            var hunk = diff.Hunks[i];
            Add(RowKind.Equal, left, hunk.RightStart - (hunk.LeftStart - left), hunk.LeftStart - left, -1);
            _hunkRows[i] = RowCount;
            AddHunk(hunk, diff.Alignments[i], i);
            left = hunk.LeftEnd;
        }

        int rest = leftLineCount - left;
        Add(RowKind.Equal, left, rightLineCount - rest, rest, -1);
    }

    public long RowCount { get; private set; }

    public DiffRow this[long row]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfNegative(row);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(row, RowCount);
            int low = 0, high = _runs.Count - 1;
            while (low < high)
            {
                int middle = (low + high + 1) >>> 1;
                if (_runs[middle].FirstRow <= row) low = middle;
                else high = middle - 1;
            }

            var run = _runs[low];
            int offset = (int)(row - run.FirstRow);
            return new DiffRow(run.Kind, run.Left < 0 ? -1 : run.Left + offset, run.Right < 0 ? -1 : run.Right + offset, run.Hunk);
        }
    }

    /// <summary>The first row of a hunk.</summary>
    public long GetHunkRow(int hunk) => _hunkRows[hunk];

    /// <summary>The number of rows a hunk takes up.</summary>
    public long GetHunkRowCount(int hunk)
    {
        long end = _hunkRows[hunk];
        while (end < RowCount && this[end].Hunk == hunk) end = GetRunEnd(end);
        return end - _hunkRows[hunk];
    }

    /// <summary>The first hunk that starts after <paramref name="row"/>, or -1.</summary>
    public int FindHunkAfter(long row)
    {
        int index = LowerBound(row + 1);
        return index < _hunkRows.Length ? index : -1;
    }

    /// <summary>The last hunk that starts before <paramref name="row"/>, or -1.</summary>
    public int FindHunkBefore(long row) => LowerBound(row) - 1;

    private int LowerBound(long row)
    {
        int index = Array.BinarySearch(_hunkRows, row);
        return index >= 0 ? index : ~index;
    }

    private long GetRunEnd(long row)
    {
        int low = 0, high = _runs.Count - 1;
        while (low < high)
        {
            int middle = (low + high + 1) >>> 1;
            if (_runs[middle].FirstRow <= row) low = middle;
            else high = middle - 1;
        }

        return _runs[low].FirstRow + _runs[low].Count;
    }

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
            Add(RowKind.LeftOnly, hunk.LeftStart + left, -1, leftEnd - left, index);
            Add(RowKind.RightOnly, -1, hunk.RightStart + right, rightEnd - right, index);
            left = leftEnd;
            right = rightEnd;
        }
    }

    private void Add(RowKind kind, int left, int right, int count, int hunk)
    {
        if (count == 0) return;
        if (kind == RowKind.Changed && _runs.Count > 0 && _runs[^1] is var last && last.Kind == kind && last.Hunk == hunk)
        {
            _runs[^1] = last with { Count = last.Count + count };
        }
        else
        {
            _runs.Add(new Run(RowCount, count, left, right, kind, hunk));
        }

        RowCount += count;
    }
}
