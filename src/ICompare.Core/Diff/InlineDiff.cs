namespace ICompare.Core.Diff;

/// <summary>A range of characters within a line.</summary>
public readonly record struct TextSpan(int Start, int Length)
{
    public int End => Start + Length;
}

/// <summary>Finds which characters differ between two versions of a line.</summary>
public static class InlineDiff
{
    private const int MaxLength = 20_000;
    private const double MinimumCommon = 0.25;

    public static (IReadOnlyList<TextSpan> Left, IReadOnlyList<TextSpan> Right) Compare(
        string left, string right, CompareOptions options)
    {
        if (left.Length > MaxLength || right.Length > MaxLength) return CompareEnds(left, right, 0, left.Length, 0, right.Length);

        var identifiers = new Dictionary<string, ulong>(options.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var leftTokens = Tokenize(left, options, identifiers);
        var rightTokens = Tokenize(right, options, identifiers);
        var (leftChanged, rightChanged) = MyersDiff.Diff(
            leftTokens.Select(token => token.Id).ToArray(), rightTokens.Select(token => token.Id).ToArray(), default);

        // When almost nothing matches, scattered highlights are harder to read than a fully marked line.
        int common = leftTokens.Where((token, i) => !leftChanged[i] && !IsSpace(left, token.Span)).Sum(token => token.Span.Length);
        int longest = Math.Max(left.AsSpan().Trim().Length, right.AsSpan().Trim().Length);
        if (common < longest * MinimumCommon) return (Whole(left), Whole(right));

        var leftSpans = new List<TextSpan>();
        var rightSpans = new List<TextSpan>();
        for (int l = 0, r = 0; l < leftTokens.Count || r < rightTokens.Count;)
        {
            int leftEnd = l, rightEnd = r;
            while (leftEnd < leftTokens.Count && leftChanged[leftEnd]) leftEnd++;
            while (rightEnd < rightTokens.Count && rightChanged[rightEnd]) rightEnd++;
            if (leftEnd == l && rightEnd == r)
            {
                l++;
                r++;
                continue;
            }

            var (leftPart, rightPart) = CompareEnds(left, right,
                l < leftEnd ? leftTokens[l].Span.Start : 0, l < leftEnd ? leftTokens[leftEnd - 1].Span.End : 0,
                r < rightEnd ? rightTokens[r].Span.Start : 0, r < rightEnd ? rightTokens[rightEnd - 1].Span.End : 0);
            leftSpans.AddRange(leftPart);
            rightSpans.AddRange(rightPart);
            (l, r) = (leftEnd, rightEnd);
        }

        return (leftSpans, rightSpans);
    }

    /// <summary>Strips the characters that both ranges start and end with.</summary>
    private static (IReadOnlyList<TextSpan>, IReadOnlyList<TextSpan>) CompareEnds(
        string left, string right, int leftStart, int leftEnd, int rightStart, int rightEnd)
    {
        while (leftStart < leftEnd && rightStart < rightEnd && left[leftStart] == right[rightStart])
        {
            leftStart++;
            rightStart++;
        }

        while (leftStart < leftEnd && rightStart < rightEnd && left[leftEnd - 1] == right[rightEnd - 1])
        {
            leftEnd--;
            rightEnd--;
        }

        return (Widen(left, leftStart, leftEnd), Widen(right, rightStart, rightEnd));
    }

    /// <summary>Makes a span that does not cut a surrogate pair in half.</summary>
    private static TextSpan[] Widen(string text, int start, int end)
    {
        if (start == end) return [];
        if (start > 0 && char.IsSurrogatePair(text[start - 1], text[start])) start--;
        if (end < text.Length && char.IsSurrogatePair(text[end - 1], text[end])) end++;
        return [new TextSpan(start, end - start)];
    }

    private static TextSpan[] Whole(string text) => text.Length == 0 ? [] : [new TextSpan(0, text.Length)];

    private static bool IsSpace(string text, TextSpan span) => char.IsWhiteSpace(text[span.Start]);

    private static List<(ulong Id, TextSpan Span)> Tokenize(string text, CompareOptions options, Dictionary<string, ulong> identifiers)
    {
        var tokens = new List<(ulong, TextSpan)>();
        int significantEnd = options.Whitespace == WhitespaceMode.Exact ? text.Length : text.AsSpan().TrimEnd().Length;
        for (int start = 0; start < significantEnd;)
        {
            int end = start + 1;
            if (char.IsWhiteSpace(text[start]))
            {
                while (end < significantEnd && char.IsWhiteSpace(text[end])) end++;
                if (options.Whitespace != WhitespaceMode.IgnoreAll)
                {
                    Add(start, end, options.Whitespace == WhitespaceMode.IgnoreAmount ? " " : text[start..end]);
                }
            }
            else
            {
                // With all whitespace ignored, "a b" must equal "ab", so words cannot be compared as a unit.
                if (options.Whitespace != WhitespaceMode.IgnoreAll && IsWordCharacter(text[start]))
                {
                    while (end < significantEnd && IsWordCharacter(text[end])) end++;
                }
                else if (end < significantEnd && char.IsSurrogatePair(text[start], text[end]))
                {
                    end++;
                }

                Add(start, end, text[start..end]);
            }

            start = end;
        }

        return tokens;

        void Add(int start, int end, string value)
        {
            if (!identifiers.TryGetValue(value, out ulong id)) identifiers[value] = id = (ulong)identifiers.Count;
            tokens.Add((id, new TextSpan(start, end - start)));
        }

        // Ideographs carry meaning one by one, so they are not joined into words.
        static bool IsWordCharacter(char c) => (char.IsLetterOrDigit(c) && c < 0x2E80) || c == '_';
    }
}
