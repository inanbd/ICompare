using System.Text.RegularExpressions;
using ICompare.Core.Diff;
using ICompare.Core.Text;

namespace ICompare.Core.Editing;

/// <summary>What to look for.</summary>
public sealed record SearchQuery(string Text, bool MatchCase = false, bool WholeWord = false, bool IsRegex = false)
{
    /// <exception cref="ArgumentException">The regular expression is not valid.</exception>
    internal Regex CreateRegex()
    {
        string pattern = IsRegex ? Text : Regex.Escape(Text);
        if (WholeWord) pattern = $@"(?<!\w)(?:{pattern})(?!\w)";
        var options = RegexOptions.CultureInvariant | (MatchCase ? RegexOptions.None : RegexOptions.IgnoreCase);

        // The timeout applies to a single line. It stops expressions that would take practically forever.
        return new Regex(pattern, options, TimeSpan.FromSeconds(2));
    }
}

public readonly record struct TextMatch(int Line, int Start, int Length);

/// <summary>Every match in one version of a document, in order.</summary>
public sealed class SearchResult
{
    internal SearchResult(TextDocument document, List<TextMatch> matches, bool isComplete)
    {
        Document = document;
        Matches = matches;
        IsComplete = isComplete;
    }

    /// <summary>The searched document. The matches do not apply to edited versions of it.</summary>
    public TextDocument Document { get; }

    public IReadOnlyList<TextMatch> Matches { get; }

    /// <summary>False if there were too many matches to list them all.</summary>
    public bool IsComplete { get; }

    /// <summary>Index of the first match that starts at or after a position. Equals the number of matches if there is none.</summary>
    public int FindIndex(TextPosition position)
    {
        int low = 0, high = Matches.Count;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if (new TextPosition(Matches[middle].Line, Matches[middle].Start) < position) low = middle + 1;
            else high = middle;
        }

        return low;
    }

    public IEnumerable<TextMatch> GetMatches(int line)
    {
        for (int i = FindIndex(new TextPosition(line, 0)); i < Matches.Count && Matches[i].Line == line; i++) yield return Matches[i];
    }
}

/// <summary>Finds text in documents of any size.</summary>
public static class TextSearch
{
    internal const int MaxMatches = 1_000_000;
    private const int BatchSize = 1024;
    private const int ChunksPerRound = 64;

    /// <summary>Finds all matches. Of very long lines only the part that is shown is searched.</summary>
    /// <exception cref="ArgumentException">The regular expression is not valid.</exception>
    /// <exception cref="RegexMatchTimeoutException">The regular expression is too slow.</exception>
    public static Task<SearchResult> FindAllAsync(TextDocument document, SearchQuery query, CancellationToken cancellationToken = default) =>
        Task.Run(() => FindAll(document, query, cancellationToken), cancellationToken);

    internal static SearchResult FindAll(
        TextDocument document, SearchQuery query, CancellationToken cancellationToken, int maxMatches = MaxMatches)
    {
        var matches = new List<TextMatch>();
        if (query.Text.Length == 0) return new SearchResult(document, matches, true);

        var regex = query.CreateRegex();
        foreach (var round in LineChunk.Split(document).Chunk(ChunksPerRound))
        {
            var found = new List<TextMatch>[round.Length];
            Parallelism.ForEach(
                Enumerable.Range(0, round.Length),
                cancellationToken,
                () => (Readers: new LineReaders(CompareOptions.Default), Bounds: new LineBounds[BatchSize]),
                (index, worker) => found[index] = Search(regex, round[index], worker.Readers, worker.Bounds, maxMatches, cancellationToken),
                worker => worker.Readers.Dispose());

            foreach (var part in found) matches.AddRange(part);
            if (matches.Count >= maxMatches)
            {
                matches.RemoveRange(maxMatches, matches.Count - maxMatches);
                return new SearchResult(document, matches, false);
            }
        }

        return new SearchResult(document, matches, true);
    }

    private static List<TextMatch> Search(
        Regex regex, LineChunk chunk, LineReaders readers, LineBounds[] buffer, int maxMatches, CancellationToken cancellationToken)
    {
        var matches = new List<TextMatch>();
        var reader = readers.Get(chunk.Piece.Source, chunk.FirstLine, chunk.Count);
        for (int start = 0; start < chunk.Count && matches.Count < maxMatches; start += BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bounds = buffer.AsSpan(0, Math.Min(BatchSize, chunk.Count - start));
            chunk.Piece.Source.Lines.GetBounds(chunk.FirstLine + start, bounds);
            for (int i = 0; i < bounds.Length; i++)
            {
                var line = bounds[i];
                if (line.Length > DisplayRows.MaxLineBytes) line = line with { End = line.Start + DisplayRows.MaxLineBytes };
                foreach (var match in regex.EnumerateMatches(reader.GetChars(line)))
                {
                    if (match.Length > 0) matches.Add(new TextMatch(chunk.DocumentLine + start + i, match.Index, match.Length));
                }
            }
        }

        return matches;
    }
}
