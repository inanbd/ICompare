using System.IO.Enumeration;

namespace ICompare.Core.Folders;

/// <summary>
/// Chooses files and folders by name. "*.cs;*.xaml" takes only these files, and "-bin;-*.tmp" leaves out files
/// and folders with these names.
/// </summary>
public sealed class NameFilter
{
    // Each filter with names of its own wants to be satisfied.
    private readonly List<List<string>> _included = [];
    private readonly List<(string Pattern, bool FoldersOnly)> _excluded = [];

    /// <param name="texts">One or more filters. Only what fits all of them is taken.</param>
    public NameFilter(params IEnumerable<string> texts)
    {
        foreach (string text in texts) Add(text);
    }

    private void Add(string text)
    {
        var included = new List<string>();
        foreach (string part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string pattern = part.TrimStart('-').Trim();
            string name = pattern.TrimEnd('\\', '/');
            if (name.Length == 0) continue;

            // "*.*" traditionally means every file, also those without an extension.
            if (part[0] == '-') _excluded.Add((name, name.Length < pattern.Length));
            else included.Add(name == "*.*" ? "*" : name);
        }

        if (included.Count > 0) _included.Add(included);
    }

    /// <summary>True if only some file names are wanted. Folders without any such file are then of no interest.</summary>
    public bool HasIncludes => _included.Count > 0;

    public bool Matches(ReadOnlySpan<char> name, bool isFolder)
    {
        foreach (var (pattern, foldersOnly) in _excluded)
        {
            if ((isFolder || !foldersOnly) && FileSystemName.MatchesSimpleExpression(pattern, name)) return false;
        }

        if (isFolder) return true;
        foreach (var included in _included)
        {
            if (!MatchesAny(included, name)) return false;
        }

        return true;

        static bool MatchesAny(List<string> patterns, ReadOnlySpan<char> name)
        {
            foreach (string pattern in patterns)
            {
                if (FileSystemName.MatchesSimpleExpression(pattern, name)) return true;
            }

            return false;
        }
    }
}
