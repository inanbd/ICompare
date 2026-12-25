using System.Globalization;
using System.Text;

namespace ICompare.Core.Tidying;

/// <summary>
/// Writes every selector and every property of a style sheet in a line of its own. What only programs that make files
/// smaller leave out is written again, such as the zero in ".5".
/// </summary>
internal sealed class CssTidier
{
    private readonly string _text;
    private readonly int _end;
    private readonly TidyWriter _writer;
    private readonly bool _sortsNames;
    private readonly CancellationToken _cancellationToken;
    private int _position;

    private CssTidier(string text, int start, int end, TidyWriter writer, bool sortsNames, CancellationToken cancellationToken) =>
        (_text, _position, _end, _writer, _sortsNames, _cancellationToken) = (text, start, end, writer, sortsNames, cancellationToken);

    /// <param name="start">Where the styles begin. In a web page, there is something before.</param>
    /// <param name="sortsNames">Puts selectors that share a block in alphabetical order. The order of properties does matter.</param>
    public static void Run(string text, int start, int end, TidyWriter writer, bool sortsNames, CancellationToken cancellationToken) =>
        new CssTidier(text, start, end, writer, sortsNames, cancellationToken).Write();

    /// <summary>Writes the properties of a single element in one line.</summary>
    public static string TidyProperties(string text)
    {
        var tidier = new CssTidier(text, 0, text.Length, new TidyWriter(), sortsNames: false, default);
        var parts = new List<string>();
        while (tidier._position < text.Length)
        {
            int start = tidier._position, end = tidier.FindItemEnd(out int colon, isProperty: true);
            tidier._position = Math.Min(end + 1, text.Length);
            if (tidier.FormatProperty(start, end, colon) is { Length: > 0 } property) parts.Add(property);
        }

        return string.Join("; ", parts);
    }

    /// <summary>Writes something like "(min-width: 600px)".</summary>
    public static string TidyCondition(string text) => FormatValue(text, ValueKind.Condition);

    private void Write()
    {
        int depth = 0;
        bool isAfterRule = false, isAfterComment = false;
        while (_position < _end)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            int start = _position;
            char c = _text[start];
            if (Characters.IsSpace(c) || c == ';')
            {
                _position++;
            }
            else if (IsAt("/*"))
            {
                // Always in a line of its own, so that the line before it is the same without the comment.
                StartItem(isComment: true);
                _position = FindCommentEnd(start);
                _writer.WriteBlock(_text.AsSpan(start, _position - start), start);
            }
            else if (IsAt("<!--") || IsAt("-->"))
            {
                // Allowed for historical reasons, and without a meaning.
                _position += c == '<' ? 4 : 3;
            }
            else if (c == '}')
            {
                _position++;
                if (depth > 0)
                {
                    depth--;
                    _writer.Indent--;
                }

                _writer.Break();
                _writer.Write("}", start);
                (isAfterRule, isAfterComment) = (true, false);
            }
            else
            {
                int end = FindItemEnd(out int colon, isProperty: false);
                StartItem(isComment: false);
                if (end < _end && _text[end] == '{')
                {
                    WriteRule(start, end);
                    depth++;
                    _writer.Indent++;
                    isAfterRule = false;
                }
                else
                {
                    string item = c == '@' ? FormatRule(start, end) : FormatProperty(start, end, colon);
                    _writer.Write(item, start);
                    _writer.Write(";", end);
                }

                _position = end < _end && _text[end] is '{' or ';' ? end + 1 : end;
            }
        }

        while (depth-- > 0) _writer.Indent--;

        void StartItem(bool isComment)
        {
            // Every rule stands apart, with the comments before it.
            if (depth == 0 && isAfterRule && !isAfterComment) _writer.Separate(_position);
            else _writer.Break();
            isAfterComment = isComment;
        }
    }

    private bool IsAt(string text) => _position + text.Length <= _end && string.CompareOrdinal(_text, _position, text, 0, text.Length) == 0;

    private int FindCommentEnd(int start)
    {
        int end = _text.IndexOf("*/", start + 2, _end - start - 2, StringComparison.Ordinal);
        return end < 0 ? _end : end + 2;
    }

    /// <summary>The end of a text in quotes. One that is not closed ends with its line.</summary>
    private static int FindTextEnd(string text, int start, int end)
    {
        for (int i = start + 1; i < end; i++)
        {
            if (text[i] == '\\') i++;
            else if (text[i] == text[start]) return i + 1;
            else if (text[i] == '\n') return i;
        }

        return end;
    }

    /// <summary>Finds the end of a property, or of the part of a rule before its block.</summary>
    /// <param name="colon">The first colon outside of brackets, or -1.</param>
    /// <param name="isProperty">True if there can be no rule.</param>
    private int FindItemEnd(out int colon, bool isProperty)
    {
        int start = _position, brackets = 0, braces = 0;
        bool isCustom = IsAt("--");
        colon = -1;
        for (int i = start; i < _end; i++)
        {
            switch (_text[i])
            {
                case '"' or '\'':
                    i = FindTextEnd(_text, i, _end) - 1;
                    break;
                case '\\':
                    i++;
                    break;
                case '/' when i + 1 < _end && _text[i + 1] == '*':
                    i = FindCommentEnd(i) - 1;
                    break;
                case '(' when FindUrlEnd(_text, i, _end) is > 0 and var urlEnd:
                    i = urlEnd - 1;
                    break;
                case '(' or '[':
                    brackets++;
                    break;
                case ')' or ']':
                    brackets = Math.Max(0, brackets - 1);
                    break;
                case '{' when isProperty || (isCustom && colon >= 0):
                    braces++;
                    break;
                case '}' when braces > 0:
                    braces--;
                    break;
                case '{' or '}':
                    // A bracket that is not closed before is a mistake, and must not take everything with it.
                    return i;
                case ';' when brackets == 0 && braces == 0:
                    return i;
                case ':' when brackets == 0 && colon < 0:
                    colon = i;
                    break;
            }
        }

        return _end;
    }

    /// <summary>The end of an address without quotes, or -1 if there is something else in the brackets.</summary>
    private static int FindUrlEnd(string text, int bracket, int end)
    {
        if (bracket < 3 || !text.AsSpan(bracket - 3, 3).Equals("url", StringComparison.OrdinalIgnoreCase)) return -1;
        int i = bracket + 1;
        while (i < end && char.IsWhiteSpace(text[i])) i++;
        if (i < end && text[i] is '"' or '\'') return -1;
        for (; i < end; i++)
        {
            if (text[i] == '\\') i++;
            else if (text[i] == ')') return i + 1;
            else if (text[i] is '\n' or '(') return -1;
        }

        return -1;
    }

    /// <summary>Writes the part of a rule before its block.</summary>
    private void WriteRule(int start, int end)
    {
        if (_text[start] == '@')
        {
            _writer.Write(FormatRule(start, end), start);
        }
        else
        {
            var selectors = new List<(string Text, int Start)>();
            int first = start, brackets = 0;
            for (int i = start; i <= end; i++)
            {
                char c = i == end ? ',' : _text[i];
                if (c == '\\') i++;
                else if (c is '"' or '\'') i = FindTextEnd(_text, i, end) - 1;
                else if (c == '/' && i + 1 < end && _text[i + 1] == '*') i = Math.Min(FindCommentEnd(i), end) - 1;
                else if (c is '(' or '[') brackets++;
                else if (c is ')' or ']') brackets--;
                else if (c == ',' && (brackets <= 0 || i == end))
                {
                    while (first < i && Characters.IsSpace(_text[first])) first++;
                    selectors.Add((FormatSelector(_text[first..i]), first));
                    first = i + 1;
                }
            }

            if (_sortsNames) selectors = [.. selectors.OrderBy(selector => selector.Text, StringComparer.Ordinal)];
            for (int i = 0; i < selectors.Count; i++)
            {
                _writer.Write(selectors[i].Text, selectors[i].Start);
                if (i == selectors.Count - 1) break;
                _writer.Write(",", selectors[i].Start);
                _writer.Break();
            }
        }

        _writer.Write(_writer.IsInLine ? " {" : "{", end);
    }

    private string FormatProperty(int start, int end, int colon)
    {
        if (colon < 0 || colon >= end) return FormatValue(_text[start..end], ValueKind.Other);
        string name = _text[start..colon].Trim();
        bool isCustom = name.StartsWith("--", StringComparison.Ordinal);
        string value = FormatValue(_text[(colon + 1)..end], ValueKind.Property);
        return value.Length == 0 ? $"{(isCustom ? name : name.ToLowerInvariant())}:" : $"{(isCustom ? name : name.ToLowerInvariant())}: {value}";
    }

    /// <summary>Writes something like "@media (min-width: 600px)".</summary>
    private string FormatRule(int start, int end)
    {
        int nameEnd = start + 1;
        while (nameEnd < end && (char.IsAsciiLetterOrDigit(_text[nameEnd]) || _text[nameEnd] == '-')) nameEnd++;
        string name = _text[start..nameEnd].ToLowerInvariant(), rest = _text[nameEnd..end];
        rest = name is "@scope" or "@nest" ? FormatSelector(rest) : FormatValue(rest, name is "@media" or "@supports" or "@container" or "@import" ? ValueKind.Condition : ValueKind.Other);
        return rest.Length == 0 ? name : $"{name} {rest}";
    }

    private enum ValueKind
    {
        Property,

        /// <summary>What must be true for a rule, with names and values in brackets.</summary>
        Condition,
        Other,
    }

    private static string FormatValue(string text, ValueKind kind)
    {
        var result = new StringBuilder(text.Length + 8);
        int brackets = 0;
        bool hasSpace = false;
        for (int i = 0; i < text.Length;)
        {
            char c = text[i];
            if (Characters.IsSpace(c))
            {
                hasSpace = true;
                i++;
                continue;
            }

            char last = result.Length == 0 ? '\0' : result[^1];

            // After a bracket or a text, the space can be left out.
            bool needsSpace = (hasSpace && last is not ('\0' or ' ' or '(' or '[' or '/')) || (last is ')' or '"' or '\'' && (IsNamePart(c) || c is '"' or '\'' or '#' or '.' or '('));
            hasSpace = false;
            switch (c)
            {
                case '"' or '\'':
                    if (needsSpace) result.Append(' ');
                    int textEnd = FindTextEnd(text, i, text.Length);
                    result.Append(FormatText(text[i..textEnd]));
                    i = textEnd;
                    continue;
                case '/' when i + 1 < text.Length && text[i + 1] == '*':
                    int commentEnd = text.IndexOf("*/", i + 2, StringComparison.Ordinal) is >= 0 and var found ? found + 2 : text.Length;
                    if (last is not ('\0' or ' ')) result.Append(' ');
                    result.AppendJoin(' ', text[i..commentEnd].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Append(' ');
                    i = commentEnd;
                    continue;
                case '(':
                    if (needsSpace) result.Append(' ');
                    int urlEnd = needsSpace ? -1 : FindUrlEnd(text, i, text.Length);
                    if (urlEnd > 0)
                    {
                        string address = text[(i + 1)..(urlEnd - 1)].Trim();
                        result.Append('(').Append(address.AsSpan().IndexOfAny('"', '\\') < 0 && address.Length > 0 ? $"\"{address}\"" : address).Append(')');
                        i = urlEnd;
                        continue;
                    }

                    brackets++;
                    break;
                case ')':
                    brackets--;
                    TrimSpace(result);
                    break;
                case ']':
                    TrimSpace(result);
                    break;
                case ',':
                    TrimSpace(result);
                    result.Append(", ");
                    i++;
                    continue;
                case '/':
                    TrimSpace(result);
                    break;
                case '*' when brackets > 0:
                    TrimSpace(result);
                    result.Append(" * ");
                    i++;
                    continue;
                case ':' when kind == ValueKind.Condition && brackets > 0 && last != ' ' && last != '(':
                    result.Append(": ");
                    i++;
                    continue;
                case '<' or '>' or '=' when kind == ValueKind.Condition && brackets > 0:
                    TrimSpace(result);
                    if (result.Length > 0 && result[^1] is '<' or '>') result.Append("= ");
                    else result.Append(' ').Append(c).Append(i + 1 < text.Length && text[i + 1] == '=' ? "" : " ");
                    i++;
                    continue;
                case '!':
                    TrimSpace(result);
                    result.Append(" !");
                    i++;
                    while (i < text.Length && Characters.IsSpace(text[i])) i++;
                    int wordEnd = i;
                    while (wordEnd < text.Length && char.IsAsciiLetter(text[wordEnd])) wordEnd++;
                    result.Append(text[i..wordEnd].ToLowerInvariant());
                    i = wordEnd;
                    continue;
                case '\\' when i + 1 < text.Length:
                    if (needsSpace) result.Append(' ');
                    result.Append(text, i, 2);
                    i += 2;
                    continue;
                case '#' when kind == ValueKind.Property:
                    if (needsSpace) result.Append(' ');
                    int colorEnd = i + 1;
                    while (colorEnd < text.Length && IsNamePart(text[colorEnd])) colorEnd++;
                    result.Append(FormatColor(text.AsSpan(i, colorEnd - i)));
                    i = colorEnd;
                    continue;
                default:
                    if (needsSpace) result.Append(' ');
                    if (IsNamePart(c) || c == '.')
                    {
                        int end = i;
                        while (end < text.Length && (IsNamePart(text[end]) || text[end] == '.')) end++;
                        result.Append(FormatWord(text.AsSpan(i, end - i)));
                        i = end;
                        continue;
                    }

                    break;
            }

            result.Append(c);
            i++;
        }

        TrimSpace(result);
        return result.ToString();
    }

    private static void TrimSpace(StringBuilder text)
    {
        while (text.Length > 0 && text[^1] == ' ') text.Length--;
    }

    private static bool IsNamePart(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' || c >= '\x80';

    /// <summary>Uses double quotes, and the characters themselves instead of their numbers.</summary>
    private static string FormatText(string quoted)
    {
        if (quoted.Length < 2 || quoted[^1] != quoted[0]) return quoted;
        var text = quoted.AsSpan(1, quoted.Length - 2);
        if (quoted[0] == '"' && !text.Contains('\\') && Ascii.IsValid(text)) return quoted;
        var result = new StringBuilder(quoted.Length).Append('"');
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c != '\\' || i + 1 == text.Length)
            {
                Append(c, text[(i + 1)..]);
                continue;
            }

            int end = i + 1;
            while (end < text.Length && end <= i + 6 && char.IsAsciiHexDigit(text[end])) end++;
            if (end == i + 1)
            {
                // Quotes do not need a sign before them if they are not the ones around the text.
                if (text[end] is '\'' or '"') Append(text[end], default);
                else result.Append(c).Append(text[end]);
                i = end;
                continue;
            }

            int code = int.Parse(text[(i + 1)..end], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);

            // One space after a number belongs to it.
            if (end < text.Length && Characters.IsSpace(text[end])) end++;
            if (Rune.TryCreate(code, out var rune)) 
            {
                foreach (char part in rune.ToString()) Append(part, text[end..]);
            }
            else
            {
                result.Append(text[i..end]);
            }

            i = end - 1;
        }

        return result.Append('"').ToString();

        void Append(char c, ReadOnlySpan<char> next)
        {
            if (c is '"' or '\\') result.Append('\\').Append(c);
            else if (Characters.IsInvisible(c) || char.GetUnicodeCategory(c) == UnicodeCategory.PrivateUse)
            {
                // The icons in some fonts have no other name than their number.
                result.Append('\\').Append(((int)c).ToString("x", CultureInfo.InvariantCulture));
                if (!next.IsEmpty && (char.IsAsciiHexDigit(next[0]) || Characters.IsSpace(next[0]))) result.Append(' ');
            }
            else result.Append(c);
        }
    }

    /// <summary>"#FFFFFF" is the same as "#fff".</summary>
    private static string FormatColor(ReadOnlySpan<char> color)
    {
        var digits = color[1..];
        if (digits.Length is not (3 or 4 or 6 or 8)) return color.ToString();
        foreach (char c in digits)
        {
            if (!char.IsAsciiHexDigit(c)) return color.ToString();
        }

        string lower = color.ToString().ToLowerInvariant();
        if (digits.Length < 6) return lower;
        for (int i = 1; i < lower.Length; i += 2)
        {
            if (lower[i] != lower[i + 1]) return lower;
        }

        return string.Concat(lower.Where((_, i) => i == 0 || i % 2 == 1));
    }

    /// <summary>".50em" is the same as "0.5em".</summary>
    private static string FormatWord(ReadOnlySpan<char> word)
    {
        int point = word.IndexOf('.');
        if (point < 0) return word.ToString();
        int start = word[0] == '-' ? 1 : 0;
        if (word[start..point].ContainsAnyExceptInRange('0', '9')) return word.ToString();
        int end = point + 1;
        while (end < word.Length && char.IsAsciiDigit(word[end])) end++;
        if (end == point + 1 || word[end..].Contains('.')) return word.ToString();
        var fraction = word[(point + 1)..end].TrimEnd('0');
        return $"{word[..start]}{(point == start ? "0" : word[start..point])}{(fraction.IsEmpty ? "" : ".")}{fraction}{word[end..]}";
    }

    private static string FormatSelector(string text)
    {
        var result = new StringBuilder(text.Length + 8);

        // What the open brackets are for. In the ones of ":nth-child(2n + 1)", there is a formula.
        var open = new Stack<char>();
        bool hasSpace = false;
        for (int i = 0; i < text.Length;)
        {
            char c = text[i];
            if (Characters.IsSpace(c))
            {
                hasSpace = true;
                i++;
                continue;
            }

            char inner = open.Count == 0 ? '\0' : open.Peek(), last = result.Length == 0 ? '\0' : result[^1];
            bool needsSpace = hasSpace && last is not ('\0' or ' ' or '(' or '[') && c is not (')' or ']' or ',');
            hasSpace = false;
            if (c is '"' or '\'')
            {
                int end = FindTextEnd(text, i, text.Length);
                if (needsSpace && inner != '[') result.Append(' ');
                result.Append(FormatText(text[i..end]));
                i = end;
            }
            else if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal) is >= 0 and var found ? found + 2 : text.Length;
                if (last is not ('\0' or ' ')) result.Append(' ');
                result.AppendJoin(' ', text[i..end].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Append(' ');
                i = end;
            }
            else if (c == '\\' && i + 1 < text.Length)
            {
                if (needsSpace) result.Append(' ');
                result.Append(text, i, 2);
                i += 2;
            }
            else if (inner == '[' && c == '=')
            {
                TrimSpace(result);
                result.Append('=');
                i++;
                while (i < text.Length && Characters.IsSpace(text[i])) i++;
                int end = i;
                while (end < text.Length && IsNamePart(text[end])) end++;
                if (end > i) result.Append('"').Append(text, i, end - i).Append('"');
                i = end;
            }
            else if (inner is not ('[' or 'n') && c is '>' or '+' or '~')
            {
                TrimSpace(result);
                if (result.Length > 0 && result[^1] != '(') result.Append(' ');
                result.Append(c).Append(' ');
                i++;
            }
            else
            {
                if (c == ',')
                {
                    TrimSpace(result);
                    result.Append(", ");
                }
                else
                {
                    bool isFormula = inner == 'n' && (c is '+' or '-' || last is '+' or '-');
                    if (needsSpace && !isFormula && !(inner == '[' && c is '~' or '|' or '^' or '$' or '*')) result.Append(' ');
                    if (c is ')' or ']') TrimSpace(result);
                    result.Append(c);
                }

                if (c == '(') open.Push(IsFormula(result) ? 'n' : '(');
                else if (c == '[') open.Push('[');
                else if (c is ')' or ']' && open.Count > 0) open.Pop();
                i++;
            }
        }

        TrimSpace(result);
        return result.ToString();
    }

    /// <summary>True after ":nth-child(" and the like.</summary>
    private static bool IsFormula(StringBuilder text)
    {
        int start = text.Length - 1;
        while (start > 0 && IsNamePart(text[start - 1])) start--;
        return start > 0 && text[start - 1] == ':' && text.ToString(start, text.Length - 1 - start).StartsWith("nth-", StringComparison.OrdinalIgnoreCase);
    }
}
