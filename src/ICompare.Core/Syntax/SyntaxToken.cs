namespace ICompare.Core.Syntax;

/// <summary>What a part of a line is, as far as it has a colour of its own.</summary>
public enum TokenKind : byte
{
    Comment,
    Keyword,
    Text,
    Number,

    /// <summary>What gives something its name: tags, keys, sections, headings and selectors.</summary>
    Name,

    /// <summary>What belongs to such a name: attributes, style properties and variables.</summary>
    Attribute,

    /// <summary>Instructions for a compiler or another tool, such as "#if" and "@Override".</summary>
    Directive,
}

/// <summary>A part of a line that has a colour. Everything else is plain.</summary>
public readonly record struct SyntaxToken(int Start, int Length, TokenKind Kind)
{
    public int End => Start + Length;
}

/// <summary>Collects the tokens of one line.</summary>
public sealed class TokenList
{
    private readonly List<SyntaxToken> _tokens = [];

    /// <summary>Where the text that is being scanned starts in the line, for languages inside of others.</summary>
    internal int Offset { get; set; }

    internal void Add(int start, int end, TokenKind kind)
    {
        if (end <= start) return;
        (start, end) = (start + Offset, end + Offset);
        if (_tokens.Count > 0 && _tokens[^1] is var last && last.End == start && last.Kind == kind) _tokens[^1] = last with { Length = end - last.Start };
        else _tokens.Add(new SyntaxToken(start, end - start, kind));
    }

    /// <summary>Returns the tokens so far, and starts with the next line.</summary>
    internal SyntaxToken[] Take()
    {
        SyntaxToken[] tokens = _tokens.Count == 0 ? [] : [.. _tokens];
        _tokens.Clear();
        return tokens;
    }
}
