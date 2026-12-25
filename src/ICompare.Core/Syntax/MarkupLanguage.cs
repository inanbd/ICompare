namespace ICompare.Core.Syntax;

/// <summary>XML and HTML. Web pages can have scripts, styles and PHP code in them.</summary>
/// <param name="script">The language in "script" tags, or null if tags are all the same.</param>
/// <param name="style">The language in "style" tags.</param>
/// <param name="php">The language in "&lt;?php … ?>", or null if there is none.</param>
internal sealed class MarkupLanguage(string name, string[] endings, Language? script = null, Language? style = null, CodeLanguage? php = null)
    : Language(name, endings)
{
    private const int InnerShift = 8;

    private enum Mode
    {
        Text,

        /// <summary>Between the attributes of a tag.</summary>
        Tag,
        DoubleQuotes,
        SingleQuotes,
        Comment,
        Data,
        Instruction,
        DocType,

        /// <summary>In the square brackets of a document type, which has tags of its own.</summary>
        DocTypeParts,

        /// <summary>In a script or style.</summary>
        Inner,
        Php,
    }

    private enum Element
    {
        Other,
        Script,
        Style,
    }

    /// <param name="Element">The tag around the text, or the one that is still open.</param>
    /// <param name="Return">Where PHP code goes back to. Only the first modes can be there.</param>
    /// <param name="Inner">The state of the language inside.</param>
    private record struct State(Mode Mode, Element Element, Mode Return, int Inner)
    {
        public static State From(int value) => new((Mode)(value & 15), (Element)(value >> 4 & 3), (Mode)(value >> 6 & 3), value >> InnerShift);

        public readonly int ToNumber() => (int)Mode | (int)Element << 4 | (int)Return << 6 | Inner << InnerShift;
    }

    internal override int Scan(ReadOnlySpan<char> line, int state, TokenList? tokens)
    {
        var current = State.From(state);
        for (int i = 0; i < line.Length;)
        {
            i = current.Mode switch
            {
                Mode.Text => ScanContent(line, i, ref current, tokens),
                Mode.Tag => ScanTag(line, i, ref current, tokens),
                Mode.DoubleQuotes or Mode.SingleQuotes => ScanValue(line, i, i, ref current, tokens),
                Mode.Comment => ScanUntil(line, i, i, "-->", TokenKind.Comment, ref current, tokens),
                Mode.Data => ScanUntil(line, i, i, "]]>", TokenKind.Text, ref current, tokens),
                Mode.Instruction => ScanUntil(line, i, i, "?>", TokenKind.Directive, ref current, tokens),
                Mode.DocType => ScanDocType(line, i, ref current, tokens),
                Mode.DocTypeParts => ScanUntil(line, i, i, "]>", TokenKind.Directive, ref current, tokens),
                Mode.Inner => ScanInner(line, i, ref current, tokens),
                _ => ScanPhp(line, i, ref current, tokens),
            };
        }

        return current.ToNumber();
    }

    private int ScanContent(ReadOnlySpan<char> line, int i, ref State state, TokenList? tokens)
    {
        while (i < line.Length)
        {
            int next = line[i..].IndexOfAny('<', '&');
            if (next < 0) return line.Length;
            i += next;
            var rest = line[i..];
            if (rest[0] == '&')
            {
                int end = rest.IndexOf(';');
                bool isEntity = end is > 1 and < 12 && (rest[1] == '#' || char.IsAsciiLetter(rest[1])) && !rest[1..end].ContainsAny(" \t<&\"");
                if (isEntity) tokens?.Add(i, i + end + 1, TokenKind.Number);
                i += isEntity ? end + 1 : 1;
            }
            else if (rest.StartsWith("<!--"))
            {
                state.Mode = Mode.Comment;
                return ScanUntil(line, i, i + 4, "-->", TokenKind.Comment, ref state, tokens);
            }
            else if (rest.StartsWith("<![CDATA["))
            {
                state.Mode = Mode.Data;
                return ScanUntil(line, i, i + 9, "]]>", TokenKind.Text, ref state, tokens);
            }
            else if (php is not null && StartsPhp(rest, out int length))
            {
                return StartPhp(i, length, ref state, tokens);
            }
            else if (rest.StartsWith("<?"))
            {
                state.Mode = Mode.Instruction;
                return ScanUntil(line, i, i + 2, "?>", TokenKind.Directive, ref state, tokens);
            }
            else if (rest.StartsWith("<!"))
            {
                state.Mode = Mode.DocType;
                return ScanDocType(line, i, ref state, tokens);
            }
            else if (rest.Length > 1 && (char.IsLetter(rest[1]) || rest[1] is '/' or '_'))
            {
                int end = i + (rest[1] == '/' ? 2 : 1), nameStart = end;
                while (end < line.Length && (IsNamePart(line[end]) || line[end] is '-' or '.' or ':')) end++;
                tokens?.Add(i, end, TokenKind.Name);
                state.Mode = Mode.Tag;
                state.Element = script is null || rest[1] == '/' ? Element.Other
                    : line[nameStart..end].Equals("script", StringComparison.OrdinalIgnoreCase) ? Element.Script
                    : line[nameStart..end].Equals("style", StringComparison.OrdinalIgnoreCase) ? Element.Style
                    : Element.Other;
                return end;
            }
            else
            {
                i++;
            }
        }

        return line.Length;
    }

    private int ScanTag(ReadOnlySpan<char> line, int i, ref State state, TokenList? tokens)
    {
        while (i < line.Length)
        {
            char c = line[i];
            if (c is '"' or '\'')
            {
                state.Mode = c == '"' ? Mode.DoubleQuotes : Mode.SingleQuotes;
                return ScanValue(line, i, i + 1, ref state, tokens);
            }

            if (c == '>')
            {
                tokens?.Add(i, i + 1, TokenKind.Name);
                state.Mode = state.Element == Element.Other ? Mode.Text : Mode.Inner;
                state.Inner = 0;
                return i + 1;
            }

            if (line[i..].StartsWith("/>"))
            {
                tokens?.Add(i, i + 2, TokenKind.Name);
                (state.Mode, state.Element) = (Mode.Text, Element.Other);
                return i + 2;
            }

            if (php is not null && StartsPhp(line[i..], out int length)) return StartPhp(i, length, ref state, tokens);
            if (c == '<')
            {
                // The last tag was never closed.
                (state.Mode, state.Element) = (Mode.Text, Element.Other);
                return i;
            }

            if (char.IsWhiteSpace(c) || c is '=' or '/')
            {
                i++;
                continue;
            }

            // Values can also be without quotes, as in width=100.
            int end = i + 1;
            while (end < line.Length && !char.IsWhiteSpace(line[end]) && line[end] is not ('=' or '>' or '"' or '\'' or '<') && !line[end..].StartsWith("/>")) end++;
            tokens?.Add(i, end, line[..i].TrimEnd() is [.., '='] ? TokenKind.Text : TokenKind.Attribute);
            i = end;
        }

        return line.Length;
    }

    private int ScanValue(ReadOnlySpan<char> line, int start, int inside, ref State state, TokenList? tokens)
    {
        char quote = state.Mode == Mode.DoubleQuotes ? '"' : '\'';
        while (true)
        {
            int next = php is null ? line[inside..].IndexOf(quote) : line[inside..].IndexOfAny(quote, '<');
            if (next < 0)
            {
                tokens?.Add(start, line.Length, TokenKind.Text);
                return line.Length;
            }

            inside += next;
            if (line[inside] == quote)
            {
                tokens?.Add(start, inside + 1, TokenKind.Text);
                state.Mode = Mode.Tag;
                return inside + 1;
            }

            if (StartsPhp(line[inside..], out int length))
            {
                tokens?.Add(start, inside, TokenKind.Text);
                return StartPhp(inside, length, ref state, tokens);
            }

            inside++;
        }
    }

    /// <summary>Goes on to the end of a comment or something like it.</summary>
    private static int ScanUntil(ReadOnlySpan<char> line, int start, int inside, string end, TokenKind kind, ref State state, TokenList? tokens)
    {
        int stop = line[inside..].IndexOf(end) is >= 0 and var next ? inside + next + end.Length : -1;
        tokens?.Add(start, stop < 0 ? line.Length : stop, kind);
        if (stop < 0) return line.Length;
        state.Mode = Mode.Text;
        return stop;
    }

    private static int ScanDocType(ReadOnlySpan<char> line, int start, ref State state, TokenList? tokens)
    {
        int next = line[start..].IndexOfAny('[', '>');
        if (next < 0)
        {
            tokens?.Add(start, line.Length, TokenKind.Directive);
            return line.Length;
        }

        tokens?.Add(start, start + next + 1, TokenKind.Directive);
        state.Mode = line[start + next] == '[' ? Mode.DocTypeParts : Mode.Text;
        return start + next + 1;
    }

    private int ScanInner(ReadOnlySpan<char> line, int start, ref State state, TokenList? tokens)
    {
        // The first end tag counts, even in the middle of a text.
        string tag = state.Element == Element.Script ? "</script" : "</style";
        int end = line[start..].IndexOf(tag, StringComparison.OrdinalIgnoreCase) is >= 0 and var next ? start + next : line.Length;
        int code = -1, length = 0;
        if (php is not null)
        {
            for (int i = start; i < end && line[i..end].IndexOf("<?") is >= 0 and var sign; i++)
            {
                i += sign;
                if (!StartsPhp(line[i..end], out length)) continue;
                code = end = i;
                break;
            }
        }

        var inner = (state.Element == Element.Script ? script : style)!;
        int offset = tokens?.Offset ?? 0;
        if (tokens is not null) tokens.Offset = offset + start;
        state.Inner = inner.Scan(line[start..end], state.Inner, tokens);
        if (tokens is not null) tokens.Offset = offset;
        if (code >= 0)
        {
            // What comes after the code starts anew, because there is no room for two states.
            state.Mode = Mode.Text;
            return StartPhp(code, length, ref state, tokens);
        }

        if (end < line.Length) state = default;
        return end;
    }

    private static bool StartsPhp(ReadOnlySpan<char> text, out int length)
    {
        length = text.StartsWith("<?php", StringComparison.OrdinalIgnoreCase) && (text.Length == 5 || !IsNamePart(text[5])) ? 5 : text.StartsWith("<?=") ? 3 : 0;
        return length > 0;
    }

    private static int StartPhp(int start, int length, ref State state, TokenList? tokens)
    {
        tokens?.Add(start, start + length, TokenKind.Directive);
        state = state with { Mode = Mode.Php, Return = state.Mode, Inner = 0 };
        return start + length;
    }

    private int ScanPhp(ReadOnlySpan<char> line, int start, ref State state, TokenList? tokens)
    {
        int offset = tokens?.Offset ?? 0;
        if (tokens is not null) tokens.Offset = offset + start;
        state.Inner = php!.Scan(line[start..], state.Inner, tokens, out int stop);
        if (tokens is not null) tokens.Offset = offset;
        stop += start;
        if (stop >= line.Length) return line.Length;

        tokens?.Add(stop, stop + 2, TokenKind.Directive);
        state = state with { Mode = state.Return == Mode.Text && state.Element != Element.Other ? Mode.Inner : state.Return, Return = Mode.Text, Inner = 0 };
        return stop + 2;
    }
}
