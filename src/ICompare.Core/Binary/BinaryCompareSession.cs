using ICompare.Core.Text;

namespace ICompare.Core.Binary;

/// <summary>Where a search found something.</summary>
/// <param name="HasWrapped">True if the search went past the end of the files and on from the other end.</param>
public readonly record struct ByteMatch(CompareSide Side, long Offset, int Length, bool HasWrapped);

/// <summary>
/// Two open files that are compared byte by byte, with a cursor and the rows to show. Methods must be called from
/// one thread at a time.
/// </summary>
public sealed class BinaryCompareSession : IDisposable
{
    public const int DefaultBytesPerRow = 16;

    /// <summary>More bytes than this are not copied to the clipboard.</summary>
    public const int MaxCopiedBytes = 16 * 1024 * 1024;

    /// <summary>Rows shown around each difference when equal rows are hidden.</summary>
    private const int ContextRows = 2;

    private readonly ByteSource[] _sources;
    private readonly string[] _paths;
    private BytePages[] _pages;

    private BinaryCompareSession(ByteSource left, ByteSource right, ByteDiff diff)
    {
        _sources = [left, right];
        _paths = [GetPath(left), GetPath(right)];
        _pages = [new BytePages(left), new BytePages(right)];
        Layout = new ByteLayout(diff, left.Length, right.Length);
        Rows = CreateRows(DefaultBytesPerRow, false);

        static string GetPath(ByteSource source) => source is FileByteSource file ? file.Path : NoFile.Path;
    }

    /// <summary>Raised when other rows are shown.</summary>
    public event EventHandler? RowsChanged;

    /// <summary>Raised when the cursor or the selection changed.</summary>
    public event EventHandler? Moved;

    public ByteLayout Layout { get; }

    public ByteDiff Diff => Layout.Diff;

    public ByteRows Rows { get; private set; }

    /// <summary>Hides rows without differences.</summary>
    public bool ShowsOnlyDifferences { get; private set; }

    /// <summary>The side with the cursor.</summary>
    public CompareSide Side { get; private set; }

    /// <summary>The cell with the cursor.</summary>
    public long Caret { get; private set; }

    /// <summary>The other end of the selection. The same as the cursor if only one cell is selected.</summary>
    public long Anchor { get; private set; }

    public long SelectionStart => Math.Min(Anchor, Caret);

    /// <summary>The last selected cell.</summary>
    public long SelectionLast => Math.Max(Anchor, Caret);

    public static async Task<BinaryCompareSession> OpenAsync(
        string leftPath, string rightPath, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        ByteSource? left = null, right = null;
        try
        {
            await Task.Run(
                () =>
                {
                    left = Open(leftPath);
                    right = Open(rightPath);
                },
                cancellationToken).ConfigureAwait(false);
            var diff = await ByteComparer.CompareAsync(left!, right!, progress, cancellationToken).ConfigureAwait(false);
            if (!left!.IsIntact || !right!.IsIntact) throw new SourceChangedException("A file was modified while it was being compared. Compare again to see the latest version.");
            return new BinaryCompareSession(left, right, diff);
        }
        catch
        {
            left?.Dispose();
            right?.Dispose();
            throw;
        }

        ByteSource Open(string path) => NoFile.Is(path) ? new MemoryByteSource(default) : new FileByteSource(path, cancellationToken);
    }

    public string GetPath(CompareSide side) => _paths[(int)side];

    public bool HasFile(CompareSide side) => !NoFile.Is(GetPath(side));

    public long GetLength(CompareSide side) => _sources[(int)side].Length;

    /// <summary>The version of the file that was opened. Null if there is no file.</summary>
    public FileStamp? GetStamp(CompareSide side) => (_sources[(int)side] as FileByteSource)?.Stamp;

    /// <summary>True if another program changed or deleted the file since it was opened.</summary>
    public bool IsChangedOnDisk(CompareSide side) => _sources[(int)side] is FileByteSource file && FileStamp.Read(file.Path) != file.Stamp;

    /// <summary>Changes what the rows contain. The cursor stays where it is.</summary>
    public void SetRows(int bytesPerRow, bool showsOnlyDifferences)
    {
        if (bytesPerRow == Rows.BytesPerRow && showsOnlyDifferences == ShowsOnlyDifferences) return;
        ShowsOnlyDifferences = showsOnlyDifferences;
        Rows = CreateRows(bytesPerRow, showsOnlyDifferences);
        RowsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Moves the cursor to a cell, or to the nearest one if there is none.</summary>
    /// <param name="extend">Keeps the other end of the selection where it is.</param>
    public void MoveTo(CompareSide side, long cell, bool extend = false)
    {
        // A selection is always on one side.
        extend &= side == Side;
        Side = side;
        Caret = Math.Clamp(cell, 0, Math.Max(0, Layout.CellCount - 1));
        if (!extend) Anchor = Caret;

        // Hidden rows must not hide the cursor.
        if (ShowsOnlyDifferences && Rows.RowCount > 0 && Rows[Rows.GetRow(Caret)].IsHidden)
        {
            Rows = CreateRows(Rows.BytesPerRow, true);
            RowsChanged?.Invoke(this, EventArgs.Empty);
        }

        Moved?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Moves the cursor up or down. It goes past hidden rows.</summary>
    public void MoveRows(long rows, bool extend = false)
    {
        if (Rows.RowCount == 0) return;
        long current = Rows.GetRow(Caret), target = Math.Clamp(current + rows, 0, Rows.RowCount - 1);
        if (Rows[target].IsHidden) target += Math.Sign(rows);
        if (target < 0 || target >= Rows.RowCount || target == current) return;
        var (cell, count, _) = Rows[target];
        MoveTo(Side, cell + Math.Min(Caret - Rows[current].Cell, count - 1), extend);
    }

    public void Select(CompareSide side, long first, long last)
    {
        MoveTo(side, first);
        MoveTo(side, last, extend: true);
    }

    /// <summary>Loads a row for drawing.</summary>
    public ByteRow GetRow(long row)
    {
        var (cell, count, isHidden) = Rows[row];
        var start = Layout.GetRun(cell);
        if (isHidden) return new ByteRow(cell, count, start.Left, start.Right, [], [], []);

        var left = new short[count];
        var right = new short[count];
        var isDifference = new bool[count];
        for (int i = 0; i < count;)
        {
            var run = Layout.GetRun(cell + i);
            int length = (int)Math.Min(run.Length, count - i);
            Read(CompareSide.Left, run.HasLeft, run.Left, left.AsSpan(i, length));
            Read(CompareSide.Right, run.HasRight, run.Right, right.AsSpan(i, length));
            i += length;
        }

        for (int i = 0; i < count; i++) isDifference[i] = Layout.GetHunk(cell + i) >= 0;
        return new ByteRow(cell, 0, start.Left, start.Right, left, right, isDifference);

        void Read(CompareSide side, bool hasBytes, long offset, Span<short> target)
        {
            if (hasBytes) _pages[(int)side].Read(offset, target);
            else target.Fill(ByteRow.NoByte);
        }
    }

    /// <summary>The selected bytes, or null if there are too many of them.</summary>
    public byte[]? GetSelectedBytes()
    {
        long start = Layout.GetOffset(Side, SelectionStart).Offset, end = Layout.GetOffset(Side, SelectionLast + 1).Offset;
        if (end - start > MaxCopiedBytes) return null;
        var bytes = new byte[end - start];
        _sources[(int)Side].Read(start, bytes);
        return bytes;
    }

    /// <summary>Reads some bytes at the cursor, or fewer at the end of the file. Returns none if the cursor is on a gap.</summary>
    public byte[] GetBytesAtCaret(int count)
    {
        var (offset, hasByte) = Layout.GetOffset(Side, Caret);
        if (!hasByte) return [];
        var values = new short[Math.Min(count, GetLength(Side) - offset)];
        _pages[(int)Side].Read(offset, values);
        return values.Contains(ByteRow.Unreadable) ? [] : Array.ConvertAll(values, value => (byte)value);
    }

    /// <summary>
    /// Finds the match after or before the start of the selection, on any side. Matches count from top to bottom, and
    /// in the same cell the left one comes first.
    /// </summary>
    public Task<ByteMatch?> FindAsync(
        BytePattern pattern, bool backwards, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var (side, cell) = (Side, SelectionStart);
        return Task.Run(() => Find(pattern, side, cell, backwards, progress, cancellationToken), cancellationToken);
    }

    private ByteMatch? Find(
        BytePattern pattern, CompareSide side, long cell, bool backwards, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        long total = Math.Max(1, GetLength(CompareSide.Left) + GetLength(CompareSide.Right)), done = 0;
        Action<long>? read = progress is null ? null : count => progress.Report(Math.Min(1, (double)(done += count) / total));

        // Where to start going forward, or where to end when coming from the top.
        long left = Layout.GetOffset(CompareSide.Left, !backwards || side == CompareSide.Right ? cell + 1 : cell).Offset;
        long right = Layout.GetOffset(CompareSide.Right, !backwards && side == CompareSide.Right ? cell + 1 : cell).Offset;
        return backwards
            ? FindBefore(left, right, 0, 0, false) ?? FindBefore(GetLength(CompareSide.Left), GetLength(CompareSide.Right), left, right, true)
            : FindAfter(left, right, GetLength(CompareSide.Left), GetLength(CompareSide.Right), false) ?? FindAfter(0, 0, left, right, true);

        ByteMatch? FindAfter(long leftStart, long rightStart, long leftEnd, long rightEnd, bool hasWrapped)
        {
            var inLeft = pattern.FindFirst(_sources[0], leftStart, leftEnd, read, cancellationToken);

            // Only a match further up on the right side is better.
            if (inLeft is { } known) rightEnd = Math.Min(rightEnd, Layout.GetOffset(CompareSide.Right, Layout.GetCell(CompareSide.Left, known.Offset)).Offset);
            if (pattern.FindFirst(_sources[1], rightStart, rightEnd, read, cancellationToken) is { } inRight)
            {
                return new ByteMatch(CompareSide.Right, inRight.Offset, inRight.Length, hasWrapped);
            }

            return inLeft is { } match ? new ByteMatch(CompareSide.Left, match.Offset, match.Length, hasWrapped) : null;
        }

        ByteMatch? FindBefore(long leftEnd, long rightEnd, long leftStart, long rightStart, bool hasWrapped)
        {
            var inRight = pattern.FindLast(_sources[1], rightStart, rightEnd, read, cancellationToken);
            if (inRight is { } known) leftStart = Math.Max(leftStart, Layout.GetOffset(CompareSide.Left, Layout.GetCell(CompareSide.Right, known.Offset) + 1).Offset);
            if (pattern.FindLast(_sources[0], leftStart, leftEnd, read, cancellationToken) is { } inLeft)
            {
                return new ByteMatch(CompareSide.Left, inLeft.Offset, inLeft.Length, hasWrapped);
            }

            return inRight is { } match ? new ByteMatch(CompareSide.Right, match.Offset, match.Length, hasWrapped) : null;
        }
    }

    public void Dispose()
    {
        foreach (var source in _sources) source.Dispose();
    }

    /// <summary>The same comparison for another thread, which can go on reading rows while this one is used. There is nothing to dispose.</summary>
    /// <param name="showsAll">False to leave out what is equal, except for a few rows around each difference.</param>
    internal BinaryCompareSession CreateSnapshot(bool showsAll)
    {
        var copy = (BinaryCompareSession)MemberwiseClone();
        (copy.RowsChanged, copy.Moved) = (null, null);
        copy._pages = [.. _sources.Select(source => new BytePages(source))];
        copy.Rows = showsAll ? new ByteRows(Layout, DefaultBytesPerRow) : new ByteRows(Layout, DefaultBytesPerRow, ContextRows);
        return copy;
    }

    private ByteRows CreateRows(int bytesPerRow, bool showsOnlyDifferences) =>
        showsOnlyDifferences ? new ByteRows(Layout, bytesPerRow, ContextRows, Caret) : new ByteRows(Layout, bytesPerRow);
}
