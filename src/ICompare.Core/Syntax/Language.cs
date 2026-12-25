using ICompare.Core.Text;

namespace ICompare.Core.Syntax;

/// <summary>
/// Knows how the text of a language is built, one line at a time. That is enough for colours and comments, but it
/// does not find mistakes.
/// </summary>
/// <param name="endings">The endings of files in this language, such as ".cs", or whole file names.</param>
public abstract class Language(string name, params string[] endings)
{
    public string Name => name;

    public IReadOnlyList<string> Endings => endings;

    /// <summary>False if no line depends on the ones before.</summary>
    public virtual bool HasState => true;

    /// <summary>Goes through a line.</summary>
    /// <param name="state">What the line before returned. The first line starts with 0.</param>
    /// <param name="tokens">Gets the tokens. Null if only the state is needed, which is much faster.</param>
    /// <returns>What the next line has to know, for example that a comment goes on. Never negative.</returns>
    internal abstract int Scan(ReadOnlySpan<char> line, int state, TokenList? tokens);

    /// <summary>Finds the language of a file.</summary>
    /// <returns>Null for plain text and for languages that are not known.</returns>
    public static Language? Find(string path, TextDocument document) => Languages.Find(path) ?? Languages.FindByStart(document.GetLineText(0, 1000));

    protected static bool IsNamePart(char c) => char.IsAsciiLetterOrDigit(c) || c == '_' || (c >= '\x80' && char.IsLetterOrDigit(c));

    /// <summary>Where a number ends that starts at a position.</summary>
    protected static int FindNumberEnd(ReadOnlySpan<char> line, int start)
    {
        bool isHex = start + 1 < line.Length && line[start] == '0' && line[start + 1] is 'x' or 'X';
        int i = start + 1;
        for (; i < line.Length; i++)
        {
            char c = line[i];
            if (char.IsAsciiLetterOrDigit(c) || c == '_') continue;
            bool isFollowed = i + 1 < line.Length && char.IsAsciiDigit(line[i + 1]);
            if (isFollowed && c == '.' && line[i - 1] != '.') continue;
            if (isFollowed && c is '+' or '-' && !isHex && line[i - 1] is 'e' or 'E') continue;
            break;
        }

        return i;
    }

    /// <summary>A short number for a word that the next lines have to know.</summary>
    protected static int GetHash(ReadOnlySpan<char> word)
    {
        uint hash = 17;
        foreach (char c in word) hash = hash * 31 + c;
        return (int)((hash ^ hash >> 16) & 0xFFFF);
    }
}
