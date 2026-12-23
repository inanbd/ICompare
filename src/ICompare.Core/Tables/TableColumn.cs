using System.Collections.Immutable;

namespace ICompare.Core.Tables;

/// <summary>A column of the comparison, which can be at different places in both tables.</summary>
/// <param name="Name">Different for each column.</param>
/// <param name="Left">Its place in the left table, or -1 if it does not exist there.</param>
/// <param name="Right">Its place in the right table, or -1.</param>
public sealed record TableColumn(string Name, int Left, int Right, bool IsKey, bool IsIgnored)
{
    /// <summary>True if differences in this column count.</summary>
    public bool IsCompared => Left >= 0 && Right >= 0 && !IsIgnored;

    public int GetIndex(CompareSide side) => side == CompareSide.Left ? Left : Right;
}

/// <summary>Finds out which columns of two tables belong together.</summary>
internal static class TableColumns
{
    /// <summary>True if the first rows of both tables look like names.</summary>
    public static bool HaveNames(Table left, Table right)
    {
        var tables = new[] { left, right }.Where(table => table.RowCount > 0).ToList();
        return tables.Count > 0 && tables.All(table => AreNames(table.GetCells(0)));
    }

    /// <param name="leftCount">The number of columns in the left table.</param>
    public static ImmutableArray<TableColumn> Match(Table left, Table right, int leftCount, int rightCount, bool haveNames, TableOptions options)
    {
        var leftNames = GetNames(left, leftCount, haveNames);
        var rightNames = GetNames(right, rightCount, haveNames);
        var places = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < rightNames.Count; i++) places.Add(rightNames[i], i);

        // The columns that are only on the right come after the one that is before them there.
        var columns = new List<(string Name, int Left, int Right)>();
        var isMatched = new bool[rightNames.Count];
        for (int i = 0; i < leftNames.Count; i++)
        {
            int place = places.GetValueOrDefault(leftNames[i], -1);
            if (place >= 0) isMatched[place] = true;
            columns.Add((leftNames[i], i, place));
        }

        for (int i = 0; i < rightNames.Count; i++)
        {
            if (!isMatched[i]) columns.Insert(columns.FindIndex(column => column.Right == i - 1) + 1, (rightNames[i], -1, i));
        }

        return
        [
            .. columns.Select(column => new TableColumn(
                column.Name, column.Left, column.Right,
                column.Left >= 0 && column.Right >= 0 && options.Keys.Contains(column.Name, StringComparer.OrdinalIgnoreCase),
                options.Ignored.Contains(column.Name, StringComparer.OrdinalIgnoreCase))),
        ];
    }

    private static List<string> GetNames(Table table, int count, bool haveNames)
    {
        var cells = haveNames && table.RowCount > 0 ? table.GetCells(0) : [];
        var names = new List<string>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            string name = i < cells.Length ? string.Join(' ', cells[i].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) : "";
            if (name.Length == 0) name = GetLetters(i);
            string unique = name;
            for (int number = 2; !used.Add(unique); number++) unique = $"{name} ({number})";
            names.Add(unique);
        }

        return names;
    }

    /// <summary>Names a column like Excel does: A, B, …, Z, AA, AB.</summary>
    internal static string GetLetters(int column)
    {
        string letters = "";
        for (column++; column > 0; column = (column - 1) / 26) letters = (char)('A' + (column - 1) % 26) + letters;
        return letters;
    }

    private static bool AreNames(string[] cells) =>
        cells.Any(cell => cell.Length > 0)
        && cells.All(cell => cell.Length <= 100 && !CellNormalizer.IsNumber(cell) && !DateTime.TryParse(cell, System.Globalization.CultureInfo.InvariantCulture, out _))
        && cells.Where(cell => cell.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Count() == cells.Count(cell => cell.Length > 0);
}
