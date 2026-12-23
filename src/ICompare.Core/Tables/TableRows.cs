using System.Collections.Immutable;

namespace ICompare.Core.Tables;

/// <summary>The rows of one table without the one that has the names, in the form in which they are compared.</summary>
internal sealed class TableRows
{
    private readonly Table _table;
    private readonly int _first;
    private readonly TableOptions _options;
    private readonly int[] _compared;
    private readonly int[] _keys;
    private int _columnCount;

    public TableRows(Table table, int first, ImmutableArray<TableColumn> columns, CompareSide side, TableOptions options)
    {
        _table = table;
        _first = Math.Min(first, table.RowCount);
        _options = options;

        // The order must be the same for both sides.
        _compared = [.. columns.Where(column => column.IsCompared || column.IsKey).Select(column => column.GetIndex(side))];
        _keys = [.. columns.Where(column => column.IsKey).Select(column => column.GetIndex(side))];
    }

    public int Count => _table.RowCount - _first;

    /// <summary>How many columns are compared.</summary>
    public int ComparedCount => _compared.Length;

    /// <summary>The largest number of cells in a row. Known after <see cref="Hash"/>.</summary>
    public int ColumnCount => _columnCount;

    /// <summary>A number for each row that is the same for rows that count as equal.</summary>
    public ulong[] Hash(IProgress<double>? progress, CancellationToken cancellationToken) => HashColumns(_compared, progress, cancellationToken);

    /// <summary>The same, but only for the columns that tell which rows belong together.</summary>
    public ulong[] HashKeys(CancellationToken cancellationToken) => HashColumns(_keys, null, cancellationToken);

    /// <summary>The same for some rows and a single one of the compared columns.</summary>
    public ulong[] HashColumn(int column, int start, int count, CancellationToken cancellationToken)
    {
        var hashes = new ulong[count];
        int[] columns = [_compared[column]];
        _table.ForEachRow(
            _first + start, _first + start + count, CreateNormalizer,
            (row, cells, normalizer) => hashes[row - _first - start] = normalizer.Hash(cells, columns), null, cancellationToken);
        return hashes;
    }

    /// <summary>A number for each compared cell of some rows. 0 for empty cells.</summary>
    public ulong[][] HashCells(RowReader reader, int start, int count)
    {
        var normalizer = CreateNormalizer();
        var hashes = new ulong[count][];
        int[] column = new int[1];
        for (int i = 0; i < count; i++)
        {
            reader.Read(_table.GetBounds(_first + start + i));
            var row = hashes[i] = new ulong[_compared.Length];
            for (int j = 0; j < row.Length; j++)
            {
                column[0] = _compared[j];
                if (reader.Cells[column[0]].Length > 0) row[j] = normalizer.Hash(reader.Cells, column);
            }
        }

        return hashes;
    }

    public RowReader CreateReader() => _table.CreateReader();

    private CellNormalizer CreateNormalizer() => new(_options, _table.HasDecimalCommas);

    private ulong[] HashColumns(int[] columns, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var hashes = new ulong[Count];
        _table.ForEachRow(
            _first, _table.RowCount, CreateNormalizer,
            (row, cells, normalizer) =>
            {
                hashes[row - _first] = normalizer.Hash(cells, columns);
                int count = Volatile.Read(ref _columnCount);
                while (cells.Count > count) count = Math.Max(count, Interlocked.CompareExchange(ref _columnCount, cells.Count, count));
            },
            progress, cancellationToken);
        return hashes;
    }
}
