using ICompare.Core.Diff;

namespace ICompare.Core.Tables;

/// <summary>
/// Finds the rows of two tables that belong together. Returns the rows of both sides in the order in which to show
/// them, with -1 where one side has none.
/// </summary>
internal static class RowMatcher
{
    /// <summary>How many pairs of rows are compared cell by cell where the tables differ.</summary>
    private const int MaxCandidates = 10_000;

    /// <summary>Rows must have this part of their cells in common to belong together.</summary>
    private const double MinimumSimilarity = 0.3;

    /// <summary>How many rows are looked at to choose the column that tells most about which rows belong together.</summary>
    private const int SampleRows = 1000;

    /// <summary>Matches rows in their order, like the lines of a text.</summary>
    public static (int[] Left, int[] Right) MatchInOrder(
        TableRows left, TableRows right, ulong[] leftHashes, ulong[] rightHashes, CancellationToken cancellationToken)
    {
        var hunks = SequenceDiffer.Diff(leftHashes, rightHashes, cancellationToken);

        // Most differences are small, but there can be many of them.
        var matches = new List<LinePair>?[hunks.Count];
        Parallelism.ForEach(
            Enumerable.Range(0, hunks.Count).Where(i => hunks[i] is { LeftCount: > 0, RightCount: > 0 } hunk && (hunk.LeftCount > 1 || hunk.RightCount > 1)),
            cancellationToken,
            () => (Left: left.CreateReader(), Right: right.CreateReader()),
            (i, readers) =>
            {
                if (IsSmall(hunks[i])) matches[i] = MatchCells(hunks[i], left, right, readers.Left, readers.Right);
            },
            readers =>
            {
                readers.Left.Dispose();
                readers.Right.Dispose();
            });
        for (int i = 0; i < hunks.Count; i++)
        {
            if (hunks[i] is { LeftCount: > 0, RightCount: > 0 } hunk && !IsSmall(hunk)) matches[i] = MatchColumn(hunk, left, right, cancellationToken);
        }

        var output = new Output(left.Count + right.Count);
        int leftRow = 0, rightRow = 0;
        for (int i = 0; i < hunks.Count; i++)
        {
            var hunk = hunks[i];
            while (leftRow < hunk.LeftStart) output.Add(leftRow++, rightRow++);
            foreach (var match in matches[i] ?? [])
            {
                AddGap(hunk.LeftStart + match.Left, hunk.RightStart + match.Right);
                output.Add(leftRow++, rightRow++);
            }

            AddGap(hunk.LeftEnd, hunk.RightEnd);
        }

        while (leftRow < left.Count) output.Add(leftRow++, rightRow++);
        return output.ToArrays();

        void AddGap(int leftEnd, int rightEnd)
        {
            // As many on both sides are probably the same rows with other values.
            bool arePairs = leftEnd - leftRow == rightEnd - rightRow;
            while (arePairs && leftRow < leftEnd) output.Add(leftRow++, rightRow++);
            while (leftRow < leftEnd) output.Add(leftRow++, -1);
            while (rightRow < rightEnd) output.Add(-1, rightRow++);
        }
    }

    /// <summary>
    /// Matches rows with the same key, wherever they are. They are shown in the order of the left side, and rows
    /// that are only on the right come after the one that is before them there.
    /// </summary>
    public static (int[] Left, int[] Right) MatchByKey(TableRows left, TableRows right, CancellationToken cancellationToken)
    {
        ulong[] leftKeys = left.HashKeys(cancellationToken), rightKeys = right.HashKeys(cancellationToken);
        int[] leftOrder = [], rightOrder = [];
        Parallel.Invoke(() => leftOrder = Sort(leftKeys), () => rightOrder = Sort(rightKeys));
        cancellationToken.ThrowIfCancellationRequested();

        // Where a key is there several times, the first ones belong together, and so on.
        var partners = new int[left.Count];
        Array.Fill(partners, -1);
        var isMatched = new int[right.Count];
        Array.Fill(isMatched, -1);
        for (int l = 0, r = 0; l < leftKeys.Length && r < rightKeys.Length;)
        {
            if (leftKeys[l] < rightKeys[r])
            {
                l++;
            }
            else if (leftKeys[l] > rightKeys[r])
            {
                r++;
            }
            else
            {
                partners[leftOrder[l]] = rightOrder[r];
                isMatched[rightOrder[r++]] = leftOrder[l++];
            }
        }

        // Count what comes after each left row, with one more place for what comes first.
        var starts = new int[left.Count + 2];
        ForEachRightOnly((_, before) => starts[before + 2]++);
        for (int i = 1; i < starts.Length; i++) starts[i] += starts[i - 1];
        var rightOnly = new int[starts[^1]];
        var next = starts.AsSpan(0, left.Count + 1).ToArray();
        ForEachRightOnly((row, before) => rightOnly[next[before + 1]++] = row);

        var output = new Output(left.Count + rightOnly.Length);
        for (int row = -1; row < left.Count; row++)
        {
            if (row >= 0) output.Add(row, partners[row]);
            for (int i = starts[row + 1]; i < starts[row + 2]; i++) output.Add(-1, rightOnly[i]);
        }

        return output.ToArrays();

        void ForEachRightOnly(Action<int, int> action)
        {
            int before = -1;
            for (int row = 0; row < isMatched.Length; row++)
            {
                if (isMatched[row] >= 0) before = isMatched[row];
                else action(row, before);
            }
        }
    }

    /// <summary>Sorts hashes, and returns where they were. Equal ones stay in their order.</summary>
    private static int[] Sort(ulong[] hashes)
    {
        var order = new int[hashes.Length];
        for (int i = 0; i < order.Length; i++) order[i] = i;
        Array.Sort(hashes, order);
        for (int start = 0; start < hashes.Length;)
        {
            int end = start + 1;
            while (end < hashes.Length && hashes[end] == hashes[start]) end++;
            if (end - start > 1) order.AsSpan(start, end - start).Sort();
            start = end;
        }

        return order;
    }

    private static bool IsSmall(DiffHunk hunk) => (long)hunk.LeftCount * hunk.RightCount <= MaxCandidates;

    /// <summary>Finds the pairs of rows that have most in common, in the same order on both sides.</summary>
    /// <returns>Rows counted from the start of the difference.</returns>
    private static List<LinePair> MatchCells(DiffHunk hunk, TableRows left, TableRows right, RowReader leftReader, RowReader rightReader)
    {
        var leftCells = left.HashCells(leftReader, hunk.LeftStart, hunk.LeftCount);
        var rightCells = right.HashCells(rightReader, hunk.RightStart, hunk.RightCount);

        // A name says more than a column with the same value everywhere.
        var weights = new double[left.ComparedCount];
        for (int column = 0; column < weights.Length; column++)
        {
            var values = leftCells.Concat(rightCells).Select(row => row[column]).ToHashSet();
            weights[column] = (double)values.Count / (leftCells.Length + rightCells.Length);
        }

        double total = weights.Sum();
        var best = new double[leftCells.Length + 1, rightCells.Length + 1];
        for (int l = leftCells.Length - 1; l >= 0; l--)
        {
            for (int r = rightCells.Length - 1; r >= 0; r--)
            {
                double similarity = GetSimilarity(l, r);
                best[l, r] = Math.Max(Math.Max(best[l + 1, r], best[l, r + 1]), similarity > 0 ? similarity + best[l + 1, r + 1] : 0);
            }
        }

        var pairs = new List<LinePair>();
        for (int l = 0, r = 0; l < leftCells.Length && r < rightCells.Length;)
        {
            double similarity = GetSimilarity(l, r);
            if (similarity > 0 && best[l, r] == similarity + best[l + 1, r + 1]) pairs.Add(new LinePair(l++, r++));
            else if (best[l, r] == best[l + 1, r]) l++;
            else r++;
        }

        return pairs;

        double GetSimilarity(int l, int r)
        {
            double equal = 0;
            for (int column = 0; column < weights.Length; column++)
            {
                if (leftCells[l][column] != 0 && leftCells[l][column] == rightCells[r][column]) equal += weights[column];
            }

            return equal >= total * MinimumSimilarity ? equal : 0;
        }
    }

    /// <summary>
    /// Matches many rows by the values of a single column. This is for tables in which another column differs in
    /// every row, for example a time.
    /// </summary>
    private static List<LinePair> MatchColumn(DiffHunk hunk, TableRows left, TableRows right, CancellationToken cancellationToken)
    {
        int column = ChooseColumn(hunk, left, right);
        if (column < 0) return [];
        var leftHashes = left.HashColumn(column, hunk.LeftStart, hunk.LeftCount, cancellationToken);
        var rightHashes = right.HashColumn(column, hunk.RightStart, hunk.RightCount, cancellationToken);
        var pairs = new List<LinePair>();
        int leftRow = 0, rightRow = 0;
        foreach (var gap in SequenceDiffer.Diff(leftHashes, rightHashes, cancellationToken))
        {
            while (leftRow < gap.LeftStart) pairs.Add(new LinePair(leftRow++, rightRow++));
            (leftRow, rightRow) = (gap.LeftEnd, gap.RightEnd);
        }

        while (leftRow < hunk.LeftCount) pairs.Add(new LinePair(leftRow++, rightRow++));
        return pairs;
    }

    /// <summary>Finds the column that has the most different values which are there on both sides, or -1.</summary>
    private static int ChooseColumn(DiffHunk hunk, TableRows left, TableRows right)
    {
        using RowReader leftReader = left.CreateReader(), rightReader = right.CreateReader();
        var leftCells = left.HashCells(leftReader, hunk.LeftStart, Math.Min(hunk.LeftCount, SampleRows));
        var rightCells = right.HashCells(rightReader, hunk.RightStart, Math.Min(hunk.RightCount, SampleRows));
        var (best, bestCount) = (-1, 0);
        for (int column = 0; column < left.ComparedCount; column++)
        {
            var values = leftCells.Select(row => row[column]).ToHashSet();
            values.IntersectWith(rightCells.Select(row => row[column]));
            values.Remove(0);
            if (values.Count > bestCount) (best, bestCount) = (column, values.Count);
        }

        return best;
    }

    private sealed class Output(int capacity)
    {
        private readonly int[] _left = new int[capacity];
        private readonly int[] _right = new int[capacity];
        private int _count;

        public void Add(int left, int right)
        {
            _left[_count] = left;
            _right[_count++] = right;
        }

        public (int[] Left, int[] Right) ToArrays() => (_left[.._count], _right[.._count]);
    }
}
