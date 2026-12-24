using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace ICompare.Core.Documents;

/// <summary>
/// Counts the paragraphs of numbered lists and headings. Word stores only how to count, so "2.1" is nowhere in
/// the file.
/// </summary>
internal sealed class WordNumbers
{
    private const int LevelCount = 9;

    /// <summary>Damaged files can have styles that are based on each other in a circle.</summary>
    private const int MaxStyles = 100;

    /// <param name="Text">What to show, with %1 for the number of the first level and so on.</param>
    /// <param name="RestartAfter">Counting starts again after a paragraph of a level before this one.</param>
    private sealed record Level(int Start, string Format, string Text, int RestartAfter, bool IsLegal, string? Style);

    private sealed class List
    {
        public Level?[] Levels { get; } = new Level?[LevelCount];
        public int?[] Counts { get; } = new int?[LevelCount];
    }

    private sealed record Usage(List List, Dictionary<int, int> Starts, Dictionary<int, Level> Levels);

    private readonly Dictionary<string, Usage> _usages = [];
    private readonly Dictionary<string, (string? List, string? Level, string? Parent)> _styles = [];
    private readonly HashSet<string> _started = [];
    private readonly XNamespace _w;

    /// <param name="numbering">The part that describes the lists, or null if there are none.</param>
    /// <param name="styles">The part with the styles, which can belong to lists.</param>
    public WordNumbers(XNamespace w, XElement? numbering, XElement? styles)
    {
        _w = w;
        foreach (var style in styles?.Elements(w + "style") ?? [])
        {
            var (list, level) = GetReference(style.Element(w + "pPr"));
            if (GetId(style, "styleId") is { } id) _styles[id] = (list, level, GetValue(style, "basedOn"));
        }

        if (numbering is not null) ReadLists(numbering);
    }

    /// <summary>Counts a paragraph. Must be called for every paragraph, in order.</summary>
    /// <param name="properties">The w:pPr element, if there is one.</param>
    /// <returns>The number or bullet in front of it, or an empty string.</returns>
    public string Next(XElement? properties)
    {
        if (_usages.Count == 0) return "";
        string? style = properties is null ? null : GetValue(properties, "pStyle");
        var (list, level) = GetReference(properties);
        string? parent = style;
        for (int i = 0; i < MaxStyles && parent is not null && _styles.TryGetValue(parent, out var other); i++)
        {
            list ??= other.List;
            level ??= other.Level;
            parent = other.Parent;
        }

        if (list is null || !_usages.TryGetValue(list, out var usage)) return "";

        // A list can name the style that belongs to a level.
        int index = int.TryParse(level, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ? Math.Clamp(number, 0, LevelCount - 1) : -1;
        if (index < 0) index = style is null ? 0 : Math.Max(0, Array.FindIndex(usage.List.Levels, other => other?.Style == style));
        return Count(list, usage, index);
    }

    private string Count(string id, Usage usage, int index)
    {
        var counts = usage.List.Counts;
        if (_started.Add(id))
        {
            foreach (var (level, start) in usage.Starts) counts[level] = start - 1;
        }

        if (GetLevel(index) is not { } current) return "";
        for (int i = 0; i < index; i++) counts[i] ??= GetLevel(i)?.Start ?? 1;
        counts[index] = counts[index] + 1 ?? current.Start;
        for (int i = index + 1; i < LevelCount; i++)
        {
            if (index < (GetLevel(i)?.RestartAfter ?? i)) counts[i] = null;
        }

        if (current.Format == "bullet") return current.Text.Length == 0 ? "" : "•";
        if (current.Format == "none") return "";

        var text = new StringBuilder();
        for (int i = 0; i < current.Text.Length; i++)
        {
            char c = current.Text[i];
            if (c != '%' || i + 1 == current.Text.Length || current.Text[i + 1] is < '1' or > '9')
            {
                text.Append(c);
                continue;
            }

            int level = current.Text[++i] - '1';
            text.Append(Format(counts[level] ?? GetLevel(level)?.Start ?? 1, current.IsLegal ? "decimal" : GetLevel(level)?.Format));
        }

        return text.ToString();

        Level? GetLevel(int level) => usage.Levels.GetValueOrDefault(level) ?? usage.List.Levels[level];
    }

    private void ReadLists(XElement numbering)
    {
        var lists = new Dictionary<string, List>();
        var named = new Dictionary<string, List>();
        var links = new List<(string List, string Style)>();
        foreach (var element in numbering.Elements(_w + "abstractNum"))
        {
            if (GetId(element, "abstractNumId") is not { } id) continue;
            var list = lists[id] = new List();
            foreach (var (index, level) in ReadLevels(element)) list.Levels[index] = level;
            if (GetValue(element, "styleLink") is { } name) named[name] = list;
            if (GetValue(element, "numStyleLink") is { } link) links.Add((id, link));
        }

        // Such a list only says where the real one is.
        foreach (var (id, style) in links)
        {
            if (named.TryGetValue(style, out var list)) lists[id] = list;
        }

        foreach (var element in numbering.Elements(_w + "num"))
        {
            if (GetId(element, "numId") is not { } id || GetValue(element, "abstractNumId") is not { } target || !lists.TryGetValue(target, out var list)) continue;
            var starts = new Dictionary<int, int>();
            var levels = new Dictionary<int, Level>();
            foreach (var change in element.Elements(_w + "lvlOverride"))
            {
                if (ParseIndex(GetId(change, "ilvl")) is not { } index) continue;
                if (GetNumber(change, "startOverride") is { } start) starts[index] = start;
                foreach (var (_, level) in ReadLevels(change)) levels[index] = level;
            }

            _usages[id] = new Usage(list, starts, levels);
        }
    }

    private IEnumerable<(int Index, Level Level)> ReadLevels(XElement parent)
    {
        foreach (var element in parent.Elements(_w + "lvl"))
        {
            if (ParseIndex(GetId(element, "ilvl")) is not { } index) continue;
            bool isLegal = element.Element(_w + "isLgl") is { } legal && WordFile.IsOn(legal);
            yield return (index, new Level(
                GetNumber(element, "start") ?? 0, GetValue(element, "numFmt") ?? "decimal", GetValue(element, "lvlText") ?? "",
                Math.Min(GetNumber(element, "lvlRestart") ?? index, index), isLegal, GetValue(element, "pStyle")));
        }
    }

    private (string? List, string? Level) GetReference(XElement? properties) =>
        properties?.Element(_w + "numPr") is { } reference ? (GetValue(reference, "numId"), GetValue(reference, "ilvl")) : default;

    private string? GetValue(XElement parent, string name) => parent.Element(_w + name) is { } element ? GetId(element, "val") : null;

    private string? GetId(XElement element, string name) => element.Attribute(_w + name)?.Value;

    private int? GetNumber(XElement parent, string name) =>
        int.TryParse(GetValue(parent, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) && Math.Abs((long)number) < 1_000_000 ? number : null;

    private static int? ParseIndex(string? text) => text is [>= '0' and < (char)('0' + LevelCount)] ? text[0] - '0' : null;

    internal static string Format(int number, string? format)
    {
        string text = number.ToString(CultureInfo.InvariantCulture);
        return format switch
        {
            "decimalZero" when number is >= 0 and < 10 => $"0{text}",
            "upperRoman" => ToRoman(number),
            "lowerRoman" => ToRoman(number).ToLowerInvariant(),
            "upperLetter" => ToLetters(number),
            "lowerLetter" => ToLetters(number).ToLowerInvariant(),
            "ordinal" => text + ((number % 100) is >= 11 and <= 13 ? "th" : (number % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" }),
            "none" => "",
            _ => text,
        };
    }

    /// <summary>A to Z, and then AA to ZZ with the same letter twice, as Word does it.</summary>
    private static string ToLetters(int number) =>
        number is < 1 or > 26 * 30 ? number.ToString(CultureInfo.InvariantCulture) : new string((char)('A' + (number - 1) % 26), (number - 1) / 26 + 1);

    private static string ToRoman(int number)
    {
        if (number is < 1 or > 3999) return number.ToString(CultureInfo.InvariantCulture);
        ReadOnlySpan<(int Value, string Text)> signs =
        [
            (1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"), (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I"),
        ];
        var text = new StringBuilder();
        foreach (var (value, sign) in signs)
        {
            for (; number >= value; number -= value) text.Append(sign);
        }

        return text.ToString();
    }
}
