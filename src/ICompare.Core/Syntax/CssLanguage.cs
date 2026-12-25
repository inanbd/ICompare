namespace ICompare.Core.Syntax;

/// <summary>Style sheets.</summary>
/// <param name="hasLineComments">True for SCSS and Less, where "//" starts a comment.</param>
internal sealed class CssLanguage(string name, string[] endings, bool hasLineComments = false) : Language(name, endings)
{
    private const int MaxDepth = 63;

    /// <param name="IsValue">True after the colon of a property, and after "@media".</param>
    private record struct State(bool IsComment, bool IsValue, int Depth)
    {
        public static State From(int value) => new((value & 1) != 0, (value & 2) != 0, value >> 2);

        public readonly int ToNumber() => (IsComment ? 1 : 0) | (IsValue ? 2 : 0) | Depth << 2;
    }

    internal override int Scan(ReadOnlySpan<char> line, int state, TokenList? tokens)
    {
        var current = State.From(state);
        for (int i = 0; i < line.Length;)
        {
            var rest = line[i..];
            if (current.IsComment || rest.StartsWith("/*"))
            {
                int inside = current.IsComment ? 0 : 2, end = rest[inside..].IndexOf("*/");
                current.IsComment = end < 0;
                int stop = end < 0 ? line.Length : i + inside + end + 2;
                tokens?.Add(i, stop, TokenKind.Comment);
                i = stop;
                continue;
            }

            if (hasLineComments && rest.StartsWith("//"))
            {
                tokens?.Add(i, line.Length, TokenKind.Comment);
                break;
            }

            char c = rest[0];
            switch (c)
            {
                case '{':
                    current = current with { IsValue = false, Depth = Math.Min(current.Depth + 1, MaxDepth) };
                    i++;
                    break;
                case '}':
                    current = current with { IsValue = false, Depth = Math.Max(current.Depth - 1, 0) };
                    i++;
                    break;
                case ';':
                    current.IsValue = false;
                    i++;
                    break;
                case '"' or '\'':
                    int quote = 1;
                    while (quote < rest.Length && rest[quote] != c) quote += rest[quote] == '\\' ? 2 : 1;
                    int textEnd = Math.Min(i + quote + 1, line.Length);
                    tokens?.Add(i, textEnd, TokenKind.Text);
                    i = textEnd;
                    break;
                case '@':
                    int word = FindWordEnd(line, i + 1);
                    tokens?.Add(i, word, TokenKind.Keyword);
                    current.IsValue = true;
                    i = Math.Max(word, i + 1);
                    break;
                default:
                    if (char.IsWhiteSpace(c)) i++;
                    else if (current.IsValue) i = ScanValue(line, i, tokens);
                    else i = ScanStart(line, i, ref current, tokens);
                    break;
            }
        }

        return current.ToNumber();
    }

    private static int FindWordEnd(ReadOnlySpan<char> line, int i)
    {
        while (i < line.Length && (IsNamePart(line[i]) || line[i] == '-')) i++;
        return i;
    }

    private static int ScanValue(ReadOnlySpan<char> line, int i, TokenList? tokens)
    {
        var rest = line[i..];
        char c = rest[0];
        bool isNumber = char.IsAsciiDigit(c) || (c is '.' or '+' or '-' && rest.Length > 1 && (char.IsAsciiDigit(rest[1]) || rest is ['-' or '+', '.', >= '0' and <= '9', ..]));
        if (isNumber || (c == '#' && rest.Length > 1 && char.IsAsciiHexDigit(rest[1])))
        {
            int end = i + 1;
            while (end < line.Length && (char.IsAsciiLetterOrDigit(line[end]) || line[end] is '.' or '%')) end++;
            tokens?.Add(i, end, TokenKind.Number);
            return end;
        }

        if (c == '!' || c == '$' || rest.StartsWith("--"))
        {
            int end = FindWordEnd(line, i + 1);
            tokens?.Add(i, end, c == '!' ? TokenKind.Keyword : TokenKind.Attribute);
            return Math.Max(end, i + 1);
        }

        // An address without quotes can have any sign in it.
        if (rest.StartsWith("url(") && rest[4..].TrimStart() is not ['"' or '\'', ..])
        {
            int close = rest.IndexOf(')'), end = close < 0 ? line.Length : i + close;
            tokens?.Add(i + 4, end, TokenKind.Text);
            return end;
        }

        return IsNamePart(c) || c == '-' ? FindWordEnd(line, i + 1) : i + 1;
    }

    /// <summary>Goes through the name of a property up to its colon, or through a selector.</summary>
    private static int ScanStart(ReadOnlySpan<char> line, int i, ref State state, TokenList? tokens)
    {
        if (IsProperty(line[i..], state.Depth > 0, out int length))
        {
            int name = i + length;
            tokens?.Add(i, name, TokenKind.Attribute);
            state.IsValue = true;
            while (line[name] != ':') name++;
            return name + 1;
        }

        int end = i + 1;
        while (end < line.Length && !char.IsWhiteSpace(line[end]) && line[end] is not ('{' or '}' or ';' or ',' or '"' or '\'') && !line[end..].StartsWith("/*")) end++;
        tokens?.Add(i, end, TokenKind.Name);
        return line[end..] is [',', ..] ? end + 1 : end;
    }

    /// <summary>Tells "color: red" from "a:hover {".</summary>
    private static bool IsProperty(ReadOnlySpan<char> text, bool isInBlock, out int length)
    {
        length = text[0] is '$' or '-' || IsNamePart(text[0]) ? FindWordEnd(text, 1) : 0;
        if (length == 0 || text[length..].TrimStart() is not [':', ..]) return false;
        int next = text.IndexOfAny('{', ';', '}');
        if (next >= 0) return text[next] != '{' || (next > 0 && text[next - 1] == '#');
        return (isInBlock || text[0] == '$' || text.StartsWith("--")) && text.TrimEnd() is not [.., ','];
    }
}
