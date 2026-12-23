using System.Collections.Immutable;
using ICompare.Core.Diff;

namespace ICompare.Core.Tables;

/// <summary>Which rows of two tables belong together, and where they differ. Pairs are counted from the top.</summary>
public sealed class TableDiff
{
    private readonly int[] _left;
    private readonly int[] _right;

    internal TableDiff(ImmutableArray<TableColumn> columns, bool hasNames, int[] left, int[] right, TextDiff hunks, ImmutableArray<RowKind> kinds, long[] counts)
    {
        Columns = columns;
        HasNames = hasNames;
        _left = left;
        _right = right;
        Hunks = hunks;
        HunkKinds = kinds;
        (ChangedCount, LeftOnlyCount, RightOnlyCount) = (counts[0], counts[1], counts[2]);
    }

    public ImmutableArray<TableColumn> Columns { get; }

    /// <summary>True if the first row of both tables has the names of the columns. It is not part of any pair.</summary>
    public bool HasNames { get; }

    public int PairCount => _left.Length;

    public long ChangedCount { get; }

    public long LeftOnlyCount { get; }

    public long RightOnlyCount { get; }

    public bool HasDifferences => ChangedCount + LeftOnlyCount + RightOnlyCount > 0;

    /// <summary>The kind of each run of rows with differences. <see cref="RowKind.Changed"/> if there are several.</summary>
    public ImmutableArray<RowKind> HunkKinds { get; }

    /// <summary>The runs of pairs with differences, in the form that <see cref="RowMap"/> needs: with a pair instead of a line on both sides.</summary>
    internal TextDiff Hunks { get; }

    /// <summary>The row of a table that is in a pair, or -1.</summary>
    public int GetRow(CompareSide side, int pair) => (side == CompareSide.Left ? _left : _right)[pair];
}
