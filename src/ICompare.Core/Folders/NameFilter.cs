using System.IO.Enumeration;

namespace ICompare.Core.Folders;

/// <summary>
/// Chooses files and folders by name. "*.cs;*.xaml" takes only these files, and "-bin;-*.tmp" leaves out files
/// and folders with these names.
/// </summary>
public sealed class NameFilter
{
    private readonly List<string> _included = [];
    private readonly List<(string Pattern, bool FoldersOnly)> _excluded = [];

    public NameFilter(string text)
    {
        foreach (string part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string pattern = part.TrimStart('-').Trim();
            string name = pattern.TrimEnd('\\', '/');
            if (name.Length == 0) continue;

            // "*.*" traditionally means every file, also those without an extension.
            if (part[0] == '-') _excluded.Add((name, name.Length < pattern.Length));
            else _included.Add(name == "*.*" ? "*" : name);
        }
    }

    /// <summary>True if only some file names are wanted. Folders without any such file are then of no interest.</summary>
    public bool HasIncludes => _included.Count > 0;

    public bool Matches(ReadOnlySpan<char> name, bool isFolder)
    {
        foreach (var (pattern, foldersOnly) in _excluded)
        {
            if ((isFolder || !foldersOnly) && FileSystemName.MatchesSimpleExpression(pattern, name)) return false;
        }

        if (isFolder || _included.Count == 0) return true;
        foreach (string pattern in _included)
        {
            if (FileSystemName.MatchesSimpleExpression(pattern, name)) return true;
        }

        return false;
    }
}
