using System.Collections.Concurrent;
using System.IO.Hashing;
using ICompare.Core.Text;

namespace ICompare.Core.Diff;

/// <summary>
/// Confirms that lines matched by hash really are equal. A 64-bit collision is very unlikely, but a
/// comparison tool must never report different lines as equal, and checking is cheap.
/// </summary>
internal static class LineVerifier
{
    private const int BatchSize = 4096;
    private const int BatchesPerTask = 16;

    private readonly record struct Region(
        LinePiece LeftPiece, int LeftLine, LinePiece RightPiece, int RightLine, int Count, int LeftDocumentLine, int RightDocumentLine);

    /// <summary>Returns the hunks with every falsely matched pair of lines added.</summary>
    public static List<DiffHunk> SplitFalseMatches(
        TextDocument left, TextDocument right, List<DiffHunk> hunks, CompareOptions options, bool raw,
        CancellationToken cancellationToken)
    {
        var mismatches = new ConcurrentBag<DiffHunk>();
        Parallel.ForEach(
            EqualRegions(left, right, hunks),
            new ParallelOptions { CancellationToken = cancellationToken },
            () => new Worker(options, raw, left, right, mismatches),
            (region, _, worker) =>
            {
                worker.Verify(region);
                return worker;
            },
            worker => worker.Dispose());

        if (mismatches.IsEmpty) return hunks;

        var result = new List<DiffHunk>();
        foreach (var hunk in hunks.Concat(mismatches).OrderBy(h => h.LeftStart).ThenBy(h => h.RightStart))
        {
            if (result.Count > 0 && result[^1] is var last && last.LeftEnd == hunk.LeftStart && last.RightEnd == hunk.RightStart)
            {
                result[^1] = last with { LeftCount = last.LeftCount + hunk.LeftCount, RightCount = last.RightCount + hunk.RightCount };
            }
            else
            {
                result.Add(hunk);
            }
        }

        return result;
    }

    /// <summary>Cuts the equal ranges into tasks that each touch a single piece per side.</summary>
    private static IEnumerable<Region> EqualRegions(TextDocument left, TextDocument right, List<DiffHunk> hunks)
    {
        int leftLine = 0, rightLine = 0;
        for (int i = 0; i <= hunks.Count; i++)
        {
            int end = i < hunks.Count ? hunks[i].LeftStart : left.LineCount;
            while (leftLine < end)
            {
                int leftIndex = left.FindPiece(leftLine), rightIndex = right.FindPiece(rightLine);
                var leftPiece = left.Pieces[leftIndex];
                var rightPiece = right.Pieces[rightIndex];
                int leftSkip = leftLine - left.GetPieceFirstLine(leftIndex);
                int rightSkip = rightLine - right.GetPieceFirstLine(rightIndex);
                int count = Math.Min(end - leftLine, Math.Min(leftPiece.Count - leftSkip, rightPiece.Count - rightSkip));
                count = Math.Min(count, BatchSize * BatchesPerTask);
                yield return new Region(leftPiece, leftPiece.FirstLine + leftSkip, rightPiece, rightPiece.FirstLine + rightSkip,
                    count, leftLine, rightLine);
                leftLine += count;
                rightLine += count;
            }

            if (i < hunks.Count)
            {
                leftLine = hunks[i].LeftEnd;
                rightLine = hunks[i].RightEnd;
            }
        }
    }

    private sealed class Worker(
        CompareOptions options, bool raw, TextDocument left, TextDocument right, ConcurrentBag<DiffHunk> mismatches) : IDisposable
    {
        private readonly LineBounds[] _leftBounds = new LineBounds[BatchSize];
        private readonly LineBounds[] _rightBounds = new LineBounds[BatchSize];

        // Two readers per source would share a window, so left and right always get their own.
        private readonly Dictionary<TextSource, LineReader> _leftReaders = [];
        private readonly Dictionary<TextSource, LineReader> _rightReaders = [];

        public void Verify(Region region)
        {
            if (ReferenceEquals(region.LeftPiece.Source, region.RightPiece.Source)
                && region.LeftLine == region.RightLine && options.IgnoreLineEndings) return;

            var leftReader = GetReader(_leftReaders, region.LeftPiece.Source);
            var rightReader = GetReader(_rightReaders, region.RightPiece.Source);
            for (int start = 0; start < region.Count; start += BatchSize)
            {
                int count = Math.Min(BatchSize, region.Count - start);
                region.LeftPiece.Source.Lines.GetBounds(region.LeftLine + start, _leftBounds.AsSpan(0, count));
                region.RightPiece.Source.Lines.GetBounds(region.RightLine + start, _rightBounds.AsSpan(0, count));
                for (int i = 0; i < count; i++)
                {
                    int leftLine = region.LeftDocumentLine + start + i;
                    int rightLine = region.RightDocumentLine + start + i;
                    if (AreEqual(leftReader, _leftBounds[i], rightReader, _rightBounds[i])
                        && (options.IgnoreLineEndings
                            || left.ResolveEnding(leftLine, region.LeftPiece, _leftBounds[i].Ending)
                                == right.ResolveEnding(rightLine, region.RightPiece, _rightBounds[i].Ending))) continue;

                    mismatches.Add(new DiffHunk(leftLine, 1, rightLine, 1));
                }
            }
        }

        public void Dispose()
        {
            foreach (var reader in _leftReaders.Values.Concat(_rightReaders.Values)) reader.Dispose();
        }

        private bool AreEqual(LineReader leftReader, in LineBounds leftLine, LineReader rightReader, in LineBounds rightLine)
        {
            if (raw && leftLine.Length != rightLine.Length) return false;
            if (LineReader.FitsWindow(leftLine) && LineReader.FitsWindow(rightLine))
            {
                return raw
                    ? leftReader.GetBytes(leftLine).SequenceEqual(rightReader.GetBytes(rightLine))
                    : leftReader.GetNormalized(leftLine).SequenceEqual(rightReader.GetNormalized(rightLine));
            }

            // Lines over a megabyte are compared by a second, longer hash instead of being held in memory.
            var leftHash = new XxHash128();
            var rightHash = new XxHash128();
            leftReader.AppendTo(leftHash, leftLine, raw);
            rightReader.AppendTo(rightHash, rightLine, raw);
            return leftHash.GetCurrentHashAsUInt128() == rightHash.GetCurrentHashAsUInt128();
        }

        private LineReader GetReader(Dictionary<TextSource, LineReader> readers, TextSource source)
        {
            if (!readers.TryGetValue(source, out var reader)) readers[source] = reader = new LineReader(source, options);
            return reader;
        }
    }
}
