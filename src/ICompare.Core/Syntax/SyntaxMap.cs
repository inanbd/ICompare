using ICompare.Core.Diff;
using ICompare.Core.Text;

namespace ICompare.Core.Syntax;

/// <summary>
/// Knows what every line of a document starts with, for example that it is in the middle of a comment. Only some
/// lines are remembered, and the ones after them are looked at when they are needed. That makes files of any size
/// possible. A map belongs to one version of a document and never changes; edits make a new one.
/// </summary>
public sealed class SyntaxMap
{
    /// <summary>The number of lines between two that are remembered.</summary>
    private const int Step = 64;

    private const int MaxCachedParts = 64;
    private const int BatchSize = 1024;

    private readonly int[] _lines; // In ascending order, starting with 0.
    private readonly int[] _states; // What the line at the same index starts with.
    private readonly Dictionary<int, SyntaxToken[][]> _cache = [];
    private readonly TokenList _tokens = new();

    private SyntaxMap(TextDocument document, Language language, int[] lines, int[] states, bool isComplete) =>
        (Document, Language, _lines, _states, IsComplete) = (document, language, lines, states, isComplete);

    public TextDocument Document { get; }

    public Language Language { get; }

    /// <summary>False if some lines are only guessed to start as usual.</summary>
    public bool IsComplete { get; }

    /// <summary>Reads the whole document.</summary>
    /// <exception cref="IOException">The file cannot be read.</exception>
    public static SyntaxMap Create(TextDocument document, Language language, CancellationToken cancellationToken = default)
    {
        if (!language.HasState) return Guess(document, language);

        // A part of a file mostly starts as usual. So all of them are read at the same time, and the few that turn
        // out to start differently are read again.
        var chunks = LineChunk.Split(document);
        var found = new (List<int> Lines, List<int> States, int End)[chunks.Count];
        Parallelism.ForEach(
            Enumerable.Range(0, chunks.Count),
            cancellationToken,
            () => new Scanner(document, language),
            (index, scanner) => found[index] = scanner.Scan(chunks[index], 0, null, cancellationToken),
            scanner => scanner.Dispose());

        using var last = new Scanner(document, language);
        var lines = new List<int>();
        var states = new List<int>();
        int state = 0;
        for (int i = 0; i < chunks.Count; i++)
        {
            var part = state == 0 ? found[i] : last.Scan(chunks[i], state, found[i], cancellationToken);
            lines.AddRange(part.Lines);
            states.AddRange(part.States);
            state = part.End;
        }

        return new SyntaxMap(document, language, [.. lines], [.. states], true);
    }

    /// <summary>Returns a map at once, in which every line starts as usual.</summary>
    public static SyntaxMap Guess(TextDocument document, Language language)
    {
        int count = (document.LineCount + Step - 1) / Step;
        return new SyntaxMap(document, language, [.. Enumerable.Range(0, count).Select(i => i * Step)], new int[count], !language.HasState);
    }

    /// <summary>Makes the map for an edited document. That is fast, because most edits only concern a few lines.</summary>
    /// <param name="maxLines">After so many lines, everything else is guessed to start like before.</param>
    /// <exception cref="IOException">The file cannot be read.</exception>
    public SyntaxMap Update(TextDocument document, int maxLines = int.MaxValue, CancellationToken cancellationToken = default)
    {
        if (ReferenceEquals(document, Document)) return this;
        if (!Language.HasState) return Guess(document, Language);
        var (prefix, suffix) = FindSameLines(Document, document);
        int shift = document.LineCount - Document.LineCount;

        // Go back to the last remembered line before the edit, whose state is still right.
        int first = Array.BinarySearch(_lines, prefix);
        if (first < 0) first = ~first - 1;
        var lines = new List<int>(_lines.Length + 16);
        var states = new List<int>(_lines.Length + 16);
        lines.AddRange(_lines.AsSpan(0, first));
        states.AddRange(_states.AsSpan(0, first));

        int state = _states[first], old = first + 1, line = _lines[first], sameStart = document.LineCount - suffix;
        while (old < _lines.Length && _lines[old] + shift < sameStart) old++;
        for (int next = line; line < document.LineCount; line++)
        {
            // Where the old text goes on in the same way, everything after it is known.
            if (line >= sameStart && old < _lines.Length && _lines[old] + shift == line)
            {
                if (_states[old] == state) return Finish(IsComplete);
                old++;
            }

            if (line - _lines[first] >= maxLines)
            {
                // Up to the old text, only the current state is known.
                for (; line < sameStart; line += Step) Add(line);
                while (old < _lines.Length && _lines[old] + shift < line) old++;
                if (old == _lines.Length || _lines[old] + shift > line) Add(Math.Min(line, document.LineCount - 1));
                return Finish(false);
            }

            if (line == next)
            {
                Add(line);
                next += Step;
            }

            if ((line & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            state = Scan(document, Language, line, state, null);
        }

        return new SyntaxMap(document, Language, [.. lines], [.. states], true);

        void Add(int number)
        {
            if (lines.Count > 0 && lines[^1] >= number) return;
            lines.Add(number);
            states.Add(state);
        }

        SyntaxMap Finish(bool isComplete)
        {
            for (; old < _lines.Length; old++)
            {
                if (lines.Count > 0 && lines[^1] >= _lines[old] + shift) continue;
                lines.Add(_lines[old] + shift);
                states.Add(_states[old]);
            }

            return new SyntaxMap(document, Language, [.. lines], [.. states], isComplete);
        }
    }

    /// <summary>What is in a line. Lines next to each other should be asked for one after the other. Not for several threads at once.</summary>
    /// <exception cref="IOException">The file cannot be read.</exception>
    public IReadOnlyList<SyntaxToken> GetTokens(int line)
    {
        int part = Array.BinarySearch(_lines, line);
        if (part < 0) part = ~part - 1;
        if (!_cache.TryGetValue(part, out var tokens))
        {
            if (_cache.Count >= MaxCachedParts) _cache.Clear();
            int first = _lines[part], end = part + 1 < _lines.Length ? _lines[part + 1] : Document.LineCount, state = _states[part];
            tokens = new SyntaxToken[end - first][];
            for (int i = 0; i < tokens.Length; i++)
            {
                state = Scan(Document, Language, first + i, state, _tokens);
                tokens[i] = _tokens.Take();
            }

            _cache[part] = tokens;
        }

        return tokens[line - _lines[part]];
    }

    /// <summary>The last remembered line at or before another one.</summary>
    internal (int Line, int State) FindRemembered(int line)
    {
        int part = Array.BinarySearch(_lines, line);
        if (part < 0) part = ~part - 1;
        return (_lines[part], _states[part]);
    }

    /// <summary>What each line starts with, for tests.</summary>
    internal IEnumerable<int> GetStates()
    {
        int state = 0;
        for (int line = 0, part = 0; line < Document.LineCount; line++)
        {
            if (part < _lines.Length && _lines[part] == line) state = _states[part++];
            yield return state;
            state = Scan(Document, Language, line, state, null);
        }
    }

    /// <param name="tokens">Gets what is in the line. Null if only the state of the next line is needed.</param>
    internal static int Scan(TextDocument document, Language language, int line, int state, TokenList? tokens)
    {
        int next = language.Scan(document.GetLineText(line, DisplayRows.MaxLineBytes), state, tokens);

        // The end of a very long line is not looked at. Most likely, the lines around it are alike.
        return document.GetLineLength(line) > DisplayRows.MaxLineBytes ? state : next;
    }

    /// <summary>Counts the lines at the start and at the end that two versions of a document have in common.</summary>
    private static (int Prefix, int Suffix) FindSameLines(TextDocument first, TextDocument second)
    {
        int max = Math.Min(first.LineCount, second.LineCount), prefix = 0, suffix = 0;
        var (left, right) = (first.Pieces, second.Pieces);
        for (int i = 0; i < Math.Min(left.Length, right.Length); i++)
        {
            if (!ReferenceEquals(left[i].Source, right[i].Source) || left[i].FirstLine != right[i].FirstLine) break;
            prefix += Math.Min(left[i].Count, right[i].Count);
            if (left[i].Count != right[i].Count) break;
        }

        for (int i = 1; i <= Math.Min(left.Length, right.Length); i++)
        {
            if (!ReferenceEquals(left[^i].Source, right[^i].Source) || left[^i].FirstLine + left[^i].Count != right[^i].FirstLine + right[^i].Count) break;
            suffix += Math.Min(left[^i].Count, right[^i].Count);
            if (left[^i].Count != right[^i].Count) break;
        }

        return (prefix, Math.Min(suffix, max - prefix));
    }

    /// <summary>One worker that goes through whole parts of a document.</summary>
    private sealed class Scanner(TextDocument document, Language language) : IDisposable
    {
        private readonly LineReaders _readers = new(CompareOptions.Default);
        private readonly LineBounds[] _bounds = new LineBounds[BatchSize];

        public TextDocument Document => document;

        /// <param name="guess">What was found with another state. As soon as it fits, the rest is taken from there.</param>
        public (List<int> Lines, List<int> States, int End) Scan(
            LineChunk chunk, int state, (List<int> Lines, List<int> States, int End)? guess, CancellationToken cancellationToken)
        {
            var lines = new List<int>(chunk.Count / Step + 1);
            var states = new List<int>(chunk.Count / Step + 1);
            var reader = _readers.Get(chunk.Piece.Source, chunk.FirstLine, chunk.Count);
            for (int start = 0; start < chunk.Count; start += BatchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var bounds = _bounds.AsSpan(0, Math.Min(BatchSize, chunk.Count - start));
                chunk.Piece.Source.Lines.GetBounds(chunk.FirstLine + start, bounds);
                for (int i = 0; i < bounds.Length; i++)
                {
                    if ((start + i) % Step == 0)
                    {
                        if (guess is { } known && known.States[lines.Count] == state)
                        {
                            lines.AddRange(known.Lines.Skip(lines.Count));
                            states.AddRange(known.States.Skip(states.Count));
                            return (lines, states, known.End);
                        }

                        lines.Add(chunk.DocumentLine + start + i);
                        states.Add(state);
                    }

                    if (bounds[i].Length <= DisplayRows.MaxLineBytes) state = language.Scan(reader.GetChars(bounds[i]), state, null);
                }
            }

            return (lines, states, state);
        }

        public void Dispose() => _readers.Dispose();
    }
}

/// <summary>
/// Looks at single lines of a map, best in ascending order. It keeps almost nothing, and there can be one for every
/// thread.
/// </summary>
internal sealed class SyntaxReader(SyntaxMap map)
{
    private readonly TokenList _tokens = new();
    private int _line = -1;
    private int _state;

    /// <summary>What a line starts with. For the line after the last one, what the document ends with.</summary>
    /// <exception cref="IOException">The file cannot be read.</exception>
    public int GetState(int line)
    {
        var (first, state) = map.FindRemembered(line);
        if (_line < first || _line > line) (_line, _state) = (first, state);
        for (; _line < line; _line++) _state = SyntaxMap.Scan(map.Document, map.Language, _line, _state, null);
        return _state;
    }

    /// <summary>What is in a line.</summary>
    /// <exception cref="IOException">The file cannot be read.</exception>
    public SyntaxToken[] GetTokens(int line)
    {
        _state = SyntaxMap.Scan(map.Document, map.Language, line, GetState(line), _tokens);
        _line = line + 1;
        return _tokens.Take();
    }
}
