using System.Collections.Immutable;
using ICompare.Core.Diff;

namespace ICompare.Core.Tables;

/// <summary>Compares two tables row by row.</summary>
public static class TableComparer
{
    /// <summary>Takes some seconds for files of 1 GB.</summary>
    public static TableDiff Compare(
        Table left, Table right, TableOptions options, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        bool hasNames = options.HasNames ?? TableColumns.HaveNames(left, right);
        int leftColumns = CountColumns(left, cancellationToken), rightColumns = CountColumns(right, cancellationToken);
        while (true)
        {
            var columns = TableColumns.Match(left, right, leftColumns, rightColumns, hasNames, options);
            int first = hasNames ? 1 : 0;
            var leftRows = new TableRows(left, first, columns, CompareSide.Left, options);
            var rightRows = new TableRows(right, first, columns, CompareSide.Right, options);
            var leftHashes = leftRows.Hash(progress.Part(0, 0.4), cancellationToken);
            var rightHashes = rightRows.Hash(progress.Part(0.4, 0.8), cancellationToken);

            // A later row can have more cells than the ones that were looked at.
            if (leftRows.ColumnCount > leftColumns || rightRows.ColumnCount > rightColumns)
            {
                (leftColumns, rightColumns) = (Math.Max(leftColumns, leftRows.ColumnCount), Math.Max(rightColumns, rightRows.ColumnCount));
                continue;
            }

            var pairs = columns.Any(column => column.IsKey)
                ? RowMatcher.MatchByKey(leftRows, rightRows, cancellationToken)
                : RowMatcher.MatchInOrder(leftRows, rightRows, leftHashes, rightHashes, cancellationToken);
            return Create(columns, hasNames, first, pairs, leftHashes, rightHashes);
        }
    }

    private static int CountColumns(Table table, CancellationToken cancellationToken)
    {
        int count = 0;
        using var reader = table.CreateReader();
        for (int row = 0; row < Math.Min(table.RowCount, Table.SampleRows); row++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            reader.Read(table.GetBounds(row));
            count = Math.Max(count, reader.Cells.Count);
        }

        return count;
    }

    private static TableDiff Create(
        ImmutableArray<TableColumn> columns, bool hasNames, int first, (int[] Left, int[] Right) pairs, ulong[] leftHashes, ulong[] rightHashes)
    {
        var (left, right) = pairs;
        var hunks = ImmutableArray.CreateBuilder<DiffHunk>();
        var kinds = ImmutableArray.CreateBuilder<RowKind>();
        var counts = new long[3];
        for (int pair = 0; pair < left.Length; pair++)
        {
            var kind = left[pair] < 0 ? RowKind.RightOnly : right[pair] < 0 ? RowKind.LeftOnly
                : leftHashes[left[pair]] == rightHashes[right[pair]] ? RowKind.Equal : RowKind.Changed;
            if (left[pair] >= 0) left[pair] += first;
            if (right[pair] >= 0) right[pair] += first;
            if (kind == RowKind.Equal) continue;
            counts[(int)kind - 1]++;
            if (hunks.Count > 0 && hunks[^1].LeftEnd == pair)
            {
                int count = hunks[^1].LeftCount + 1;
                hunks[^1] = hunks[^1] with { LeftCount = count, RightCount = count };
                if (kinds[^1] != kind) kinds[^1] = RowKind.Changed;
            }
            else
            {
                hunks.Add(new DiffHunk(pair, 1, pair, 1));
                kinds.Add(kind);
            }
        }

        var alignments = ImmutableArray.CreateBuilder<ImmutableArray<LinePair>>(hunks.Count);
        for (int i = 0; i < hunks.Count; i++) alignments.Add([]);
        return new TableDiff(columns, hasNames, left, right, new TextDiff(hunks.ToImmutable(), alignments.MoveToImmutable(), false), kinds.ToImmutable(), counts);
    }
}
