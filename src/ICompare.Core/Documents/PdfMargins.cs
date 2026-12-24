using System.Globalization;
using System.Text.RegularExpressions;

namespace ICompare.Core.Documents;

/// <summary>
/// Finds headers and footers: lines that are at the same place on several pages, with the same text except for
/// page numbers. They would tear paragraphs apart that go on after a page, at another place in every version.
/// </summary>
internal static partial class PdfMargins
{
    /// <summary>How many lines a header can have.</summary>
    private const int MaxLines = 12;

    /// <summary>How much of the height of a page it can take.</summary>
    private const double MaxPart = 0.3;

    /// <summary>Headers can be different on left and right pages, and pages with pictures can have none.</summary>
    private const int MaxPageDistance = 3;

    /// <returns>For each page, the lines that belong to a header or footer, and their text without page numbers.</returns>
    public static Dictionary<PdfLine, string>[] Find(IReadOnlyList<PdfPage> pages)
    {
        var result = pages.Select(_ => new Dictionary<PdfLine, string>(ReferenceEqualityComparer.Instance)).ToArray();
        foreach (int side in (ReadOnlySpan<int>)[1, -1])
        {
            // Lines from the edge of the page inwards.
            var edges = pages.Select(page => page.Lines.Where(line => line.Direction == page.Direction).OrderByDescending(line => side * line.Baseline).Take(MaxLines).ToList()).ToArray();
            for (int page = 0; page < pages.Count; page++)
            {
                for (int i = 0; i < edges[page].Count; i++)
                {
                    var line = edges[page][i];
                    if (FindText(edges, page, line, side) is not { } text) break;
                    result[page][line] = text;
                }
            }
        }

        return result;

        string? FindText(List<PdfLine>[] edges, int page, PdfLine line, int side)
        {
            double position = GetPosition(page, line, side);
            if (position > MaxPart * pages[page].Height) return null;
            for (int other = Math.Max(0, page - MaxPageDistance); other <= Math.Min(pages.Count - 1, page + MaxPageDistance); other++)
            {
                if (other == page) continue;
                foreach (var candidate in edges[other])
                {
                    if (Math.Abs(GetPosition(other, candidate, side) - position) > 2 || Math.Abs(candidate.Size - line.Size) > 0.5) continue;
                    if (Mask(line.Text, candidate.Text, other - page, pages.Count) is { } text) return text;
                }
            }

            // A file with one page has nothing to compare with, but "Page 1" at the very edge is clear enough.
            bool isOutside = position < 0.1 * pages[page].Height;
            return isOutside && PageNumber().Match(line.Text) is { Success: true } match && match.Groups[1].Value == (page + 1).ToString(CultureInfo.InvariantCulture)
                ? Mask(line.Text, line.Text, 0, pages.Count, match.Groups[1].Index)
                : null;
        }

        // Pages can have different sizes.
        double GetPosition(int page, PdfLine line, int side) => side > 0 ? pages[page].Height - line.Baseline : line.Baseline;
    }

    [GeneratedRegex(@"^\W*(?:p|pg|page|seite|página|pagina|sida|side|strona)?\W*(\d{1,4})\W*(?:(?:of|/|von|de|di|av|af|z)\W*\d{1,4})?\W*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PageNumber();

    [GeneratedRegex(@"\d+|\b[ivxlc]+\b", RegexOptions.CultureInvariant)]
    private static partial Regex Number();

    /// <summary>
    /// Replaces page numbers with a sign if two lines are the same apart from them. Other numbers must be equal,
    /// because rows of a table can be at the edge of a page too.
    /// </summary>
    /// <param name="distance">How many pages the other line is after this one.</param>
    /// <param name="known">Where a page number is, if there is only one line to look at.</param>
    internal static string? Mask(string text, string other, int distance, int pageCount, int known = -1)
    {
        var numbers = Number().Matches(text);
        var others = Number().Matches(other);
        if (numbers.Count != others.Count) return null;

        var output = new System.Text.StringBuilder();
        int position = 0, otherPosition = 0;
        bool follows = false;
        for (int i = 0; i < numbers.Count; i++)
        {
            var (number, second) = (numbers[i], others[i]);
            if (text[position..number.Index] != other[otherPosition..second.Index]) return null;
            output.Append(text, position, number.Index - position);
            (position, otherPosition) = (number.Index + number.Length, second.Index + second.Length);

            // After "Page 3 of", the number of pages is no part of the text either.
            bool isCount = follows && number.Value == pageCount.ToString(CultureInfo.InvariantCulture);
            if (number.Value == second.Value && number.Index != known)
            {
                output.Append(isCount ? "#" : number.Value);
                continue;
            }

            if (Parse(second.Value) - Parse(number.Value) != distance) return null;
            output.Append('#');
            follows = true;
        }

        if (text[position..] != other[otherPosition..]) return null;
        return output.Append(text, position, text.Length - position).ToString();
    }

    private static int? Parse(string text)
    {
        if (char.IsAsciiDigit(text[0])) return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ? number : null;
        int value = 0;
        for (int i = 0; i < text.Length; i++)
        {
            int digit = GetValue(text[i]);
            value += i + 1 < text.Length && GetValue(text[i + 1]) > digit ? -digit : digit;
        }

        return value;

        static int GetValue(char c) => c switch { 'i' => 1, 'v' => 5, 'x' => 10, 'l' => 50, _ => 100 };
    }
}
