using System.Text;
using System.Text.RegularExpressions;
using ICompare.Core.Syntax;
using ICompare.Core.Text;

namespace ICompare.Core.Diff;

/// <summary>
/// Tells which differences between two documents count. A difference does not if both sides are the same without
/// comments, blank lines and what else the user does not care about. Not for several threads at once.
/// </summary>
internal sealed class ImportanceFilter
{
    private const int HunksPerTask = 512;

    /// <summary>After an edit, so many lines are looked at at once.</summary>
    private const int MaxLinesAtOnce = 4000;

    private readonly CompareOptions _options;
    private readonly UnimportantText _unimportant;
    private readonly LineNormalizer _normalizer;
    private readonly List<Regex> _patterns;
    private readonly Side _left;
    private readonly Side _right;
    private (DiffHunk Hunk, bool HasSameStates)? _known;

    private ImportanceFilter(CompareOptions options, Side left, Side right)
    {
        _options = options;
        _unimportant = options.Unimportant!;
        _normalizer = new LineNormalizer(options);
        _patterns = [.. _unimportant.CreatePatterns(options.IgnoreCase)];
        (_left, _right) = (left, right);
    }

    /// <summary>False if some lines are only guessed not to be in a comment.</summary>
    public bool IsComplete => _left.Map?.IsComplete != false && _right.Map?.IsComplete != false;

    /// <param name="previous">The one for an earlier version of the documents, which saves time.</param>
    /// <exception cref="IOException">A file cannot be read.</exception>
    public static ImportanceFilter Create(
        TextDocument left, TextDocument right, CompareOptions options, (Language? Left, Language? Right) languages, ImportanceFilter? previous,
        CancellationToken cancellationToken)
    {
        bool withComments = options.Unimportant!.Comments;
        return new ImportanceFilter(options, CreateSide(left, languages.Left, previous?._left.Complete), CreateSide(right, languages.Right, previous?._right.Complete));

        Side CreateSide(TextDocument document, Language? language, SyntaxMap? known)
        {
            if (!withComments || language is null) return new Side(document, null, null);
            var map = known?.Update(document, cancellationToken: cancellationToken) ?? SyntaxMap.Create(document, language, cancellationToken);
            return new Side(document, map, map);
        }
    }

    /// <summary>One that another thread can use at the same time.</summary>
    public ImportanceFilter Copy() => new(_options, _left.Copy(), _right.Copy());

    /// <summary>The same for edited documents, at once. Lines far away from the edit may be guessed.</summary>
    /// <exception cref="IOException">A file cannot be read.</exception>
    public ImportanceFilter Update(TextDocument left, TextDocument right)
    {
        if (ReferenceEquals(left, _left.Document) && ReferenceEquals(right, _right.Document)) return this;
        return new ImportanceFilter(_options, UpdateSide(_left, left), UpdateSide(_right, right));

        static Side UpdateSide(Side side, TextDocument document)
        {
            var map = side.Complete?.Update(document, MaxLinesAtOnce);
            return new Side(document, map, map?.IsComplete == true ? map : side.Complete);
        }
    }

    /// <summary>Finds out for each difference whether it counts.</summary>
    /// <exception cref="IOException">A file cannot be read.</exception>
    public TextDiff Classify(TextDiff diff, CancellationToken cancellationToken)
    {
        if (diff.Hunks.IsEmpty) return diff;
        var flags = new bool[diff.Hunks.Length];
        Parallelism.ForEach(
            Enumerable.Range(0, (flags.Length + HunksPerTask - 1) / HunksPerTask),
            cancellationToken,
            () => new ImportanceFilter(_options, _left.Copy(), _right.Copy()),
            (task, filter) =>
            {
                for (int i = task * HunksPerTask; i < Math.Min(flags.Length, (task + 1) * HunksPerTask); i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    flags[i] = filter.IsUnimportant(diff.Hunks[i], cancellationToken);
                }
            },
            _ => { });
        return diff.WithImportance(flags);
    }

    /// <summary>True if nothing in a difference counts.</summary>
    public bool IsUnimportant(in DiffHunk hunk, CancellationToken cancellationToken = default)
    {
        int left = hunk.LeftStart, right = hunk.RightStart;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? leftText = GetNext(_left, ref left, hunk.LeftEnd, cancellationToken), rightText = GetNext(_right, ref right, hunk.RightEnd, cancellationToken);
            if (leftText != rightText) return false;
            if (leftText is null) return HasSameStates(hunk);
        }
    }

    /// <summary>True if nothing counts in a row of a difference that counts.</summary>
    public bool IsUnimportant(in DiffRow row, in DiffHunk hunk)
    {
        if (hunk.IsUnimportant) return true;
        if (!HasSameStates(hunk)) return false;
        return row.Kind switch
        {
            RowKind.Changed => GetText(_left, row.LeftLine) == GetText(_right, row.RightLine),
            RowKind.LeftOnly => GetText(_left, row.LeftLine) is null,
            RowKind.RightOnly => GetText(_right, row.RightLine) is null,
            _ => false,
        };
    }

    /// <summary>Which characters of a line do not count, in ascending order.</summary>
    public IReadOnlyList<TextSpan> FindUnimportant(CompareSide side, int line, string text, in DiffHunk hunk) =>
        HasSameStates(hunk) ? FindSpans(side == CompareSide.Left ? _left : _right, line, text) : [];

    /// <summary>
    /// True if both sides are in the same comment or in none, before and after a difference. Otherwise it changes
    /// what the lines around it mean, as when a part of the code becomes a comment.
    /// </summary>
    private bool HasSameStates(in DiffHunk hunk)
    {
        if (_known is { } known && known.Hunk == hunk) return known.HasSameStates;
        bool isSame = IsSame(hunk.LeftStart, hunk.RightStart) && IsSame(hunk.LeftEnd, hunk.RightEnd);
        _known = (hunk, isSame);
        return isSame;

        bool IsSame(int leftLine, int rightLine)
        {
            if (_left.Reader is null || _right.Reader is null) return true;
            int left = _left.Reader.GetState(leftLine), right = _right.Reader.GetState(rightLine);
            return left == right && (left == 0 || _left.Map!.Language == _right.Map!.Language);
        }
    }

    /// <summary>What counts in the next line that has something like that, or null if there is no more line.</summary>
    private string? GetNext(Side side, ref int line, int end, CancellationToken cancellationToken)
    {
        while (line < end)
        {
            if ((line & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (GetText(side, line++) is { } text) return text;
        }

        return null;
    }

    /// <summary>What counts in a line, or null if nothing does.</summary>
    private string? GetText(Side side, int line)
    {
        // Two that are too long to look into are never the same.
        if (side.Document.GetLineLength(line) > DisplayRows.MaxLineBytes) return side == _left ? "\0left" : "\0right";

        string text = side.Document.GetLineText(line);
        if (string.IsNullOrWhiteSpace(text))
        {
            if (_unimportant.BlankLines || IsInComment(side, line)) return null;
        }
        else if (FindSpans(side, line, text) is { Count: > 0 } spans)
        {
            var kept = new StringBuilder(text.Length);
            int position = 0;
            foreach (var span in spans)
            {
                kept.Append(text, position, span.Start - position);
                position = span.End;
            }

            text = kept.Append(text, position, text.Length - position).ToString();
            if (string.IsNullOrWhiteSpace(text)) return null;
        }

        _normalizer.Reset();
        _normalizer.Append(text);
        string result = _normalizer.Committed.ToString();
        return _options.IgnoreLineEndings ? result : result + (char)side.Document.GetEnding(line);
    }

    private List<TextSpan> FindSpans(Side side, int line, string text)
    {
        var spans = new List<TextSpan>();
        foreach (var token in side.Reader?.GetTokens(line) ?? [])
        {
            if (token.Kind != TokenKind.Comment) continue;

            // The space around a comment is there only because of it.
            int start = token.Start, end = Math.Min(token.End, text.Length);
            while (end < text.Length && char.IsWhiteSpace(text[end])) end++;
            while (end == text.Length && start > 0 && char.IsWhiteSpace(text[start - 1])) start--;
            spans.Add(new TextSpan(start, end - start));
        }

        for (int i = 0; i < _patterns.Count; i++)
        {
            try
            {
                foreach (var match in _patterns[i].EnumerateMatches(text))
                {
                    if (match.Length > 0) spans.Add(new TextSpan(match.Index, match.Length));
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // It would take forever. Without it, more differences count.
                _patterns.RemoveAt(i--);
            }
        }

        return Join(spans);
    }

    /// <summary>Sorts spans and joins those that overlap.</summary>
    private static List<TextSpan> Join(List<TextSpan> spans)
    {
        if (spans.Count < 2) return spans;
        spans.Sort((first, second) => first.Start.CompareTo(second.Start));
        var joined = new List<TextSpan> { spans[0] };
        foreach (var span in spans)
        {
            var last = joined[^1];
            if (span.Start > last.End) joined.Add(span);
            else if (span.End > last.End) joined[^1] = new TextSpan(last.Start, span.End - last.Start);
        }

        return joined;
    }

    /// <summary>True for a blank line in the middle of a comment.</summary>
    private static bool IsInComment(Side side, int line)
    {
        if (side.Reader?.GetState(line) is not (> 0 and int state)) return false;
        var tokens = new TokenList();
        side.Map!.Language.Scan("x", state, tokens);
        return tokens.Take() is [{ Kind: TokenKind.Comment }];
    }

    /// <summary>One of the documents.</summary>
    /// <param name="map">Finds the comments. Null if there cannot be any.</param>
    /// <param name="complete">The last map without guesses, perhaps for an earlier version of the document.</param>
    private sealed class Side(TextDocument document, SyntaxMap? map, SyntaxMap? complete)
    {
        public TextDocument Document => document;

        public SyntaxMap? Map => map;

        public SyntaxMap? Complete => complete;

        public SyntaxReader? Reader { get; } = map is null ? null : new SyntaxReader(map);

        /// <summary>The same for another thread.</summary>
        public Side Copy() => new(document, map, complete);
    }
}
