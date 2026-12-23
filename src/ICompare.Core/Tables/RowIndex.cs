using ICompare.Core.Text;

namespace ICompare.Core.Tables;

/// <summary>
/// Finds the rows of a table in a text file. A row is one line, unless a quoted cell contains line breaks. Only rows
/// with several lines need memory.
/// </summary>
internal sealed class RowIndex
{
    /// <summary>A quote that is not closed after this many lines is a mistake, and must not swallow the rest of the file.</summary>
    private const int MaxLines = 10_000;

    private readonly TextSource _source;
    private readonly int _firstLine;

    // For each row with several lines: its number, and how many lines more than rows there are up to its end.
    private readonly int[] _longRows;
    private readonly int[] _extraLines;

    private RowIndex(TextSource source, int firstLine, int count, int[] longRows, int[] extraLines)
    {
        _source = source;
        _firstLine = firstLine;
        Count = count;
        _longRows = longRows;
        _extraLines = extraLines;
    }

    public int Count { get; }

    /// <param name="firstLine">The line where the table starts.</param>
    public static RowIndex Build(TextSource source, char separator, int firstLine, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var lines = source.Lines;

        // The end of the last row starts an empty line that is not a row.
        int lineCount = lines.LineCount;
        if (lines.GetBounds(lineCount - 1).Length == 0) lineCount--;

        List<int> longRows = [], extraLines = [];
        int extra = 0;
        using var reader = new RowReader(source, separator);
        int next = firstLine;
        foreach (int line in FindOpenLines(source, separator, firstLine, lineCount, progress, cancellationToken))
        {
            // Inside of the row before
            if (line < next) continue;
            cancellationToken.ThrowIfCancellationRequested();
            int end = line + 1, limit = Math.Min(lineCount, line + MaxLines);
            while (end < limit && reader.EndsInQuotes(lines.GetBounds(end), startsInQuotes: true)) end++;
            if (end >= limit) continue;
            next = end + 1;
            longRows.Add(line - firstLine - extra);
            extraLines.Add(extra += end - line);
        }

        return new RowIndex(source, firstLine, Math.Max(0, lineCount - firstLine - extra), [.. longRows], [.. extraLines]);
    }

    /// <summary>Where a row is in the file, from the start of its first line to the end of its last one.</summary>
    public (long Start, long End) GetBounds(int row)
    {
        int index = Array.BinarySearch(_longRows, row);
        bool isLong = index >= 0;
        if (!isLong) index = ~index;
        int before = index == 0 ? 0 : _extraLines[index - 1];
        var first = _source.Lines.GetBounds(_firstLine + row + before);
        return (first.Start, isLong ? _source.Lines.GetBounds(_firstLine + row + _extraLines[index]).End : first.End);
    }

    /// <summary>Finds all lines that end inside of quotes if they are the start of a row, in ascending order.</summary>
    private static List<int> FindOpenLines(
        TextSource source, char separator, int firstLine, int lineCount, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        const int batch = 1024;
        var lines = source.Lines;
        var found = new List<int>[lines.BlockCount];
        int done = 0;
        Parallelism.ForEach(
            Enumerable.Range(0, lines.BlockCount),
            cancellationToken,
            () => (Reader: new RowReader(source, separator), Bounds: new LineBounds[batch]),
            (block, worker) =>
            {
                var (first, end) = lines.GetBlockLines(block);
                (first, end) = (Math.Max(first, firstLine), Math.Min(end, lineCount));
                var open = found[block] = [];
                for (; first < end; first += batch)
                {
                    var bounds = worker.Bounds.AsSpan(0, Math.Min(batch, end - first));
                    lines.GetBounds(first, bounds);

                    // Most files have no quotes at all, so look at many lines at once.
                    if (!worker.Reader.HasQuotes(bounds[0].Start, bounds[^1].End)) continue;
                    for (int i = 0; i < bounds.Length; i++)
                    {
                        if (worker.Reader.EndsInQuotes(bounds[i], startsInQuotes: false)) open.Add(first + i);
                    }
                }

                progress?.Report((double)Interlocked.Increment(ref done) / found.Length);
            },
            worker => worker.Reader.Dispose());
        return [.. found.SelectMany(open => open)];
    }
}
