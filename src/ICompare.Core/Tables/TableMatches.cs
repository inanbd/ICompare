using System.Buffers;
using System.Text.RegularExpressions;
using ICompare.Core.Editing;

namespace ICompare.Core.Tables;

/// <summary>A cell that was found by a search.</summary>
public readonly record struct TableMatch(int Pair, CompareSide Side, int Column) : IComparable<TableMatch>
{
    /// <summary>From top to bottom, and in the same row from the left to the right of the screen.</summary>
    public int CompareTo(TableMatch other)
    {
        int order = Pair.CompareTo(other.Pair);
        if (order == 0) order = Side.CompareTo(other.Side);
        return order == 0 ? Column.CompareTo(other.Column) : order;
    }
}

/// <summary>All cells that a search found, in order.</summary>
public sealed class TableMatches
{
    private const int MaxMatches = 1_000_000;

    private readonly TableMatch[] _matches;

    private TableMatches(TableDiff diff, TableMatch[] matches, bool isComplete)
    {
        Diff = diff;
        _matches = matches;
        IsComplete = isComplete;
    }

    /// <summary>The comparison that was searched. The matches do not fit to others.</summary>
    public TableDiff Diff { get; }

    public int Count => _matches.Length;

    /// <summary>False if there were too many matches to list them all.</summary>
    public bool IsComplete { get; }

    public TableMatch this[int index] => _matches[index];

    /// <summary>The place of a cell in the list. If it is not there, the complement of the place of the next one.</summary>
    public int IndexOf(TableMatch cell) => Array.BinarySearch(_matches, cell);

    internal static TableMatches Find(TableCompareSession session, TableDiff diff, Regex regex, SearchQuery query, CancellationToken cancellationToken)
    {
        // Most rows do not contain the text at all, which is much faster to find out than with an expression for each cell.
        var quick = query.IsRegex ? null : SearchValues.Create([query.Text], query.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

        // The rows of the right table can be in any order, so read both files from top to bottom and sort later.
        var found = new List<(CompareSide Side, int Row, int Column)>();
        foreach (var side in (ReadOnlySpan<CompareSide>)[CompareSide.Left, CompareSide.Right])
        {
            var table = session.GetTable(side);
            var columns = diff.Columns.Select((column, i) => (Index: column.GetIndex(side), Column: i)).Where(column => column.Index >= 0).ToArray();
            table.ForEachRow(
                Math.Min(diff.HasNames ? 1 : 0, table.RowCount), table.RowCount, () => 0,
                (row, cells, _) =>
                {
                    if (quick is not null && !cells.Text.ContainsAny(quick)) return;
                    foreach (var (index, column) in columns)
                    {
                        if (!regex.IsMatch(cells[index])) continue;
                        lock (found)
                        {
                            if (found.Count <= MaxMatches) found.Add((side, row, column));
                        }
                    }
                },
                null, cancellationToken);
        }

        var pairs = new int[2][];
        foreach (var side in (ReadOnlySpan<CompareSide>)[CompareSide.Left, CompareSide.Right])
        {
            var pairOf = pairs[(int)side] = new int[session.GetTable(side).RowCount];
            for (int pair = 0; pair < diff.PairCount; pair++)
            {
                if (diff.GetRow(side, pair) is >= 0 and var row) pairOf[row] = pair;
            }
        }

        var matches = found.Take(MaxMatches).Select(match => new TableMatch(pairs[(int)match.Side][match.Row], match.Side, match.Column)).ToArray();
        Array.Sort(matches);
        return new TableMatches(diff, matches, found.Count <= MaxMatches);
    }
}
