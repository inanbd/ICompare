using System.Buffers;
using System.Collections.Frozen;

namespace ICompare.Core.Syntax;

/// <summary>How a language writes text in quotes.</summary>
/// <param name="Close">What ends the text. Null if it is the same as what opens it.</param>
internal sealed record StringRule(string Open, string? Close = null)
{
    /// <summary>The next character after this one has no meaning. 0 for none.</summary>
    public char Escape { get; init; } = '\\';

    /// <summary>True if the text can go on in the next line.</summary>
    public bool IsMultiline { get; init; }

    /// <summary>True if a doubled quote stands for one, as in 'it''s'.</summary>
    public bool IsDoubled { get; init; }

    /// <summary>True if there is only one character between the quotes. A quote without another one after it is something else.</summary>
    public bool IsChar { get; init; }

    /// <summary>True for "@…@" in PowerShell: the text starts and ends with whole lines.</summary>
    public bool HasOwnLines { get; init; }

    /// <summary>True for $"…{…}…" in C#, where the code in brackets can have quotes too.</summary>
    public bool HasHoles { get; init; }

    /// <summary>True for `…${…}…` in JavaScript, where the code in brackets can go over several lines.</summary>
    public bool IsTemplate { get; init; }

    public string End => Close ?? Open;
}

/// <summary>What starts and ends a comment.</summary>
/// <param name="IsLineStart">True if both must be at the start of a line, and are followed by a word there.</param>
internal sealed record CommentRule(string Open, string Close, bool IsLineStart = false);

/// <summary>Text without any special characters in it. Each language marks the end of it in another way.</summary>
internal enum RawStrings
{
    None,

    /// <summary>"""…""" with as many quotes as needed.</summary>
    CSharp,

    /// <summary>r#"…"# with as many signs as needed.</summary>
    Rust,

    /// <summary>R"word(…)word".</summary>
    Cpp,

    /// <summary>[==[…]==] with as many signs as needed. Comments are written the same way.</summary>
    Lua,
}

/// <summary>Text that starts in the next line and ends with a line that only has a chosen word.</summary>
internal enum HereDocs
{
    None,

    /// <summary>&lt;&lt;WORD.</summary>
    Shell,

    /// <summary>&lt;&lt;WORD without a space, because the signs can also mean something else.</summary>
    Ruby,

    /// <summary>&lt;&lt;&lt;WORD, which can end with other code after the word.</summary>
    Php,
}

/// <summary>A programming language, described by what its comments, texts and keywords look like.</summary>
internal sealed class CodeLanguage(string name, params string[] endings) : Language(name, endings)
{
    private const int MaxTemplates = 3;
    private const int BitsPerTemplate = 5;
    private const int MaxDepth = (1 << BitsPerTemplate) - 1;

    private enum Mode
    {
        Code,
        Comment,
        Text,
        Raw,
        HereDoc,
    }

    /// <param name="Index">Which kind of comment or text.</param>
    /// <param name="Data">How many quotes or levels there are, or a word. In JavaScript, the brackets of all templates around.</param>
    private readonly record struct State(Mode Mode, int Index, int Data)
    {
        public static State From(int value) => new((Mode)(value & 7), value >> 3 & 15, value >> 7 & 0xFFFF);

        public int ToNumber() => (int)Mode | Index << 3 | Data << 7;
    }

    private SearchValues<char>? _starts, _startsInTemplate;

    public string[] LineComments { get; init; } = ["//"];

    public CommentRule[] BlockComments { get; init; } = [new("/*", "*/")];

    /// <summary>Words that start a comment, such as REM.</summary>
    public string[] CommentWords { get; init; } = [];

    /// <summary>True if a comment only starts after a space, so that "a#b" is none.</summary>
    public bool SeparatesComments { get; init; }

    /// <summary>True if a comment can have other comments in it.</summary>
    public bool NestsComments { get; init; }

    /// <summary>In the order in which they are tried.</summary>
    public StringRule[] Strings { get; init; } = [new("\""), new("'")];

    public RawStrings RawStrings { get; init; }

    public HereDocs HereDocs { get; init; }

    /// <summary>Separated by spaces.</summary>
    public string Keywords { init => _keywords = value.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToFrozenSet(_comparer); }

    /// <summary>Must be set before the keywords.</summary>
    public bool IgnoresCase { init => _comparer = value ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal; }

    /// <summary>What a name can have besides letters, digits and underscores.</summary>
    public string NameSigns { get; init; } = "";

    /// <summary>True for lines such as "#if".</summary>
    public bool HasDirectives { get; init; }

    /// <summary>Directives with plain text after them.</summary>
    public string[] TextDirectives { get; init; } = [];

    /// <summary>True for names such as "@Override".</summary>
    public bool HasAnnotations { get; init; }

    /// <summary>What variables start with. 0 for none.</summary>
    public char Variable { get; init; }

    /// <summary>Signs that are the name of a variable, although they usually mean something else.</summary>
    public string SpecialVariables { get; init; } = "";

    /// <summary>What looks like the start of a comment, but is none.</summary>
    public string NoComment { get; init; } = " ";

    /// <summary>True for /regular expressions/.</summary>
    public bool HasRegex { get; init; }

    /// <summary>True if the names of properties are in quotes, as in JSON.</summary>
    public bool QuotesNames { get; init; }

    /// <summary>The next character after this one has no meaning, also outside of text. 0 for none.</summary>
    public char Escape { get; init; }

    /// <summary>What leads back to the language around this one. Empty for none.</summary>
    public string Stop { get; init; } = "";

    private StringComparer _comparer = StringComparer.Ordinal;
    private FrozenSet<string> _keywords = [];

    public override bool HasState =>
        BlockComments.Length > 0 || RawStrings != RawStrings.None || HereDocs != HereDocs.None || Strings.Any(rule => rule.IsMultiline || rule.Escape != 0);

    internal override int Scan(ReadOnlySpan<char> line, int state, TokenList? tokens) => Scan(line, state, tokens, out _);

    /// <param name="stop">Where another language goes on, or the end of the line.</param>
    public int Scan(ReadOnlySpan<char> line, int state, TokenList? tokens, out int stop)
    {
        var current = State.From(state);
        int position = 0, word = -1;
        stop = line.Length;
        if (current.Mode == Mode.HereDoc)
        {
            position = FindHereDocEnd(line, current.Data);
            tokens?.Add(0, position < 0 ? line.Length : position, TokenKind.Text);
            if (position < 0) return state;
            current = default;
        }

        while (true)
        {
            // Only code returns to other modes. All of them move on or end the line.
            switch (current.Mode)
            {
                case Mode.Comment: position = ScanComment(line, position, ref current, tokens); break;
                case Mode.Text: position = ScanText(line, position, position, ref current, tokens); break;
                case Mode.Raw: position = ScanRaw(line, position, position, ref current, tokens); break;
            }

            if (position >= line.Length) break;
            position = ScanCode(line, position, ref current, tokens, ref word, ref stop);
            if (position >= line.Length || stop < line.Length) break;
        }

        return word >= 0 && current.Mode == Mode.Code ? new State(Mode.HereDoc, 0, word).ToNumber() : current.ToNumber();
    }

    private int ScanCode(ReadOnlySpan<char> line, int position, ref State state, TokenList? tokens, ref int word, ref int stop)
    {
        var starts = state.Data > 0 ? _startsInTemplate ??= FindStarts(true) : _starts ??= FindStarts(false);
        for (int i = position; i < line.Length;)
        {
            if (tokens is null)
            {
                int next = line[i..].IndexOfAny(starts);
                if (next < 0) return line.Length;
                i += next;
            }

            char c = line[i];
            var rest = line[i..];
            if (tokens is not null && IsNameStart(c))
            {
                int end = FindNameEnd(line, i);
                var name = line[i..end];
                if (IsCommentWord(line, i, name))
                {
                    tokens.Add(i, line.Length, TokenKind.Comment);
                    return line.Length;
                }

                bool isMember = i > 0 && (line[i - 1] is '@' or '$' or '\\' || (line[i - 1] == '.' && (i == 1 || line[i - 2] != '.')));
                if (!isMember && _keywords.GetAlternateLookup<ReadOnlySpan<char>>().Contains(name)) tokens.Add(i, end, TokenKind.Keyword);
                i = end;
                continue;
            }

            if (tokens is not null && (char.IsAsciiDigit(c) || (c == '.' && rest.Length > 1 && char.IsAsciiDigit(rest[1]) && (i == 0 || line[i - 1] != '.'))))
            {
                int end = FindNumberEnd(line, i);
                tokens.Add(i, end, TokenKind.Number);
                i = end;
                continue;
            }

            if (Stop.Length > 0 && rest.StartsWith(Stop))
            {
                stop = i;
                return i;
            }

            if ((c == Escape && Escape != 0) || (SpecialVariables.Length > 0 && c == Variable && rest.Length > 1 && SpecialVariables.Contains(rest[1])))
            {
                i += 2;
                continue;
            }

            if (HasDirectives && c == '#' && line[..i].IsWhiteSpace())
            {
                i = ScanDirective(line, i, tokens);
                continue;
            }

            if (FindBlockComment(line, i) is >= 0 and var comment)
            {
                state = state with { Mode = Mode.Comment, Index = comment, Data = NestsComments ? 1 : state.Data };
                tokens?.Add(i, i + BlockComments[comment].Open.Length, TokenKind.Comment);
                return i + BlockComments[comment].Open.Length is var inside && inside < line.Length ? inside : line.Length;
            }

            if (IsLineComment(line, i))
            {
                if (RawStrings == RawStrings.Lua && FindLuaLevel(line, i + 2) is >= 0 and var level)
                {
                    state = new State(Mode.Raw, 1, level);
                    return ScanRaw(line, i, i + level + 4, ref state, tokens);
                }

                int end = Stop.Length > 0 && rest.IndexOf(Stop) is >= 0 and var next ? i + next : line.Length;
                tokens?.Add(i, end, TokenKind.Comment);
                if (end < line.Length) stop = end;
                return end;
            }

            if (FindRaw(line, i) is { } raw)
            {
                state = new State(Mode.Raw, 0, raw.Data);
                i = ScanRaw(line, i, raw.Start, ref state, tokens);
                if (state.Mode != Mode.Code) return line.Length;
                continue;
            }

            if (FindString(line, i) is >= 0 and var index)
            {
                var data = state.Data;
                state = state with { Mode = Mode.Text, Index = index };
                i = ScanText(line, i, i + Strings[index].Open.Length, ref state, tokens);
                if (state.Mode != Mode.Code) return line.Length;

                // A template can have code in it, for which other characters matter.
                if (state.Data != data) return i;
                continue;
            }

            if (HasRegex && c == '/' && FindRegexEnd(line, i) is > 0 and var regexEnd)
            {
                tokens?.Add(i, regexEnd, TokenKind.Text);
                i = regexEnd;
                continue;
            }

            if (HereDocs != HereDocs.None && c == '<' && FindHereDoc(line, i, out int hash) is > 0 and var hereDocEnd)
            {
                tokens?.Add(i, hereDocEnd, TokenKind.Text);
                word = hash;
                i = hereDocEnd;
                continue;
            }

            if (state.Data > 0 && c is '{' or '}' && ScanBracket(c, ref state))
            {
                tokens?.Add(i, i + 1, TokenKind.Text);
                return i + 1 < line.Length ? i + 1 : line.Length;
            }

            if (tokens is not null && c == Variable && Variable != 0 && FindVariableEnd(line, i) is > 0 and var variableEnd)
            {
                tokens.Add(i, variableEnd, TokenKind.Attribute);
                i = variableEnd;
                continue;
            }

            if (tokens is not null && HasAnnotations && c == '@' && rest.Length > 1 && IsNameStart(rest[1]))
            {
                int end = FindNameEnd(line, i + 1);
                tokens.Add(i, end, TokenKind.Directive);
                i = end;
                continue;
            }

            i++;
        }

        return line.Length;
    }

    /// <summary>All characters that can change the state, so that everything between them can be skipped.</summary>
    private SearchValues<char> FindStarts(bool isInTemplate)
    {
        var starts = new HashSet<char>();
        foreach (string open in LineComments.Concat(BlockComments.Select(rule => rule.Open)).Concat(Strings.Select(rule => rule.Open))) starts.Add(open[0]);
        if (Escape != 0) starts.Add(Escape);
        if (SpecialVariables.Length > 0) starts.Add(Variable);
        if (HasDirectives) starts.Add('#');
        if (RawStrings == RawStrings.Lua) starts.Add('[');
        if (HereDocs != HereDocs.None) starts.Add('<');
        if (HasRegex) starts.Add('/');
        if (Stop.Length > 0) starts.Add(Stop[0]);
        if (isInTemplate) starts.UnionWith("{}");
        return SearchValues.Create([.. starts]);
    }

    private bool IsNameStart(char c) => !char.IsAsciiDigit(c) && (IsNamePart(c) || (NameSigns.Length > 0 && c != '-' && NameSigns.Contains(c)));

    private int FindNameEnd(ReadOnlySpan<char> line, int start)
    {
        int end = start + 1;
        while (end < line.Length && (IsNamePart(line[end]) || (NameSigns.Length > 0 && NameSigns.Contains(line[end])))) end++;
        return end;
    }

    private bool IsCommentWord(ReadOnlySpan<char> line, int start, ReadOnlySpan<char> name)
    {
        if (CommentWords.Length == 0 || line[..start].TrimEnd() is var before && before.Length > 0 && before[^1] is not ('&' or ':' or '@' or '(')) return false;
        foreach (string word in CommentWords)
        {
            if (name.Equals(word, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private int ScanDirective(ReadOnlySpan<char> line, int start, TokenList? tokens)
    {
        int name = start + 1;
        while (name < line.Length && line[name] is ' ' or '\t') name++;
        int end = name;
        while (end < line.Length && IsNamePart(line[end])) end++;
        tokens?.Add(start, end, TokenKind.Directive);
        foreach (string directive in TextDirectives)
        {
            if (line[name..end].SequenceEqual(directive)) return line.Length;
        }

        // #include <name>
        if (line[name..end].SequenceEqual("include") && line[end..].TrimStart() is ['<', ..] && line[end..].IndexOf('>') is > 0 and var close)
        {
            int open = end + line[end..].IndexOf('<');
            tokens?.Add(open, end + close + 1, TokenKind.Text);
            return end + close + 1;
        }

        return end;
    }

    private bool IsLineComment(ReadOnlySpan<char> line, int start)
    {
        foreach (string comment in LineComments)
        {
            if (!line[start..].StartsWith(comment)) continue;
            return !line[start..].StartsWith(NoComment) && (!SeparatesComments || start == 0 || line[start - 1] is ' ' or '\t' or ';' or '|' or '&' or '(' or ')');
        }

        return false;
    }

    private int FindBlockComment(ReadOnlySpan<char> line, int start)
    {
        for (int i = 0; i < BlockComments.Length; i++)
        {
            var rule = BlockComments[i];
            if (line[start] == rule.Open[0] && (!rule.IsLineStart || (start == 0 && line.Length > 1 && char.IsAsciiLetter(line[1]))) && line[start..].StartsWith(rule.Open)) return i;
        }

        return -1;
    }

    private int ScanComment(ReadOnlySpan<char> line, int position, ref State state, TokenList? tokens)
    {
        var rule = BlockComments[state.Index];
        int end = position;
        if (rule.IsLineStart)
        {
            if (position == 0 && line.StartsWith(rule.Close)) state = default;
            tokens?.Add(position, line.Length, TokenKind.Comment);
            return line.Length;
        }

        while (true)
        {
            int close = line[end..].IndexOf(rule.Close), open = NestsComments ? line[end..].IndexOf(rule.Open) : -1;
            if (open >= 0 && (close < 0 || open < close))
            {
                end += open + rule.Open.Length;
                state = state with { Data = Math.Min(state.Data + 1, 0xFFFF) };
                continue;
            }

            if (close < 0)
            {
                tokens?.Add(position, line.Length, TokenKind.Comment);
                return line.Length;
            }

            end += close + rule.Close.Length;
            if (NestsComments && state.Data > 1)
            {
                state = state with { Data = state.Data - 1 };
                continue;
            }

            tokens?.Add(position, end, TokenKind.Comment);
            state = new State(Mode.Code, 0, NestsComments ? 0 : state.Data);
            return end;
        }
    }

    private int FindString(ReadOnlySpan<char> line, int start)
    {
        for (int i = 0; i < Strings.Length; i++)
        {
            var rule = Strings[i];
            if (line[start] != rule.Open[0] || !line[start..].StartsWith(rule.Open)) continue;
            int inside = start + rule.Open.Length;
            if (rule.IsChar && FindCharEnd(line, inside, rule) < 0) continue;
            if (rule.HasOwnLines && !line[inside..].IsWhiteSpace()) continue;

            // $"""…""" is raw.
            if (rule.HasHoles && RawStrings == RawStrings.CSharp && line[inside..].StartsWith("\"\"")) continue;
            return i;
        }

        return -1;
    }

    private static int FindCharEnd(ReadOnlySpan<char> line, int inside, StringRule rule)
    {
        if (inside + 1 >= line.Length) return -1;
        int length = line[inside] != rule.Escape ? char.IsHighSurrogate(line[inside]) ? 2 : 1
            : line[(inside + 2)..].IndexOf(rule.Open[0]) is >= 0 and < 10 and var more ? more + 2 : -1;
        return length > 0 && inside + length < line.Length && line[inside + length] == rule.Open[0] ? inside + length + 1 : -1;
    }

    /// <param name="start">Where the text starts in this line, together with its quotes.</param>
    /// <param name="inside">Where to look for the end.</param>
    private int ScanText(ReadOnlySpan<char> line, int start, int inside, ref State state, TokenList? tokens)
    {
        var rule = Strings[state.Index];
        int end;
        bool isEscaped = false;
        if (rule.IsTemplate) return ScanTemplate(line, start, inside, ref state, tokens);
        if (rule.IsChar) end = FindCharEnd(line, inside, rule);
        else if (rule.HasOwnLines) end = start == 0 && inside == 0 && line.StartsWith(rule.End) ? rule.End.Length : -1;
        else if (rule.HasHoles) end = FindEndAfterHoles(line, inside, 0);
        else end = FindEnd(line, inside, rule, out isEscaped);

        int stop = end < 0 ? line.Length : end;
        bool isName = QuotesNames && end >= 0 && line[end..].TrimStart() is [':', ..];
        tokens?.Add(start, stop, isName ? TokenKind.Name : TokenKind.Text);
        if (end >= 0 || !(rule.IsMultiline || rule.HasOwnLines || isEscaped)) state = state with { Mode = Mode.Code, Index = 0 };
        return stop;
    }

    /// <summary>Where a text ends, or -1 if it does not end in this line.</summary>
    /// <param name="isEscaped">True if the line ends with the escape sign, so that the text goes on in the next one.</param>
    private static int FindEnd(ReadOnlySpan<char> line, int position, StringRule rule, out bool isEscaped)
    {
        isEscaped = false;
        string close = rule.End;
        while (position < line.Length)
        {
            int next = rule.Escape != 0 ? line[position..].IndexOfAny(close[0], rule.Escape) : line[position..].IndexOf(close[0]);
            if (next < 0) return -1;
            position += next;
            if (line[position] == rule.Escape && rule.Escape != 0)
            {
                isEscaped = position == line.Length - 1;
                position += 2;
            }
            else if (!line[position..].StartsWith(close))
            {
                position++;
            }
            else if (rule.IsDoubled && line[(position + close.Length)..].StartsWith(close))
            {
                position += 2 * close.Length;
            }
            else
            {
                return position + close.Length;
            }
        }

        return -1;
    }

    /// <summary>Where a text ends that has code in curly brackets, or -1. The code can have texts of the same kind.</summary>
    private static int FindEndAfterHoles(ReadOnlySpan<char> line, int position, int level)
    {
        for (int i = position; i < line.Length; i++)
        {
            switch (line[i])
            {
                case '\\': i++; break;
                case '"': return i + 1;
                case '{' when i + 1 < line.Length && line[i + 1] == '{': i++; break;
                case '{' when level < 8:
                    i = FindHoleEnd(line, i + 1, level + 1);
                    if (i < 0) return -1;
                    break;
            }
        }

        return -1;
    }

    /// <summary>Where the bracket is that closes a piece of code in a text, or -1.</summary>
    private static int FindHoleEnd(ReadOnlySpan<char> line, int position, int level)
    {
        int depth = 1;
        for (int i = position; i < line.Length; i++)
        {
            switch (line[i])
            {
                case '{': depth++; break;
                case '}':
                    if (--depth == 0) return i;
                    break;
                case '"':
                    int end = FindEndAfterHoles(line, i + 1, i > 0 && line[i - 1] == '$' ? level : int.MaxValue);
                    if (end < 0) return -1;
                    i = end - 1;
                    break;
            }
        }

        return -1;
    }

    private int ScanTemplate(ReadOnlySpan<char> line, int start, int position, ref State state, TokenList? tokens)
    {
        while (position < line.Length)
        {
            int next = line[position..].IndexOfAny('`', '\\', '$');
            if (next < 0) break;
            position += next;
            if (line[position] == '\\')
            {
                position += 2;
            }
            else if (line[position] == '`')
            {
                tokens?.Add(start, position + 1, TokenKind.Text);
                state = state with { Mode = Mode.Code, Index = 0 };
                return position + 1;
            }
            else if (line[position..].StartsWith("${") && state.Data >> (MaxTemplates - 1) * BitsPerTemplate == 0)
            {
                // The brackets of this template are counted from now on, until its code ends.
                tokens?.Add(start, position + 2, TokenKind.Text);
                state = new State(Mode.Code, 0, state.Data << BitsPerTemplate | 1);
                return position + 2;
            }
            else
            {
                position++;
            }
        }

        tokens?.Add(start, line.Length, TokenKind.Text);
        return line.Length;
    }

    /// <summary>Counts a bracket in the code of a template. Returns true if the template goes on after it.</summary>
    private bool ScanBracket(char bracket, ref State state)
    {
        int depth = state.Data & MaxDepth;
        if (bracket == '{')
        {
            if (depth < MaxDepth) state = state with { Data = state.Data + 1 };
            return false;
        }

        if (depth > 1)
        {
            state = state with { Data = state.Data - 1 };
            return false;
        }

        state = new State(Mode.Text, Array.FindIndex(Strings, rule => rule.IsTemplate), state.Data >> BitsPerTemplate);
        return true;
    }

    /// <summary>Finds the start of a raw text at a position, and what is needed to find its end.</summary>
    private (int Start, int Data)? FindRaw(ReadOnlySpan<char> line, int position)
    {
        if (RawStrings == RawStrings.Lua) return FindLuaLevel(line, position) is >= 0 and var level ? (position + level + 2, level) : null;
        if (RawStrings == RawStrings.None || line[position] != '"') return null;
        switch (RawStrings)
        {
            case RawStrings.CSharp:
                int quotes = line[position..].IndexOfAnyExcept('"');
                if (quotes < 0) quotes = line.Length - position;
                return quotes < 3 || (position > 0 && line[position - 1] == '@') ? null : (position + quotes, quotes);

            case RawStrings.Rust:
                int letter = position - 1;
                while (letter >= 0 && line[letter] == '#') letter--;
                if (letter < 0 || line[letter] != 'r' || (letter > 0 && IsNamePart(line[letter - 1]) && line[letter - 1] is not ('b' or 'c'))) return null;
                return (position + 1, position - 1 - letter);

            default:
                if (position == 0 || line[position - 1] != 'R' || (position > 1 && IsNamePart(line[position - 2]) && line[position - 2] is not ('8' or 'u' or 'U' or 'L'))) return null;
                int bracket = line[position..].IndexOf('(');
                return bracket is < 1 or > 17 ? null : (position + bracket + 1, GetHash(line[(position + 1)..(position + bracket)]));
        }
    }

    /// <summary>How many signs are in "[==[" at a position, or -1 if there is something else.</summary>
    private static int FindLuaLevel(ReadOnlySpan<char> line, int position)
    {
        if (position >= line.Length || line[position] != '[') return -1;
        int level = 0;
        while (position + level + 1 < line.Length && line[position + level + 1] == '=') level++;
        return position + level + 1 < line.Length && line[position + level + 1] == '[' ? level : -1;
    }

    private int ScanRaw(ReadOnlySpan<char> line, int start, int inside, ref State state, TokenList? tokens)
    {
        int end = FindRawEnd(line, Math.Min(inside, line.Length), state.Data);
        tokens?.Add(start, end < 0 ? line.Length : end, state.Index == 1 ? TokenKind.Comment : TokenKind.Text);
        if (end < 0) return line.Length;
        state = default;
        return end;
    }

    private int FindRawEnd(ReadOnlySpan<char> line, int position, int data)
    {
        char first = RawStrings switch { RawStrings.Cpp => ')', RawStrings.Lua => ']', _ => '"' };
        for (; position < line.Length; position++)
        {
            int next = line[position..].IndexOf(first);
            if (next < 0) return -1;
            position += next;
            var rest = line[(position + 1)..];
            switch (RawStrings)
            {
                case RawStrings.CSharp:
                    // More quotes than needed belong to the text.
                    int quotes = rest.IndexOfAnyExcept('"') is >= 0 and var more ? more + 1 : rest.Length + 1;
                    if (quotes >= data) return position + quotes;
                    position += quotes - 1;
                    break;

                case RawStrings.Rust:
                    if (rest.Length >= data && rest[..data].IndexOfAnyExcept('#') < 0) return position + 1 + data;
                    break;

                case RawStrings.Lua:
                    if (rest.Length > data && rest[data] == ']' && rest[..data].IndexOfAnyExcept('=') < 0) return position + data + 2;
                    break;

                default:
                    if (rest.IndexOf('"') is >= 0 and <= 16 and var quote && GetHash(rest[..quote]) == data) return position + quote + 2;
                    break;
            }
        }

        return -1;
    }

    /// <summary>Where a regular expression ends that starts at a position, or -1 if the sign means a division.</summary>
    private int FindRegexEnd(ReadOnlySpan<char> line, int start)
    {
        var before = line[..start].TrimEnd();
        if (before.Length > 0)
        {
            char last = before[^1];
            if (last is ')' or ']' or '}' or '"' or '\'' or '`' or '<') return -1;
            if (IsNamePart(last) || last == '$')
            {
                int word = before.Length;
                while (word > 0 && (IsNamePart(before[word - 1]) || before[word - 1] == '$')) word--;
                if (before[word..] is not ("return" or "typeof" or "case" or "in" or "of" or "delete" or "void" or "throw" or "new" or "else" or "do" or "yield" or "await")) return -1;
            }
        }

        bool isInClass = false;
        for (int i = start + 1; i < line.Length; i++)
        {
            switch (line[i])
            {
                case '\\': i++; break;
                case '[': isInClass = true; break;
                case ']': isInClass = false; break;
                case '/' when !isInClass:
                    if (i == start + 1) return -1;
                    i++;
                    while (i < line.Length && char.IsAsciiLetter(line[i])) i++;
                    return i;
            }
        }

        return -1;
    }

    /// <summary>Where the word ends that will end a text in the next lines, or -1 if there is none.</summary>
    private int FindHereDoc(ReadOnlySpan<char> line, int start, out int hash)
    {
        hash = 0;
        int signs = HereDocs == HereDocs.Php ? 3 : 2;
        var rest = line[start..];
        if (rest.IndexOfAnyExcept('<') != signs || (start > 0 && line[start - 1] == '<')) return -1;
        int i = signs;
        bool isMarked = HereDocs != HereDocs.Php && i < rest.Length && rest[i] is '-' or '~';
        if (isMarked) i++;
        int space = i;
        while (i < rest.Length && rest[i] is ' ' or '\t') i++;
        if (HereDocs == HereDocs.Ruby && i > space) return -1;
        char quote = i < rest.Length && rest[i] is '\'' or '"' or '\\' ? rest[i] : '\0';
        if (quote != 0) i++;
        int end = i;
        while (end < rest.Length && IsNamePart(rest[end])) end++;
        if (end == i || char.IsAsciiDigit(rest[i])) return -1;
        if (HereDocs == HereDocs.Ruby && !isMarked && quote == 0 && !char.IsAsciiLetterUpper(rest[i])) return -1;

        // In $((1 << N)) it is a number.
        if (HereDocs == HereDocs.Shell && line[..start].LastIndexOf("((") is >= 0 and var brackets && line[brackets..start].IndexOf("))") < 0) return -1;
        hash = GetHash(rest[i..end]);
        return start + (quote is '\'' or '"' && end < rest.Length && rest[end] == quote ? end + 1 : end);
    }

    /// <summary>Where the word is over that ends a text, or -1 if the line belongs to the text.</summary>
    private int FindHereDocEnd(ReadOnlySpan<char> line, int hash)
    {
        int start = line.Length - line.TrimStart().Length, end = start;
        while (end < line.Length && IsNamePart(line[end])) end++;
        bool isEnd = end > start && GetHash(line[start..end]) == hash && (HereDocs == HereDocs.Php || line[end..].IsWhiteSpace());
        return isEnd ? end : -1;
    }

    private int FindVariableEnd(ReadOnlySpan<char> line, int start)
    {
        int i = start + 1;
        if (i < line.Length && line[i] is '{' or '(') i++;
        int name = i;
        while (i < line.Length && IsNamePart(line[i])) i++;
        if (i == name) return -1;

        // %NAME% in batch files.
        return Variable == '%' && i < line.Length && line[i] == '%' ? i + 1 : i;
    }
}
