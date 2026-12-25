using System.Collections.Frozen;

namespace ICompare.Core.Syntax;

/// <summary>YAML files.</summary>
internal sealed class YamlLanguage() : Language("YAML", ".yml", ".yaml", ".clang-format", ".clang-tidy")
{
    private const int MaxIndentation = 1000;

    private static readonly FrozenSet<string> Words =
        ((string[])["true", "false", "null", "yes", "no", "on", "off", "~"]).ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private enum Mode
    {
        Usual,

        /// <summary>After "|" or ">": all lines that are further to the right are text.</summary>
        Block,
        DoubleQuotes,
        SingleQuotes,
    }

    internal override int Scan(ReadOnlySpan<char> line, int state, TokenList? tokens)
    {
        var mode = (Mode)(state & 3);
        int indentation = line.IndexOfAnyExcept(' '), i = 0;
        if (indentation < 0) return state;
        if (mode == Mode.Block)
        {
            if (indentation > state >> 2 || line.IsWhiteSpace())
            {
                tokens?.Add(indentation, line.Length, TokenKind.Text);
                return state;
            }

            mode = Mode.Usual;
        }

        if (mode == Mode.Usual && (line.StartsWith("---") || line.StartsWith("...") || line[0] == '%'))
        {
            int end = line[0] == '%' ? line.Length : 3;
            tokens?.Add(0, end, TokenKind.Directive);
            i = end;
        }

        // Where the key or the dash is that a block of text belongs to.
        int owner = -1;
        while (i < line.Length)
        {
            if (mode != Mode.Usual)
            {
                int end = FindQuote(line, i, mode);
                tokens?.Add(i, end < 0 ? line.Length : end, TokenKind.Text);
                if (end < 0) return (int)mode;
                mode = Mode.Usual;
                i = end;
                continue;
            }

            char c = line[i];
            bool isStart = i == 0 || line[i - 1] is ' ' or '\t' or '[' or '{' or ',' or '(';
            if (c is ' ' or '\t' or ':')
            {
                i++;
            }
            else if (c == '#' && isStart)
            {
                tokens?.Add(i, line.Length, TokenKind.Comment);
                break;
            }
            else if (c is '"' or '\'' && isStart)
            {
                mode = c == '"' ? Mode.DoubleQuotes : Mode.SingleQuotes;
                int end = FindQuote(line, i + 1, mode);
                bool isKey = end >= 0 && line[end..] is [':'] or [':', ' ', ..];
                tokens?.Add(i, end < 0 ? line.Length : end, isKey ? TokenKind.Name : TokenKind.Text);
                if (end < 0) return (int)mode;
                mode = Mode.Usual;
                if (isKey) owner = i;
                i = end;
            }
            else if (c == '-' && (i + 1 == line.Length || line[i + 1] == ' '))
            {
                owner = i++;
            }
            else if (c is '|' or '>' && isStart && line[(i + 1)..] is var rest && rest.TrimStart("+-0123456789") is var after && (after.IsWhiteSpace() || after.TrimStart() is ['#', ..]))
            {
                tokens?.Add(i, line.Length - after.Length, TokenKind.Directive);
                int comment = line[i..].IndexOf('#');
                if (comment > 0) tokens?.Add(i + comment, line.Length, TokenKind.Comment);
                return (int)Mode.Block | Math.Clamp(owner, 0, MaxIndentation) << 2;
            }
            else if (c is '&' or '*' or '!' && isStart)
            {
                int end = i + 1;
                while (end < line.Length && line[end] is not (' ' or ',' or ']' or '}')) end++;
                tokens?.Add(i, end, TokenKind.Directive);
                i = end;
            }
            else
            {
                int end = FindWordEnd(line, i);
                if (end < line.Length && line[end] == ':')
                {
                    tokens?.Add(i, end, TokenKind.Name);
                    owner = i;
                }
                else if (tokens is not null && IsNumber(line[i..end]))
                {
                    tokens.Add(i, end, TokenKind.Number);
                }
                else if (Words.GetAlternateLookup<ReadOnlySpan<char>>().Contains(line[i..end].TrimEnd()))
                {
                    tokens?.Add(i, end, TokenKind.Keyword);
                }

                i = Math.Max(end, i + 1);
            }
        }

        return 0;
    }

    private static bool IsNumber(ReadOnlySpan<char> word)
    {
        word = word.TrimEnd();
        int digit = word is ['-' or '+', ..] ? 1 : 0;
        return digit < word.Length && char.IsAsciiDigit(word[digit]) && FindNumberEnd(word, digit) == word.Length;
    }

    /// <summary>The end of a value or a key, which can have spaces in it.</summary>
    private static int FindWordEnd(ReadOnlySpan<char> line, int start)
    {
        int i = start;
        for (; i < line.Length; i++)
        {
            if (line[i] is ',' or '[' or ']' or '{' or '}') break;
            if (line[i] == ':' && (i + 1 == line.Length || line[i + 1] is ' ' or '\t')) break;
            if (line[i] == '#' && i > start && line[i - 1] is ' ' or '\t') break;
        }

        return i;
    }

    private static int FindQuote(ReadOnlySpan<char> line, int i, Mode mode)
    {
        for (; i < line.Length; i++)
        {
            if (mode == Mode.DoubleQuotes)
            {
                if (line[i] == '\\') i++;
                else if (line[i] == '"') return i + 1;
            }
            else if (line[i] == '\'')
            {
                if (i + 1 == line.Length || line[i + 1] != '\'') return i + 1;
                i++;
            }
        }

        return -1;
    }
}

/// <summary>Files with sections and lines such as "name=value".</summary>
/// <param name="comments">What starts a comment at the start of a line.</param>
/// <param name="separators">What can stand between a name and its value.</param>
/// <param name="values">The language of the values, if they are more than plain text.</param>
internal sealed class IniLanguage(string name, string[] endings, string comments, string separators, CodeLanguage? values = null) : Language(name, endings)
{
    public override bool HasState => values?.HasState == true;

    internal override int Scan(ReadOnlySpan<char> line, int state, TokenList? tokens)
    {
        if (state != 0) return values!.Scan(line, state, tokens);
        int start = line.IndexOfAnyExcept(' ', '\t');
        if (start < 0) return 0;
        if (comments.Contains(line[start]))
        {
            tokens?.Add(start, line.Length, TokenKind.Comment);
            return 0;
        }

        // Lists in TOML can start in the same way.
        int close = line.LastIndexOf(']');
        if (line[start] == '[' && close > start && (values is null || (line[start..close].IndexOf(',') < 0 && line[(close + 1)..].TrimStart() is [] or ['#', ..])))
        {
            tokens?.Add(start, close + 1, TokenKind.Keyword);
            return values?.Scan(line[(close + 1)..], 0, null) ?? 0;
        }

        int separator = line[start..].IndexOfAny(separators);
        if (separator <= 0 || (values is not null && !IsKey(line.Slice(start, separator)))) return values?.Scan(line, 0, tokens) ?? 0;
        int value = start + separator + 1;
        tokens?.Add(start, start + line[start..(value - 1)].TrimEnd().Length, TokenKind.Name);
        if (values is null) return 0;

        int offset = tokens?.Offset ?? 0;
        if (tokens is not null) tokens.Offset = offset + value;
        int end = values.Scan(line[value..], 0, tokens);
        if (tokens is not null) tokens.Offset = offset;
        return end;
    }

    /// <summary>False if the text before a sign is something else, such as a text in a list.</summary>
    private static bool IsKey(ReadOnlySpan<char> name)
    {
        if (name.StartsWith("\"\"\"") || name.StartsWith("'''")) return false;
        foreach (char c in name)
        {
            if (!IsNamePart(c) && c is not ('-' or '.' or ' ' or '\t' or '"' or '\'')) return false;
        }

        return true;
    }
}

/// <summary>Markdown files.</summary>
internal sealed class MarkdownLanguage() : Language("Markdown", ".md", ".markdown", ".mdown", ".mkd")
{
    private const int CommentState = 1;

    /// <summary>In a block of code, the state is how it ends: how many signs, and which.</summary>
    private static int GetFenceState(int count, char sign) => Math.Min(count, 100) << 2 | (sign == '~' ? 2 : 0);

    internal override int Scan(ReadOnlySpan<char> line, int state, TokenList? tokens)
    {
        int start = line.IndexOfAnyExcept(' ', '\t'), i = 0;
        if (state == CommentState)
        {
            i = EndComment(line, 0, tokens);
            if (i < 0) return state;
        }
        else if (start >= 0 && line[start] is '`' or '~' && CountSigns(line[start..]) is >= 3 and var count && start + count is var after)
        {
            tokens?.Add(start, line.Length, TokenKind.Text);
            int fence = GetFenceState(count, line[start]);
            if (state == 0) return line[after..].Contains('`') ? 0 : fence;
            return (fence & 2) == (state & 2) && fence >> 2 >= state >> 2 && line[after..].IsWhiteSpace() ? 0 : state;
        }
        else if (state != 0)
        {
            tokens?.Add(0, line.Length, TokenKind.Text);
            return state;
        }
        else if (start >= 0)
        {
            var rest = line[start..];
            int signs = rest.IndexOfAnyExcept('#');
            if (rest[0] == '#' && signs is >= 0 and <= 6 && rest[signs] == ' ')
            {
                tokens?.Add(start, line.Length, TokenKind.Name);
                return 0;
            }

            // The mark of a list or a quote.
            int digits = rest.IndexOfAnyExceptInRange('0', '9');
            int mark = rest is ['-' or '*' or '+' or '>', ' ', ..] ? 1 : digits is > 0 and < 10 && rest[digits..] is ['.' or ')', ' ', ..] ? digits + 1 : 0;
            tokens?.Add(start, start + mark, TokenKind.Keyword);
            i = start + mark;
        }

        while (i < line.Length)
        {
            int next = line[i..].IndexOfAny('`', '<', ']');
            if (next < 0) break;
            i += next;
            var rest = line[i..];
            if (rest[0] == '`')
            {
                int count2 = CountSigns(rest), end = count2;
                while (end < rest.Length && (rest[end] != '`' || CountSigns(rest[end..]) != count2)) end += rest[end] == '`' ? CountSigns(rest[end..]) : 1;
                if (end < rest.Length) tokens?.Add(i, i + end + count2, TokenKind.Text);
                i += end < rest.Length ? end + count2 : count2;
            }
            else if (rest.StartsWith("<!--"))
            {
                i = EndComment(line, i, tokens);
                if (i < 0) return CommentState;
            }
            else if (rest.StartsWith("](") && rest.IndexOf(')') is > 0 and var close)
            {
                tokens?.Add(i + 2, i + close, TokenKind.Attribute);
                i += close;
            }
            else
            {
                i++;
            }
        }

        return 0;
    }

    private static int CountSigns(ReadOnlySpan<char> text) => text.IndexOfAnyExcept(text[0]) is >= 0 and var end ? end : text.Length;

    private static int EndComment(ReadOnlySpan<char> line, int start, TokenList? tokens)
    {
        int end = line[start..].IndexOf("-->");
        tokens?.Add(start, end < 0 ? line.Length : start + end + 3, TokenKind.Comment);
        return end < 0 ? -1 : start + end + 3;
    }
}
