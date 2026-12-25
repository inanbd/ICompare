using System.Collections.Immutable;
using System.Security.Cryptography;
using ICompare.Core.Text;

namespace ICompare.Core.Diff;

/// <summary>Finds the differing lines of two documents.</summary>
public static class TextComparer
{
    private const int CompareBlockSize = 1024 * 1024;
    private const int MaxUpdatedLines = 20_000;
    private const int UpdateContext = 50;

    public static Task<TextDiff> CompareAsync(
        TextDocument left, TextDocument right, CompareOptions options,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => Compare(left, right, options, progress, cancellationToken), cancellationToken);

    public static TextDiff Compare(
        TextDocument left, TextDocument right, CompareOptions options,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        if (left.IsOriginal && right.IsOriginal && HaveSameBytes(left.Primary, right.Primary, cancellationToken))
        {
            progress?.Report(1);
            return new TextDiff([], [], isIdentical: true);
        }

        var (hunks, alignments) = FindDifferences(left, right, options, progress, cancellationToken);
        return new TextDiff([.. hunks], alignments, isIdentical: false);
    }

    /// <summary>
    /// Updates a comparison after <paramref name="oldCount"/> lines of one side were replaced by
    /// <paramref name="newCount"/> lines, by comparing only the surroundings of the edit again. The result is
    /// correct, but a full comparison may find a more compact one.
    /// </summary>
    /// <param name="filter">Tells which of the new differences count. Null if all of them do.</param>
    internal static TextDiff Update(
        TextDiff diff, TextDocument left, TextDocument right, CompareSide side, int start, int oldCount, int newCount, CompareOptions options,
        ImportanceFilter? filter = null)
    {
        // Work with "edited" and "other" line numbers, so that both sides share one implementation.
        bool isLeft = side == CompareSide.Left;
        var hunks = diff.Hunks;
        int EditedStart(DiffHunk hunk) => isLeft ? hunk.LeftStart : hunk.RightStart;
        int EditedEnd(DiffHunk hunk) => isLeft ? hunk.LeftEnd : hunk.RightEnd;
        int OtherEnd(DiffHunk hunk) => isLeft ? hunk.RightEnd : hunk.LeftEnd;

        // Hunks [first, last) overlap or touch the edited lines and are replaced.
        int first = FindFirst(hunk => EditedEnd(hunk) >= start);
        int last = first;
        while (last < hunks.Length && EditedStart(hunks[last]) <= start + oldCount) last++;

        // Between hunks both sides run in parallel, so an edge keeps the distance to the nearest hunk.
        int before = first == 0 ? 0 : EditedEnd(hunks[first - 1]) - OtherEnd(hunks[first - 1]);
        int after = last == 0 ? 0 : EditedEnd(hunks[last - 1]) - OtherEnd(hunks[last - 1]);
        int editedStart = first == last ? start : Math.Min(start, EditedStart(hunks[first]));
        int editedEnd = first == last ? start + oldCount : Math.Max(start + oldCount, EditedEnd(hunks[last - 1]));
        int otherStart = editedStart - before, otherEnd = editedEnd - after;

        int growth = newCount - oldCount;
        var edited = isLeft ? left : right;
        var other = isLeft ? right : left;
        var middle = new List<DiffHunk>();
        ImmutableArray<ImmutableArray<LinePair>> alignments;
        if ((long)editedEnd - editedStart + growth + otherEnd - otherStart > MaxUpdatedLines)
        {
            // Too much to compare on every key press. One big block is still correct until the full comparison is done.
            middle.Add(ToHunk(editedStart, editedEnd - editedStart + growth, otherStart, otherEnd - otherStart));
            alignments = [[]];
        }
        else
        {
            // Equal lines around the edit let the new blocks settle in a natural position. One equal line has
            // to stay between them and the neighbouring hunks.
            int previousEnd = first == 0 ? -1 : EditedEnd(hunks[first - 1]);
            int nextStart = last == hunks.Length ? edited.LineCount - growth + 1 : EditedStart(hunks[last]);
            int above = Math.Clamp(editedStart - previousEnd - 1, 0, UpdateContext);
            int below = Math.Clamp(nextStart - editedEnd - 1, 0, UpdateContext);
            editedStart -= above;
            otherStart -= above;
            editedEnd += below;
            otherEnd += below;

            var editedPart = edited.Slice(editedStart, editedEnd - editedStart + growth);
            var otherPart = other.Slice(otherStart, otherEnd - otherStart);
            (middle, alignments) = FindDifferences(isLeft ? editedPart : otherPart, isLeft ? otherPart : editedPart, options, null, default);
            for (int i = 0; i < middle.Count; i++)
            {
                middle[i] = middle[i] with
                {
                    LeftStart = middle[i].LeftStart + (isLeft ? editedStart : otherStart),
                    RightStart = middle[i].RightStart + (isLeft ? otherStart : editedStart),
                };
                if (filter?.IsUnimportant(middle[i]) == true) middle[i] = middle[i] with { IsUnimportant = true };
            }
        }

        var result = ImmutableArray.CreateBuilder<DiffHunk>(first + middle.Count + hunks.Length - last);
        result.AddRange(hunks.AsSpan()[..first]);
        result.AddRange(middle);
        foreach (var hunk in hunks.AsSpan()[last..])
        {
            result.Add(isLeft ? hunk with { LeftStart = hunk.LeftStart + growth } : hunk with { RightStart = hunk.RightStart + growth });
        }

        return new TextDiff(
            result.MoveToImmutable(),
            [.. diff.Alignments.AsSpan()[..first], .. alignments, .. diff.Alignments.AsSpan()[last..]],
            isIdentical: false);

        DiffHunk ToHunk(int editedLine, int editedCount, int otherLine, int otherCount) => isLeft
            ? new DiffHunk(editedLine, editedCount, otherLine, otherCount)
            : new DiffHunk(otherLine, otherCount, editedLine, editedCount);

        int FindFirst(Func<DiffHunk, bool> predicate)
        {
            int low = 0, high = hunks.Length;
            while (low < high)
            {
                int middleIndex = (low + high) >>> 1;
                if (predicate(hunks[middleIndex])) high = middleIndex;
                else low = middleIndex + 1;
            }

            return low;
        }
    }

    private static (List<DiffHunk> Hunks, ImmutableArray<ImmutableArray<LinePair>> Alignments) FindDifferences(
        TextDocument left, TextDocument right, CompareOptions options, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        int? codePage = null;
        bool raw = options.ComparesTextExactly
            && left.Pieces.Concat(right.Pieces).All(piece => piece.Source.Format.CodePage == (codePage ??= piece.Source.Format.CodePage));

        // A fresh seed per run keeps crafted files from provoking hash collisions.
        long seed = BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8));
        var leftHashes = LineHasher.HashLines(left, options, raw, seed, part => progress?.Report(0.4 * part), cancellationToken);
        var rightHashes = LineHasher.HashLines(right, options, raw, seed, part => progress?.Report(0.4 + 0.4 * part), cancellationToken);

        var hunks = SequenceDiffer.Diff(leftHashes, rightHashes, cancellationToken);
        progress?.Report(0.9);
        HunkSlider.Slide(hunks, leftHashes, rightHashes, left, right, cancellationToken);
        hunks = HunkSlider.Split(hunks, leftHashes, rightHashes, left, right, cancellationToken);
        hunks = LineVerifier.SplitFalseMatches(left, right, hunks, options, raw, cancellationToken);
        progress?.Report(0.95);
        var alignments = LineAligner.Align(left, right, hunks, cancellationToken);
        progress?.Report(1);
        return (hunks, alignments);
    }

    private static bool HaveSameBytes(TextSource left, TextSource right, CancellationToken cancellationToken)
    {
        long length = left.Bytes.Length;
        if (length != right.Bytes.Length || left.Format.CodePage != right.Format.CodePage) return false;

        bool same = true;
        long blocks = (length + CompareBlockSize - 1) / CompareBlockSize;
        Parallelism.For(blocks, cancellationToken, (block, state) =>
        {
            long offset = block * CompareBlockSize;
            int size = (int)Math.Min(CompareBlockSize, length - offset);
            byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(2 * size);
            try
            {
                var first = buffer.AsSpan(0, size);
                var second = buffer.AsSpan(size, size);
                left.Bytes.Read(offset, first);
                right.Bytes.Read(offset, second);
                if (!first.SequenceEqual(second))
                {
                    Volatile.Write(ref same, false);
                    state.Stop();
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
        });
        return same;
    }
}
