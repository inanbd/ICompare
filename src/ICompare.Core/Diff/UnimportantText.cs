using System.Text.RegularExpressions;

namespace ICompare.Core.Diff;

/// <summary>What the user does not care about. Differences in it are shown, but they do not count.</summary>
public sealed record UnimportantText
{
    /// <summary>Comments, in files whose language is known.</summary>
    public bool Comments { get; init; } = true;

    /// <summary>Lines with nothing in them, or only whitespace.</summary>
    public bool BlankLines { get; init; } = true;

    /// <summary>Regular expressions, one in each line. What they find in a line of text does not matter.</summary>
    public string Patterns { get; init; } = "";

    /// <summary>Explains what is wrong with the patterns, or returns null if they can be used.</summary>
    public string? FindMistake()
    {
        string[] lines = Patterns.ReplaceLineEndings("\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            try
            {
                if (lines[i].Length > 0) _ = CreateRegex(lines[i], false);
            }
            catch (ArgumentException e)
            {
                return $"Line {i + 1}: {e.Message}";
            }
        }

        return null;
    }

    /// <summary>The patterns that can be used.</summary>
    internal IReadOnlyList<Regex> CreatePatterns(bool ignoreCase)
    {
        var patterns = new List<Regex>();
        foreach (string line in Patterns.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                patterns.Add(CreateRegex(line, ignoreCase));
            }
            catch (ArgumentException)
            {
                // Somebody edited the settings by hand. Then more differences count, and that does no harm.
            }
        }

        return patterns;
    }

    private static Regex CreateRegex(string pattern, bool ignoreCase) =>
        new(pattern, RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None), TimeSpan.FromMilliseconds(500));
}
