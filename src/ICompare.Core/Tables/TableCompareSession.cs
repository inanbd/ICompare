using ICompare.Core.Diff;
using ICompare.Core.Text;

namespace ICompare.Core.Tables;

/// <summary>A row prepared for drawing. All cells are in the order of the columns of the comparison.</summary>
/// <param name="Pair">Which pair of rows it shows, or the first one that is hidden.</param>
/// <param name="HiddenRows">How many equal rows this one stands for, or 0.</param>
/// <param name="LeftRow">Counted from 0, with the row that has the names. -1 if there is none.</param>
/// <param name="Left">Null for cells that do not exist.</param>
/// <param name="IsDifferent">Tells for each column if the values of an existing pair differ and that counts.</param>
public sealed record TableRow(RowKind Kind, int Pair, int HiddenRows, int LeftRow, int RightRow, string?[] Left, string?[] Right, bool[] IsDifferent)
{
    public int GetRow(CompareSide side) => side == CompareSide.Left ? LeftRow : RightRow;

    public string?[] GetCells(CompareSide side) => side == CompareSide.Left ? Left : Right;
}

/// <summary>
/// Two open tables that are compared, with a cursor and the rows to show. Methods must be called from one thread at
/// a time.
/// </summary>
public sealed class TableCompareSession : IDisposable
{
    private readonly Table[] _tables;
    private CellNormalizer[] _normalizers = [];
    private int[]? _leftPairs, _rightPairs;

    private TableCompareSession(Table left, Table right, TableOptions options, TableDiff diff)
    {
        _tables = [left, right];
        Options = options;
        Diff = diff;
        Rows = null!;
        SetDiff(options, diff);
    }

    /// <summary>Raised when other rows are shown.</summary>
    public event EventHandler? RowsChanged;

    /// <summary>Raised when the cursor changed.</summary>
    public event EventHandler? Moved;

    public Table Left => _tables[0];

    public Table Right => _tables[1];

    public TableOptions Options { get; private set; }

    public TableDiff Diff { get; private set; }

    /// <summary>The rows to show. Their line numbers are pairs of <see cref="Diff"/>.</summary>
    public RowMap Rows { get; private set; }

    /// <summary>Hides rows without differences.</summary>
    public bool ShowsOnlyDifferences { get; private set; }

    /// <summary>The side with the cursor.</summary>
    public CompareSide Side { get; private set; }

    /// <summary>The pair of rows with the cursor.</summary>
    public int Pair { get; private set; }

    /// <summary>The column with the cursor.</summary>
    public int Column { get; private set; }

    /// <param name="leftSheet">Which sheet of an Excel file to open. Null for the first one.</param>
    /// <param name="rightSheet">Null for the one with the same name as on the left, or else the first one.</param>
    /// <exception cref="NotSupportedException">A file is not a table.</exception>
    public static Task<TableCompareSession> OpenAsync(
        string leftPath, string rightPath, TableOptions? options = null, string? leftSheet = null, string? rightSheet = null,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            // An Excel file is read by a single thread, so read both at the same time.
            using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var opening = Task.Run(() => Table.Open(rightPath, rightSheet ?? leftSheet, null, stopping.Token), CancellationToken.None);
            Table? left = null, right = null;
            try
            {
                left = Table.Open(leftPath, leftSheet, progress.Part(0, 0.5), cancellationToken);
                right = opening.GetAwaiter().GetResult();
                if (rightSheet is null && right.Sheet != left.Sheet && right.Sheets.Contains(left.Sheet, StringComparer.OrdinalIgnoreCase))
                {
                    right.Dispose();
                    right = Table.Open(rightPath, left.Sheet, null, cancellationToken);
                }

                options ??= new TableOptions();
                return new TableCompareSession(left, right, options, TableComparer.Compare(left, right, options, progress.Part(0.5, 1), cancellationToken));
            }
            catch
            {
                stopping.Cancel();
                if (right is null) _ = DisposeAsync(opening);
                left?.Dispose();
                right?.Dispose();
                throw;
            }
        }, cancellationToken);

    /// <summary>For tests.</summary>
    internal static TableCompareSession FromText(string left, string right, TableOptions? options = null)
    {
        var (leftTable, rightTable) = (Table.FromText(left), Table.FromText(right));
        options ??= new TableOptions();
        return new TableCompareSession(leftTable, rightTable, options, TableComparer.Compare(leftTable, rightTable, options));
    }

    public Table GetTable(CompareSide side) => _tables[(int)side];

    public bool HasFile(CompareSide side) => !NoFile.Is(GetTable(side).Path);

    /// <summary>True if another program changed or deleted the file since it was opened.</summary>
    public bool IsChangedOnDisk(CompareSide side) => HasFile(side) && FileStamp.Read(GetTable(side).Path) != GetTable(side).Stamp;

    /// <summary>Compares the same tables in another way. The cursor stays at the same row.</summary>
    public async Task CompareAsync(TableOptions options, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var diff = await Task.Run(() => TableComparer.Compare(Left, Right, options, progress, cancellationToken), cancellationToken);
        string? column = Column < Diff.Columns.Length ? Diff.Columns[Column].Name : null;
        var (side, row) = (Side, Pair < Diff.PairCount ? Diff.GetRow(Side, Pair) : -1);
        if (row < 0 && Pair < Diff.PairCount) (side, row) = (Other(Side), Diff.GetRow(Other(Side), Pair));
        SetDiff(options, diff);
        Column = Math.Max(0, diff.Columns.Select(other => other.Name).ToList().IndexOf(column ?? ""));
        Pair = row < 0 ? 0 : GetPair(side, row);
        Rows = CreateRows();
        RowsChanged?.Invoke(this, EventArgs.Empty);
        Moved?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Hides equal rows, or shows them again. The cursor stays where it is.</summary>
    public void SetShowsOnlyDifferences(bool value)
    {
        if (value == ShowsOnlyDifferences) return;
        ShowsOnlyDifferences = value;
        Rows = CreateRows();
        RowsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The pair that has a row of a table. The row with the names is in no pair, so it counts as the first one.</summary>
    public int GetPair(CompareSide side, int row)
    {
        ref var pairs = ref side == CompareSide.Left ? ref _leftPairs : ref _rightPairs;
        if (pairs is null)
        {
            pairs = new int[GetTable(side).RowCount];
            for (int pair = 0; pair < Diff.PairCount; pair++)
            {
                if (Diff.GetRow(side, pair) is >= 0 and var known) pairs[known] = pair;
            }
        }

        return row < pairs.Length ? pairs[row] : 0;
    }

    /// <summary>Moves the cursor to a cell, or to the nearest one if there is none.</summary>
    public void MoveTo(CompareSide side, int pair, int column)
    {
        Side = side;
        Pair = Math.Clamp(pair, 0, Math.Max(0, Diff.PairCount - 1));
        Column = Math.Clamp(column, 0, Math.Max(0, Diff.Columns.Length - 1));

        // Hidden rows must not hide the cursor.
        if (ShowsOnlyDifferences && Rows.RowCount > 0 && Rows[CurrentRow].Kind == RowKind.Hidden)
        {
            Rows = CreateRows();
            RowsChanged?.Invoke(this, EventArgs.Empty);
        }

        Moved?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The row of <see cref="Rows"/> with the cursor.</summary>
    public long CurrentRow => Rows.RowCount == 0 ? 0 : Rows.GetRow(CompareSide.Left, Pair);

    /// <summary>Moves the cursor up or down. It goes past hidden rows.</summary>
    public void MoveRows(long rows)
    {
        if (Rows.RowCount == 0) return;
        long current = CurrentRow, target = Math.Clamp(current + rows, 0, Rows.RowCount - 1);
        if (Rows[target].Kind == RowKind.Hidden) target += Math.Sign(rows);
        if (target >= 0 && target < Rows.RowCount && target != current) MoveTo(Side, Rows[target].LeftLine, Column);
    }

    /// <summary>Loads a row for drawing.</summary>
    public TableRow GetRow(long index)
    {
        var row = Rows[index];
        if (row.Kind == RowKind.Hidden)
        {
            int first = index == 0 ? 0 : Rows[index - 1].LeftLine + 1;
            return new TableRow(row.Kind, first, row.HiddenLines, -1, -1, [], [], []);
        }

        return GetPair(row.LeftLine);
    }

    public TableRow GetPair(int pair)
    {
        int leftRow = Diff.GetRow(CompareSide.Left, pair), rightRow = Diff.GetRow(CompareSide.Right, pair);
        var columns = Diff.Columns;
        string?[] left = Load(CompareSide.Left, leftRow), right = Load(CompareSide.Right, rightRow);
        var isDifferent = new bool[columns.Length];
        bool isEqual = true;
        if (leftRow >= 0 && rightRow >= 0)
        {
            for (int i = 0; i < columns.Length; i++)
            {
                isDifferent[i] = columns[i].IsCompared && left[i] != right[i] && _normalizers[0].Normalize(left[i]!) != _normalizers[1].Normalize(right[i]!);
                isEqual &= !isDifferent[i];
            }
        }

        var kind = leftRow < 0 ? RowKind.RightOnly : rightRow < 0 ? RowKind.LeftOnly : isEqual ? RowKind.Equal : RowKind.Changed;
        return new TableRow(kind, pair, 0, leftRow, rightRow, left, right, isDifferent);

        string?[] Load(CompareSide side, int row)
        {
            var output = new string?[columns.Length];
            if (row < 0) return output;
            string[] cells;
            try
            {
                cells = GetTable(side).GetCells(row);
            }
            catch (IOException e)
            {
                // Drawing must not fail because a network drive went away.
                cells = [.. Enumerable.Repeat($"[{e.Message}]", columns.Length)];
            }

            for (int i = 0; i < output.Length; i++)
            {
                int index = columns[i].GetIndex(side);
                if (index >= 0) output[i] = index < cells.Length ? cells[index] : "";
            }

            return output;
        }
    }

    /// <summary>The longest text in each column, judged by the first rows. This is for choosing the width of columns.</summary>
    public string[] GetLongestCells(int sampleSize = 200)
    {
        string[] longest = [.. Diff.Columns.Select(_ => "")];
        for (int pair = 0; pair < Math.Min(Diff.PairCount, sampleSize); pair++)
        {
            var row = GetPair(pair);
            for (int i = 0; i < longest.Length; i++)
            {
                if (row.Left[i]?.Length > longest[i].Length) longest[i] = row.Left[i]!;
                if (row.Right[i]?.Length > longest[i].Length) longest[i] = row.Right[i]!;
            }
        }

        return longest;
    }

    /// <summary>Finds all cells with a text, on both sides.</summary>
    /// <exception cref="ArgumentException">The regular expression is not valid.</exception>
    public Task<TableMatches> FindAllAsync(Editing.SearchQuery query, CancellationToken cancellationToken = default)
    {
        var regex = query.CreateRegex();
        var diff = Diff;
        return Task.Run(() => TableMatches.Find(this, diff, regex, query, cancellationToken), cancellationToken);
    }

    public void Dispose()
    {
        foreach (var table in _tables) table.Dispose();
    }

    /// <summary>Closes a table that is still being opened, but not needed any more.</summary>
    private static async Task DisposeAsync(Task<Table> opening)
    {
        try
        {
            (await opening.ConfigureAwait(false)).Dispose();
        }
        catch (Exception)
        {
            // There is nothing to close, and the user already sees another error.
        }
    }

    private static CompareSide Other(CompareSide side) => side == CompareSide.Left ? CompareSide.Right : CompareSide.Left;

    private void SetDiff(TableOptions options, TableDiff diff)
    {
        Options = options;
        Diff = diff;
        _leftPairs = _rightPairs = null;
        _normalizers = [.. _tables.Select(table => new CellNormalizer(options, table.HasDecimalCommas))];
        Rows = CreateRows();
    }

    /// <summary>The same comparison for another thread, which can go on reading rows while this one is used. There is nothing to dispose.</summary>
    /// <param name="showsAll">False to leave out rows that are equal.</param>
    internal TableCompareSession CreateSnapshot(bool showsAll)
    {
        var copy = (TableCompareSession)MemberwiseClone();
        (copy.RowsChanged, copy.Moved) = (null, null);
        copy._normalizers = [.. _tables.Select(table => new CellNormalizer(Options, table.HasDecimalCommas))];
        copy.Rows = showsAll ? new RowMap(Diff.Hunks, Diff.PairCount) : new RowMap(Diff.Hunks, Diff.PairCount, 0);
        return copy;
    }

    private RowMap CreateRows() => ShowsOnlyDifferences ? new RowMap(Diff.Hunks, Diff.PairCount, 0, (CompareSide.Left, Pair)) : new RowMap(Diff.Hunks, Diff.PairCount);
}
