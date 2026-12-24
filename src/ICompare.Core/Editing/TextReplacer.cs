using System.Text;
using System.Text.RegularExpressions;
using ICompare.Core.Diff;
using ICompare.Core.Merge;
using ICompare.Core.Text;

namespace ICompare.Core.Editing;

/// <summary>What replacing all matches did.</summary>
/// <param name="Count">How many matches were replaced.</param>
/// <param name="Skipped">How many matches were left alone, because their lines cannot be edited.</param>
public readonly record struct ReplaceResult(int Count, int Skipped);

/// <summary>A document in which all matches were replaced.</summary>
/// <param name="Lines">The changed lines in order, as their old numbers, and how many lines each of them became.</param>
internal sealed record ReplacedText(TextDocument Document, IReadOnlyList<(int Line, int NewCount)> Lines, ReplaceResult Result);

/// <summary>Puts other text in the place of what a search finds.</summary>
public static class TextReplacer
{
    private const int BatchSize = 1024;

    /// <summary>More than this would not fit into one string.</summary>
    private const long MaxChars = 512 * 1024 * 1024;

    private readonly record struct NewLine(int Line, string[] Texts, LineEnding Ending, int Count);

    /// <summary>What to put in the place of one match.</summary>
    /// <returns>Null if the match is not there any more.</returns>
    /// <exception cref="ArgumentException">The regular expression is not valid.</exception>
    /// <exception cref="RegexMatchTimeoutException">The regular expression is too slow.</exception>
    public static string? GetReplacement(TextDocument document, SearchQuery query, TextMatch match, string replacement)
    {
        // The whole line is needed, because an expression can look at what is around the match.
        string line = document.GetLineText(match.Line, DisplayRows.MaxLineBytes);
        if (match.Start > line.Length) return null;
        var found = query.CreateRegex().Match(line, match.Start);
        return found.Success && found.Index == match.Start && found.Length == match.Length ? CreateReplacer(query, replacement)(found) : null;
    }

    /// <summary>Replaces every match.</summary>
    /// <param name="excluded">Lines to leave alone, in order.</param>
    /// <exception cref="ArgumentException">The regular expression is not valid.</exception>
    /// <exception cref="NotSupportedException">The text would become too large.</exception>
    /// <exception cref="RegexMatchTimeoutException">The regular expression is too slow.</exception>
    internal static ReplacedText ReplaceAll(
        TextDocument document, SearchQuery query, string replacement, IReadOnlyList<LineRange> excluded,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        if (query.Text.Length == 0) return new ReplacedText(document, [], default);
        var regex = query.CreateRegex();
        var replacer = CreateReplacer(query, replacement);
        var chunks = LineChunk.Split(document);
        var found = new List<NewLine>[chunks.Count];
        int skipped = 0, done = 0;
        long length = 0;
        Parallelism.ForEach(
            Enumerable.Range(0, chunks.Count),
            cancellationToken,
            () => (Readers: new LineReaders(CompareOptions.Default), Bounds: new LineBounds[BatchSize]),
            (index, worker) =>
            {
                found[index] = Replace(chunks[index], worker.Readers, worker.Bounds);
                progress?.Report((double)Interlocked.Increment(ref done) / chunks.Count);
            },
            worker => worker.Readers.Dispose());
        return Join(document, found, skipped);

        List<NewLine> Replace(LineChunk chunk, LineReaders readers, LineBounds[] buffer)
        {
            var lines = new List<NewLine>();
            var reader = readers.Get(chunk.Piece.Source, chunk.FirstLine, chunk.Count);
            for (int start = 0; start < chunk.Count; start += BatchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var bounds = buffer.AsSpan(0, Math.Min(BatchSize, chunk.Count - start));
                chunk.Piece.Source.Lines.GetBounds(chunk.FirstLine + start, bounds);
                for (int i = 0; i < bounds.Length; i++)
                {
                    var line = bounds[i];
                    bool isTooLong = line.Length > DisplayRows.MaxLineBytes;
                    if (isTooLong) line = line with { End = line.Start + DisplayRows.MaxLineBytes };
                    var text = reader.GetChars(line);
                    int count = 0;
                    foreach (var match in regex.EnumerateMatches(text)) if (match.Length > 0) count++;
                    if (count == 0) continue;

                    int number = chunk.DocumentLine + start + i;
                    if (isTooLong || IsExcluded(number))
                    {
                        Interlocked.Add(ref skipped, count);
                        continue;
                    }

                    string old = text.ToString(), changed = regex.Replace(old, match => match.Length == 0 ? "" : replacer(match));
                    if (Interlocked.Add(ref length, changed.Length) > MaxChars) throw new NotSupportedException("The text would become too large.");
                    lines.Add(new NewLine(number, changed == old ? [] : TextDocument.SplitLines(changed), document.ResolveEnding(number, chunk.Piece, bounds[i].Ending), count));
                }
            }

            return lines;
        }

        bool IsExcluded(int line)
        {
            int low = 0, high = excluded.Count;
            while (low < high)
            {
                int middle = (low + high) >>> 1;
                if (excluded[middle].End <= line) low = middle + 1;
                else high = middle;
            }

            return low < excluded.Count && excluded[low].Start <= line;
        }
    }

    private static ReplacedText Join(TextDocument document, List<NewLine>[] found, int skipped)
    {
        // All new lines together are one text, so that a large file does not end up in millions of small ones.
        var text = new StringBuilder();
        var lines = new List<(int Line, int NewCount)>();
        var edits = new List<(int Line, int From, int Count)>();
        int count = 0, total = 0;
        foreach (var line in found.SelectMany(part => part))
        {
            count += line.Count;
            if (line.Texts.Length == 0) continue; // Replaced by the same text.
            for (int i = 0; i < line.Texts.Length; i++)
            {
                bool isLast = i == line.Texts.Length - 1;
                text.Append(line.Texts[i]).Append(TextDocument.EndingText(isLast ? line.Ending : document.DefaultEnding));
            }

            lines.Add((line.Line, line.Texts.Length));
            edits.Add((line.Line, total, line.Texts.Length));
            total += line.Texts.Length;
        }

        var result = new ReplaceResult(count, skipped);
        if (lines.Count == 0) return new ReplacedText(document, [], result);
        var typed = document.CreateLines(text.ToString());
        var changed = document.ReplaceLines(edits.Select(edit => new LineEdit(edit.Line, 1, typed, edit.From, edit.Count)), adoptEndings: false);
        return new ReplacedText(changed, lines, result);
    }

    /// <summary>Regular expressions can use parts of the match, as in "$1", and line breaks and tabs, as in "\n".</summary>
    private static Func<Match, string> CreateReplacer(SearchQuery query, string replacement)
    {
        if (!query.IsRegex) return _ => replacement;
        string pattern = Regex.Replace(replacement, @"\\([nrt\\])", match => match.Value[1] switch { 'n' => "\n", 'r' => "\r", 't' => "\t", _ => "\\" });
        return match => match.Result(pattern);
    }
}
