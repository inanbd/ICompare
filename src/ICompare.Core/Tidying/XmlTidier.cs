using System.Text;

namespace ICompare.Core.Tidying;

/// <summary>
/// Writes every element of an XML file in a line of its own. One with text in it stays in a single line, because there a
/// line break could mean something. The file must be free of mistakes.
/// </summary>
internal sealed class XmlTidier(string text, TidyWriter writer, bool sortsNames, CancellationToken cancellationToken)
{
    /// <summary>What is in each element, in the order in which they start.</summary>
    private readonly List<Contents> _contents = [];

    private enum TokenKind
    {
        Text,
        Start,

        /// <summary>An element without an end, such as "&lt;a/>".</summary>
        Single,
        End,
        Comment,
        Data,

        /// <summary>Something like "&lt;?xml … ?>".</summary>
        Instruction,
        DocType,
    }

    [Flags]
    private enum Contents : byte
    {
        Nothing = 0,
        Items = 1,
        Text = 2,

        /// <summary>Only a space, which is the text then.</summary>
        Space = 4,
    }

    private readonly record struct Token(TokenKind Kind, int Start, int End);

    public void Run()
    {
        FindContents();
        Write();
    }

    private IEnumerable<Token> ReadTokens()
    {
        int position = 0;
        for (int count = 0; position < text.Length; count++)
        {
            if (count % 1024 == 0) cancellationToken.ThrowIfCancellationRequested();
            int start = position;
            if (text[start] != '<')
            {
                position = text.IndexOf('<', start) is >= 0 and var next ? next : text.Length;
                yield return new Token(TokenKind.Text, start, position);
                continue;
            }

            var kind = IsAt("<!--") ? TokenKind.Comment
                : IsAt("<![CDATA[") ? TokenKind.Data
                : IsAt("<?") ? TokenKind.Instruction
                : IsAt("<!") ? TokenKind.DocType
                : IsAt("</") ? TokenKind.End
                : TokenKind.Start;
            position = kind switch
            {
                TokenKind.Comment => FindEnd("-->", 4),
                TokenKind.Data => FindEnd("]]>", 9),
                TokenKind.Instruction => FindEnd("?>", 2),
                TokenKind.DocType => FindDocTypeEnd(start),
                TokenKind.End => FindEnd(">", 2),
                _ => FindTagEnd(start),
            };
            if (kind == TokenKind.Start && text[position - 1] == '>' && text[position - 2] == '/') kind = TokenKind.Single;
            yield return new Token(kind, start, position);

            bool IsAt(string sign) => string.CompareOrdinal(text, start, sign, 0, sign.Length) == 0;

            int FindEnd(string sign, int length) =>
                start + length <= text.Length && text.IndexOf(sign, start + length, StringComparison.Ordinal) is >= 0 and var end ? end + sign.Length : text.Length;
        }
    }

    private int FindTagEnd(int start)
    {
        for (int i = start; i < text.Length; i++)
        {
            i = text.AsSpan(i).IndexOfAny('>', '"', '\'') is >= 0 and var next ? i + next : text.Length;
            if (i == text.Length || text[i] == '>') return Math.Min(i + 1, text.Length);
            i = text.IndexOf(text[i], i + 1) is >= 0 and var quote ? quote : text.Length;
        }

        return text.Length;
    }

    private int FindDocTypeEnd(int start)
    {
        // The square brackets contain definitions, which end with ">" too.
        bool isInBrackets = false;
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            if (c is '"' or '\'') i = text.IndexOf(c, i + 1) is >= 0 and var quote ? quote : text.Length;
            else if (c == '[') isInBrackets = true;
            else if (c == ']') isInBrackets = false;
            else if (c == '<' && string.CompareOrdinal(text, i, "<!--", 0, 4) == 0) i = text.IndexOf("-->", i + 4, StringComparison.Ordinal) is >= 0 and var comment ? comment + 2 : text.Length;
            else if (c == '>' && !isInBrackets) return i + 1;
        }

        return text.Length;
    }

    private void FindContents()
    {
        var open = new Stack<int>();
        foreach (var token in ReadTokens())
        {
            var found = token.Kind switch
            {
                TokenKind.Data => Contents.Text,
                TokenKind.Text => text.AsSpan(token.Start, token.End - token.Start) is var part && !MarkupText.IsBlank(part) ? Contents.Text
                    : part.Contains('\n') ? Contents.Nothing : Contents.Space,
                TokenKind.End => Contents.Nothing,
                _ => Contents.Items,
            };
            if (token.Kind == TokenKind.End) open.TryPop(out _);
            if (open.TryPeek(out int parent)) _contents[parent] |= found;
            if (token.Kind is not (TokenKind.Start or TokenKind.Single)) continue;
            if (token.Kind == TokenKind.Start) open.Push(_contents.Count);
            _contents.Add(Contents.Nothing);
        }
    }

    /// <summary>How an element is written.</summary>
    private enum Mode
    {
        /// <summary>Its items are in lines of their own.</summary>
        Lines,

        /// <summary>All of it is in one line.</summary>
        Inline,

        /// <summary>It says itself that all spaces count.</summary>
        Exact,
    }

    private void Write()
    {
        var open = new Stack<Mode>();
        int index = 0;
        bool isStart = true, isEmpty = false;
        foreach (var token in ReadTokens())
        {
            var part = text.AsSpan(token.Start, token.End - token.Start);
            var mode = open.Count == 0 ? Mode.Lines : open.Peek();
            switch (token.Kind)
            {
                case TokenKind.Start or TokenKind.Single:
                    if (mode == Mode.Lines) writer.Break();
                    var contents = _contents[index++];
                    string tag = FormatTag(token, out bool? isExact);
                    var inner = isExact ?? mode == Mode.Exact ? Mode.Exact
                        : mode != Mode.Lines || contents.HasFlag(Contents.Text) || contents == Contents.Space ? Mode.Inline
                        : Mode.Lines;

                    // "<a></a>" and "<a/>" are the same.
                    isEmpty = contents == Contents.Nothing || token.Kind == TokenKind.Single;
                    writer.Write(tag, token.Start);
                    writer.Write(isEmpty ? "/>" : ">", token.Start);
                    if (token.Kind == TokenKind.Single) isEmpty = false;
                    else open.Push(inner);
                    if (token.Kind == TokenKind.Start && inner == Mode.Lines && !isEmpty) writer.Indent++;
                    isStart = token.Kind == TokenKind.Start;
                    continue;

                case TokenKind.End:
                    open.TryPop(out _);
                    if (!isEmpty)
                    {
                        if (mode == Mode.Lines)
                        {
                            writer.Indent = Math.Max(0, writer.Indent - 1);
                            writer.Break();
                        }

                        writer.Write($"</{part[2..^1].Trim()}>", token.Start);
                    }

                    (isStart, isEmpty) = (false, false);
                    continue;

                case TokenKind.Text when mode == Mode.Lines || isEmpty:
                    continue;
                case TokenKind.Text when mode == Mode.Exact:
                    writer.WriteRaw(MarkupText.Format(part, SpaceMode.Keep, isHtml: false, isValue: false), token.Start);
                    break;
                case TokenKind.Text:
                    bool isEnd = token.End + 1 < text.Length && text[token.End + 1] == '/';
                    var trimmed = MarkupText.TrimBreaks(part);
                    string formatted = MarkupText.Format(trimmed, SpaceMode.CollapseBreaks, isHtml: false, isValue: false);
                    if (!isStart && Characters.IsSpace(part[0]) && !(formatted.Length > 0 && formatted[0] == ' ')) formatted = " " + formatted;
                    if (!isEnd && Characters.IsSpace(part[^1]) && !(formatted.Length > 0 && formatted[^1] == ' ')) formatted += " ";
                    writer.Write(formatted, token.Start);
                    break;

                case TokenKind.Data:
                    writer.WriteRaw(part, token.Start);
                    break;
                case TokenKind.Instruction when part.StartsWith("<?xml") && Characters.IsSpace(part[5]):
                    writer.Break();
                    writer.Write(FormatTag(new Token(TokenKind.Single, token.Start + 1, token.End), out _), token.Start);
                    writer.Write("?>", token.Start);
                    break;
                case TokenKind.DocType when !part.Contains('['):
                    writer.Break();
                    writer.Write(string.Join(' ', text[token.Start..token.End].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), token.Start);
                    break;
                default:
                    if (mode == Mode.Lines) writer.Break();
                    writer.WriteBlock(part, token.Start);
                    break;
            }

            isStart = false;
        }
    }

    /// <summary>Writes the name and the attributes of an element, without the end of the tag.</summary>
    /// <param name="isExact">What the element says about the spaces in it.</param>
    private string FormatTag(in Token token, out bool? isExact)
    {
        isExact = null;
        int position = token.Start + 1, end = token.End - 1;
        var attributes = new List<(string Name, string Value)>();
        string name = ReadName();
        while (true)
        {
            while (position < end && (Characters.IsSpace(text[position]) || text[position] is '/' or '?')) position++;
            if (position >= end) break;
            string attribute = ReadName();
            while (position < end && text[position] is not ('"' or '\'')) position++;
            if (position >= end) break;
            int close = text.IndexOf(text[position], position + 1);
            var value = text.AsSpan(position + 1, close - position - 1);
            attributes.Add((attribute, MarkupText.Format(MarkupText.TrimBreaks(value), SpaceMode.CollapseBreaks, isHtml: false, isValue: true)));
            if (attribute == "xml:space") isExact = value.SequenceEqual("preserve");
            position = close + 1;
        }


        // Many programs write the namespaces first, wherever they were. The order of "version" and "encoding" is fixed.
        bool isDeclaration = text[token.Start] != '<';
        var sorted = isDeclaration ? attributes.OrderBy(_ => 0) : attributes.OrderBy(attribute => !attribute.Name.StartsWith("xmlns", StringComparison.Ordinal));
        if (sortsNames && !isDeclaration) sorted = sorted.ThenBy(attribute => attribute.Name, StringComparer.Ordinal);
        var result = new StringBuilder(isDeclaration ? "<?" : "<").Append(name);
        foreach (var (attribute, value) in sorted) result.Append(' ').Append(attribute).Append("=\"").Append(value).Append('"');
        return result.ToString();

        string ReadName()
        {
            int start = position;
            while (position < end && !Characters.IsSpace(text[position]) && text[position] is not ('=' or '/' or '>' or '?')) position++;
            if (position == start) position++;
            return text[start..position];
        }
    }
}
