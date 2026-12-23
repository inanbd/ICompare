using ICompare.Core.Text;

namespace ICompare.Core.Tables;

/// <summary>Finds out what is between the cells of a CSV file.</summary>
internal static class SeparatorDetector
{
    private const int SampleLines = 100;
    private const int MaxLineBytes = 64 * 1024;

    // Where two fit equally well, the comma is part of the text or of numbers like 1,5.
    private static readonly (char Separator, string Name)[] Candidates = [('\t', "Tab"), (';', "Semicolon"), ('|', "Bar"), (',', "Comma")];

    public static string GetName(char separator) => Candidates.FirstOrDefault(candidate => candidate.Separator == separator).Name ?? $"“{separator}”";

    /// <summary>Returns the separator, and the line where the table starts.</summary>
    public static (char Separator, int FirstLine) Detect(TextSource source)
    {
        // Excel can be told what the separator is.
        string first = source.GetLineText(0, MaxLineBytes);
        if (first.Length == 5 && first.StartsWith("sep=", StringComparison.OrdinalIgnoreCase)) return (first[4], 1);

        var lines = Enumerable.Range(0, Math.Min(SampleLines, source.LineCount))
            .Select(line => source.GetLineText(line, MaxLineBytes)).Where(line => line.Length > 0).ToList();
        var shares = Candidates.Select(candidate => GetShare(lines, candidate.Separator)).ToList();
        double best = shares.Max();
        return (best == 0 ? ',' : Candidates[shares.FindIndex(share => share >= best * 0.9)].Separator, 0);
    }

    /// <summary>The part of the rows that has the most common number of cells, or 0 if that is one.</summary>
    private static double GetShare(List<string> lines, char separator)
    {
        var cells = new CellList();
        var counts = new Dictionary<int, int>();
        bool isInQuotes = false;
        int rows = 0;
        foreach (string line in lines)
        {
            bool isStart = !isInQuotes;
            isInQuotes = CellList.EndsInQuotes(line, separator, '"', isInQuotes);
            if (!isStart || isInQuotes) continue;
            cells.Parse(line, separator);
            counts[cells.Count] = counts.GetValueOrDefault(cells.Count) + 1;
            rows++;
        }

        if (rows == 0) return 0;
        var (count, frequency) = counts.OrderByDescending(entry => entry.Value).ThenByDescending(entry => entry.Key).First();
        return count == 1 ? 0 : (double)frequency / rows;
    }
}
