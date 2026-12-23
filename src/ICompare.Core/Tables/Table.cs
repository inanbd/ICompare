using ICompare.Core.Text;

namespace ICompare.Core.Tables;

/// <summary>A CSV file, or a sheet of an Excel file. Not loaded into memory if it is a large CSV file.</summary>
public sealed class Table : IDisposable
{
    /// <summary>How many rows are looked at to find out how many columns there are.</summary>
    internal const int SampleRows = 1000;

    private readonly TextSource _source;
    private readonly RowIndex _rows;

    private Table(string path, FileStamp? stamp, TextSource source, RowIndex rows, char separator, IReadOnlyList<string> sheets, string sheet, string description)
    {
        Path = path;
        Stamp = stamp;
        _source = source;
        _rows = rows;
        Separator = separator;
        Sheets = sheets;
        Sheet = sheet;
        Description = description;
    }

    /// <summary>The full path, or <see cref="NoFile.Path"/>.</summary>
    public string Path { get; }

    /// <summary>The version of the file that was opened.</summary>
    public FileStamp? Stamp { get; }

    /// <summary>All rows, including one with names.</summary>
    public int RowCount => _rows.Count;

    /// <summary>What is between two cells.</summary>
    public char Separator { get; }

    /// <summary>The sheets of an Excel file. Empty for a CSV file.</summary>
    public IReadOnlyList<string> Sheets { get; }

    /// <summary>The sheet that was opened, or "" for a CSV file.</summary>
    public string Sheet { get; }

    /// <summary>What kind of file it is, for people.</summary>
    public string Description { get; }

    /// <summary>True if numbers are written like 1,5. Files with commas in numbers need another separator.</summary>
    internal bool HasDecimalCommas => Separator == ';';

    /// <param name="sheet">Which sheet of an Excel file to open. The first one if there is none with this name.</param>
    /// <exception cref="NotSupportedException">The file is not a table.</exception>
    public static Table Open(string path, string? sheet = null, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        if (NoFile.Is(path)) return Create(NoFile.Path, null, TextSource.FromBytes(default), ',', 0, [], "", "", progress, cancellationToken);
        path = System.IO.Path.GetFullPath(path);
        var stamp = FileStamp.Read(path);
        if (FileKinds.IsWorkbook(path))
        {
            var (sheets, opened, text) = Workbook.Read(path, sheet, progress.Part(0, 0.8), cancellationToken);
            return Create(
                path, stamp, TextSource.FromBytes(text, TextFormat.Utf8), Workbook.Separator, 0, sheets, opened, "Excel", progress.Part(0.8, 1), cancellationToken);
        }

        var source = TextSource.OpenAsync(path, null, progress.Part(0, 0.5), cancellationToken).GetAwaiter().GetResult();
        try
        {
            if (source.LooksBinary) throw new NotSupportedException($"{System.IO.Path.GetFileName(path)} is not a table.");
            var (separator, firstLine) = SeparatorDetector.Detect(source);
            string description = $"CSV  {source.Format.DisplayName}  {SeparatorDetector.GetName(separator)}";
            return Create(path, stamp, source, separator, firstLine, [], "", description, progress.Part(0.5, 1), cancellationToken);
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    /// <summary>For tests.</summary>
    internal static Table FromText(string text)
    {
        var source = TextSource.FromString(text);
        var (separator, firstLine) = SeparatorDetector.Detect(source);
        return Create("", null, source, separator, firstLine, [], "", "", null, default);
    }

    private static Table Create(
        string path, FileStamp? stamp, TextSource source, char separator, int firstLine, IReadOnlyList<string> sheets, string sheet, string description,
        IProgress<double>? progress, CancellationToken cancellationToken) =>
        new(path, stamp, source, RowIndex.Build(source, separator, firstLine, progress, cancellationToken), separator, sheets, sheet, description);

    /// <summary>The cells of a row. Not all rows need to have the same number.</summary>
    public string[] GetCells(int row)
    {
        using var reader = CreateReader();
        var bounds = _rows.GetBounds(row);
        reader.Read(bounds, bounds.End);
        return reader.Cells.ToArray();
    }

    public void Dispose() => _source.Dispose();

    internal RowReader CreateReader() => new(_source, Separator);

    internal (long Start, long End) GetBounds(int row) => _rows.GetBounds(row);

    /// <summary>Calls an action for many rows, on several threads.</summary>
    /// <typeparam name="T">What an action can use without sharing it with other threads.</typeparam>
    internal void ForEachRow<T>(
        int first, int end, Func<T> initialize, Action<int, CellList, T> body, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        const int batch = 16 * 1024;
        int batches = (end - first + batch - 1) / batch, done = 0;
        Parallelism.ForEach(
            Enumerable.Range(0, Math.Max(0, batches)),
            cancellationToken,
            () => (Reader: CreateReader(), Local: initialize()),
            (index, worker) =>
            {
                int row = first + index * batch, last = Math.Min(end, row + batch) - 1;
                long limit = GetBounds(last).End;
                for (; row <= last; row++)
                {
                    worker.Reader.Read(GetBounds(row), limit);
                    body(row, worker.Reader.Cells, worker.Local);
                }

                progress?.Report((double)Interlocked.Increment(ref done) / batches);
            },
            worker => worker.Reader.Dispose());
    }
}
