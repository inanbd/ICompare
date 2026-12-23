using ICompare.Core.Diff;

namespace ICompare.Core.Binary;

/// <summary>
/// Finds the differences between two runs of bytes in memory. Chunks that occur on both sides split the input
/// into smaller and smaller parts. What is left is lined up with a single gap, if one side is longer.
/// </summary>
internal sealed class ByteAligner(CancellationToken cancellationToken)
{
    /// <summary>Equal bytes that are fewer than this do not split a difference.</summary>
    public const int MinimumRun = 16;

    private const int SmallestChunk = 16;

    /// <summary>
    /// How many wrongly paired bytes a gap must save to be worth it. Otherwise a few equal bytes that are there
    /// by chance would tear apart what is easier to read side by side.
    /// </summary>
    private const int GapCost = 8;

    /// <summary>This many equal bytes at the same place are never explained by a coincidence.</summary>
    private const int AnchorRun = 256;

    /// <summary>Two gaps with less than this between them are checked for whether one would do.</summary>
    private const int MaxDetour = 64;
    private const int MaxMergedSize = 4096;

    /// <summary>Keeps files that consist of the same few chunks from taking forever. There can be many parts to search.</summary>
    private const long SearchBudget = 1 << 24;

    private readonly List<ByteHunk> _hunks = [];

    /// <summary>Returns the differences between two parts of files.</summary>
    /// <param name="leftOffset">Where <paramref name="left"/> starts in its file.</param>
    /// <param name="rightOffset">Where <paramref name="right"/> starts in its file.</param>
    public static List<ByteHunk> Align(
        ReadOnlySpan<byte> left, long leftOffset, ReadOnlySpan<byte> right, long rightOffset, CancellationToken cancellationToken)
    {
        var aligner = new ByteAligner(cancellationToken);
        aligner.Align(left, leftOffset, right, rightOffset, int.MaxValue);
        return aligner._hunks;
    }

    /// <summary>Adds the differences of two parts and returns how many bytes differ, with an extra cost for each gap.</summary>
    /// <param name="previousChunk">The average size of the chunks that these parts could not be split into.</param>
    private int Align(ReadOnlySpan<byte> left, long leftOffset, ReadOnlySpan<byte> right, long rightOffset, int previousChunk)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int prefix = left.CommonPrefixLength(right);
        left = left[prefix..];
        right = right[prefix..];
        leftOffset += prefix;
        rightOffset += prefix;
        int suffix = ByteMath.CommonSuffixLength(left, right);
        left = left[..^suffix];
        right = right[..^suffix];
        if (left.IsEmpty && right.IsEmpty) return 0;

        var (head, cost) = FindBestGap(left, right);
        int gap = Math.Abs(left.Length - right.Length);
        if (gap == 0 && TrySplitInPlace(left, leftOffset, right, rightOffset, previousChunk, out int splitCost)) return splitCost;

        int shared = Math.Min(left.Length, right.Length);
        int size = Math.Max(left.Length, right.Length);
        int chunk = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(1, Math.Min(size >> 12, previousChunk / 8)));
        chunk = Math.Max(SmallestChunk, chunk);
        if (shared >= SmallestChunk && cost - gap > GapCost && chunk < previousChunk)
        {
            int first = _hunks.Count;
            int chunkCost = AlignChunks(left, leftOffset, right, rightOffset, chunk);
            if (chunkCost < cost) return chunkCost;
            _hunks.RemoveRange(first, _hunks.Count - first);
        }

        AddDifferences(_hunks, left, leftOffset, right, rightOffset, head);
        return cost;
    }

    /// <summary>
    /// Finds the best place for a single gap in the shorter side. Returns how many bytes are lined up before it,
    /// and how many places do not match, with the extra cost of the gap.
    /// </summary>
    internal static (int Head, int Cost) FindBestGap(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        // If there is not much to gain, the gap goes to the end.
        const int minimumGain = 4;
        int shared = Math.Min(left.Length, right.Length), gap = Math.Abs(left.Length - right.Length);
        if (gap == 0) return (shared, ByteMath.CountDifferences(left, right));

        // Move the gap from the start to the end, one byte at a time, and keep count of the matches.
        var leftTail = left[^shared..];
        var rightTail = right[^shared..];
        int matches = shared - ByteMath.CountDifferences(leftTail, rightTail);
        int best = matches, head = 0;
        for (int i = 0; i < shared; i++)
        {
            if (leftTail[i] == rightTail[i]) matches--;
            if (left[i] == right[i]) matches++;
            if (matches < best) continue;
            best = matches;
            head = i + 1;
        }

        if (best - matches < minimumGain) (best, head) = (matches, shared);
        return (head, shared - best + gap + GapCost);
    }

    /// <summary>Handles changes that are far away from each other one by one, if both sides are equally long.</summary>
    private bool TrySplitInPlace(
        ReadOnlySpan<byte> left, long leftOffset, ReadOnlySpan<byte> right, long rightOffset, int previousChunk, out int cost)
    {
        cost = 0;
        int partStart = 0;
        for (int position = 0; position < left.Length;)
        {
            int run = left[position..].CommonPrefixLength(right[position..]);
            if (run >= AnchorRun)
            {
                cost += Align(left[partStart..position], leftOffset + partStart, right[partStart..position], rightOffset + partStart, previousChunk);
                partStart = position + run;
            }

            position += run + 1;
        }

        if (partStart == 0) return false;
        cost += Align(left[partStart..], leftOffset + partStart, right[partStart..], rightOffset + partStart, previousChunk);
        return true;
    }

    private int AlignChunks(ReadOnlySpan<byte> left, long leftOffset, ReadOnlySpan<byte> right, long rightOffset, int chunk)
    {
        var chunker = new ByteChunker(chunk, seed: 0);
        var (leftStarts, leftHashes) = chunker.Cut(left);
        var (rightStarts, rightHashes) = chunker.Cut(right);
        int first = _hunks.Count;
        int leftEnd = 0, rightEnd = 0;
        foreach (var hunk in SequenceDiffer.Diff(leftHashes, rightHashes, cancellationToken, budget: SearchBudget))
        {
            int leftStart = leftStarts[hunk.LeftStart], rightStart = rightStarts[hunk.RightStart];

            // Different bytes with the same hash are next to impossible. There is no need for a good result then.
            if (!left[leftEnd..leftStart].SequenceEqual(right[rightEnd..rightStart])) return int.MaxValue;
            leftEnd = leftStarts[hunk.LeftEnd];
            rightEnd = rightStarts[hunk.RightEnd];
            Align(left[leftStart..leftEnd], leftOffset + leftStart, right[rightStart..rightEnd], rightOffset + rightStart, chunk);
        }

        if (!left[leftEnd..].SequenceEqual(right[rightEnd..])) return int.MaxValue;
        RemoveDetours(first, left, leftOffset, right, rightOffset);

        int cost = 0;
        for (int i = first; i < _hunks.Count; i++) cost += GetCost(_hunks[i], left, leftOffset, right, rightOffset);
        return cost;
    }

    /// <summary>
    /// Removes pairs of gaps that are close to each other and cost more than they are worth, usually because a few
    /// bytes happen to occur on both sides.
    /// </summary>
    private void RemoveDetours(int first, ReadOnlySpan<byte> left, long leftOffset, ReadOnlySpan<byte> right, long rightOffset)
    {
        for (int i = first; i + 1 < _hunks.Count; i++)
        {
            ByteHunk a = _hunks[i], b = _hunks[i + 1];
            if (!a.HasGap || !b.HasGap || b.LeftStart - a.LeftEnd >= MaxDetour) continue;
            if (b.LeftEnd - a.LeftStart > MaxMergedSize || b.RightEnd - a.RightStart > MaxMergedSize) continue;

            var leftPart = left[(int)(a.LeftStart - leftOffset)..(int)(b.LeftEnd - leftOffset)];
            var rightPart = right[(int)(a.RightStart - rightOffset)..(int)(b.RightEnd - rightOffset)];
            var (head, cost) = FindBestGap(leftPart, rightPart);
            if (cost > GetCost(a, left, leftOffset, right, rightOffset) + GetCost(b, left, leftOffset, right, rightOffset)) continue;

            var merged = new List<ByteHunk>();
            AddDifferences(merged, leftPart, a.LeftStart, rightPart, a.RightStart, head);
            _hunks.RemoveRange(i, 2);
            _hunks.InsertRange(i, merged);

            // The remaining gap may be part of another detour.
            i = Math.Max(first, i - 1) - 1;
        }
    }

    private static int GetCost(ByteHunk hunk, ReadOnlySpan<byte> left, long leftOffset, ReadOnlySpan<byte> right, long rightOffset)
    {
        var leftPart = left.Slice((int)(hunk.LeftStart - leftOffset), (int)hunk.LeftCount);
        var rightPart = right.Slice((int)(hunk.RightStart - rightOffset), (int)hunk.RightCount);
        int head = (int)hunk.Head, tail = Math.Min(leftPart.Length, rightPart.Length) - head;
        int gap = Math.Abs(leftPart.Length - rightPart.Length);
        return ByteMath.CountDifferences(leftPart[..head], rightPart[..head]) + ByteMath.CountDifferences(leftPart[^tail..], rightPart[^tail..])
            + (gap == 0 ? 0 : gap + GapCost);
    }

    /// <summary>
    /// Adds the differences between bytes that are already lined up: the first <paramref name="head"/> bytes and
    /// those at the end belong next to each other, with a gap between them if one side is longer.
    /// </summary>
    public static void AddDifferences(
        List<ByteHunk> hunks, ReadOnlySpan<byte> left, long leftOffset, ReadOnlySpan<byte> right, long rightOffset, int head)
    {
        int first = hunks.Count;
        AddInPlace(hunks, left[..head], leftOffset, right[..head], rightOffset);
        int tail = Math.Min(left.Length, right.Length) - head;
        if (left.Length != right.Length)
        {
            hunks.Add(new ByteHunk(leftOffset + head, left.Length - tail - head, rightOffset + head, right.Length - tail - head, 0));
        }

        AddInPlace(hunks, left[^tail..], leftOffset + left.Length - tail, right[^tail..], rightOffset + right.Length - tail);
        if (hunks.Count - first < 2 || left.Length == right.Length) return;

        // The gap belongs to the changed bytes right before and after it.
        var added = hunks[first..];
        hunks.RemoveRange(first, added.Count);
        ByteHunk.Join(added, MinimumRun);
        hunks.AddRange(added);
    }

    private static void AddInPlace(List<ByteHunk> hunks, ReadOnlySpan<byte> left, long leftOffset, ReadOnlySpan<byte> right, long rightOffset)
    {
        for (int start = 0; ;)
        {
            start += left[start..].CommonPrefixLength(right[start..]);
            if (start == left.Length) return;

            int end = start + 1, next = end;
            while (next < left.Length)
            {
                int run = left[next..].CommonPrefixLength(right[next..]);
                next += run;
                if (run >= MinimumRun || next == left.Length) break;
                end = ++next;
            }

            hunks.Add(new ByteHunk(leftOffset + start, end - start, rightOffset + start, end - start, end - start));
            start = next;
        }
    }
}
