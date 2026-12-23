using System.Buffers;
using System.Collections.Immutable;
using ICompare.Core.Diff;
using ICompare.Core.Text;

namespace ICompare.Core.Binary;

/// <summary>The differences between two files, in ascending order. Everything between them is equal.</summary>
public sealed record ByteDiff(ImmutableArray<ByteHunk> Hunks)
{
    public bool IsIdentical => Hunks.IsEmpty;
}

/// <summary>
/// Compares files of any size byte by byte. Inserted and deleted bytes are recognised, so what follows them is
/// still compared with its counterpart.
/// </summary>
public sealed class ByteComparer
{
    /// <summary>Parts up to this size are compared in memory.</summary>
    private const int DefaultLoadedSize = 4 * 1024 * 1024;

    /// <summary>More differences than this are joined, because nobody looks at them one by one.</summary>
    private const int MaxHunks = 2_000_000;

    private const int MinimumChunk = 256;
    private const int MaxChunks = 1 << 20;

    private readonly ByteSource _left;
    private readonly ByteSource _right;
    private readonly int _loadedSize;
    private readonly int _blockSize;
    private readonly IProgress<double>? _progress;
    private readonly CancellationToken _cancellationToken;
    private readonly long _work;
    private long _done;

    private readonly record struct Part(long LeftStart, long LeftCount, long RightStart, long RightCount)
    {
        public long Size => Math.Max(LeftCount, RightCount);
    }

    private ByteComparer(ByteSource left, ByteSource right, int loadedSize, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        _left = left;
        _right = right;
        _loadedSize = loadedSize;
        _blockSize = Math.Min(1024 * 1024, loadedSize);
        _progress = progress;
        _cancellationToken = cancellationToken;

        // Everything is read once or twice to find out where the differences are, and the differences once more.
        _work = Math.Max(1, 2 * (left.Length + right.Length));
    }

    public static Task<ByteDiff> CompareAsync(
        ByteSource left, ByteSource right, IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => Compare(left, right, progress, cancellationToken), cancellationToken);

    internal static ByteDiff Compare(
        ByteSource left, ByteSource right, IProgress<double>? progress = null, CancellationToken cancellationToken = default, int loadedSize = DefaultLoadedSize)
    {
        var comparer = new ByteComparer(left, right, loadedSize, progress, cancellationToken);
        var whole = new Part(0, left.Length, 0, right.Length);
        var hunks = left.Length == right.Length && whole.Size > loadedSize ? comparer.CompareInPlace(whole) : comparer.Compare(whole, int.MaxValue);
        ByteHunk.Join(hunks, ByteAligner.MinimumRun);
        Condense(hunks, MaxHunks);
        progress?.Report(1);
        return new ByteDiff([.. hunks]);
    }

    /// <summary>
    /// Compares files of the same size without moving anything first. That is all that is needed for files that are
    /// changed in place, like databases and disk images.
    /// </summary>
    private List<ByteHunk> CompareInPlace(Part whole)
    {
        const int sectionSize = 64 * 1024;
        var differences = new int[(whole.Size + sectionSize - 1) / sectionSize];
        ForEachBlock(whole.Size, sectionSize, (offset, size) =>
        {
            Read(whole.LeftStart + offset, whole.RightStart + offset, size, (left, right) =>
                differences[offset / sectionSize] = left.SequenceEqual(right) ? 0 : ByteMath.CountDifferences(left, right));
            Report(2L * size);
        });

        var parts = new List<(Part Part, bool IsSimilar)>();
        for (int start = 0; start < differences.Length; start++)
        {
            if (differences[start] == 0) continue;
            int end = start;
            long count = 0;
            while (end < differences.Length && differences[end] > 0) count += differences[end++];
            long offset = (long)start * sectionSize, size = Math.Min(whole.Size, (long)end * sectionSize) - offset;
            parts.Add((new Part(offset, size, offset, size), count < size / 8));
            start = end;
        }

        return CompareParts(parts.Count, i => parts[i].Part.Size, i =>
            parts[i].IsSimilar && parts[i].Part.Size > _loadedSize ? CompareAligned(parts[i].Part, parts[i].Part.Size) : Compare(parts[i].Part, int.MaxValue));
    }

    /// <param name="previousChunk">The average size of the chunks that this part could not be split into.</param>
    private List<ByteHunk> Compare(Part part, int previousChunk)
    {
        if (part.Size <= _loadedSize) return CompareInMemory(part);

        // What is equal at the start and at the end is found without cutting chunks, which is slower.
        long shared = Math.Min(part.LeftCount, part.RightCount);
        long prefix = FindCommonLength(shared, offset => (part.LeftStart + offset, part.RightStart + offset), fromEnd: false);
        long suffix = FindCommonLength(
            shared - prefix, offset => (part.LeftStart + part.LeftCount - offset, part.RightStart + part.RightCount - offset), fromEnd: true);
        part = new Part(part.LeftStart + prefix, part.LeftCount - prefix - suffix, part.RightStart + prefix, part.RightCount - prefix - suffix);
        Report(2 * (prefix + suffix));
        if (part.Size <= _loadedSize) return CompareInMemory(part);
        if (part.LeftCount == 0 || part.RightCount == 0)
        {
            return [new ByteHunk(part.LeftStart, part.LeftCount, part.RightStart, part.RightCount, 0)];
        }

        int chunk = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(MinimumChunk, part.Size / MaxChunks));
        if (chunk < previousChunk && CompareChunks(part, chunk) is { } hunks) return hunks;

        // Nothing in common, or nothing that can be found with reasonable effort.
        return CompareAligned(part, Math.Min(part.LeftCount, part.RightCount));
    }

    private List<ByteHunk> CompareInMemory(Part part)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)(part.LeftCount + part.RightCount));
        try
        {
            var left = buffer.AsSpan(0, (int)part.LeftCount);
            var right = buffer.AsSpan(left.Length, (int)part.RightCount);
            _left.Read(part.LeftStart, left);
            _right.Read(part.RightStart, right);
            var hunks = ByteAligner.Align(left, part.LeftStart, right, part.RightStart, _cancellationToken);
            Report(part.LeftCount + part.RightCount);

            // A share of the limit, so that they do not pile up while other parts are still being compared.
            Condense(hunks, (int)Math.Max(64, (double)MaxHunks * part.Size / Math.Max(_left.Length, _right.Length)));
            return hunks;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Splits a large part at the chunks that occur on both sides. Returns null if there are none.</summary>
    private List<ByteHunk>? CompareChunks(Part part, int average)
    {
        // With a random seed, nobody can prepare files with different content and equal hashes.
        var chunker = new ByteChunker(average, Random.Shared.Next());
        var (leftStarts, leftHashes) = chunker.Cut(_left, part.LeftStart, part.LeftCount, Report, _cancellationToken);
        var (rightStarts, rightHashes) = chunker.Cut(_right, part.RightStart, part.RightCount, Report, _cancellationToken);
        var changed = SequenceDiffer.Diff(leftHashes, rightHashes, _cancellationToken);
        if (changed.Count == 1 && changed[0].LeftCount == leftHashes.Length && changed[0].RightCount == rightHashes.Length) return null;

        var parts = changed.ConvertAll(hunk => new Part(
            part.LeftStart + leftStarts[hunk.LeftStart], leftStarts[hunk.LeftEnd] - leftStarts[hunk.LeftStart],
            part.RightStart + rightStarts[hunk.RightStart], rightStarts[hunk.RightEnd] - rightStarts[hunk.RightStart]));
        return AreEqualBetween(part, parts) ? CompareParts(parts.Count, i => parts[i].Size, i => Compare(parts[i], average)) : null;
    }

    /// <summary>Makes sure that chunks with the same hash really are the same.</summary>
    private bool AreEqualBetween(Part whole, List<Part> parts)
    {
        var equal = new List<(long Left, long Right, int Size)>();
        long left = whole.LeftStart, right = whole.RightStart;
        foreach (var part in parts.Append(new Part(whole.LeftStart + whole.LeftCount, 0, whole.RightStart + whole.RightCount, 0)))
        {
            for (; left < part.LeftStart; left += _blockSize, right += _blockSize) equal.Add((left, right, (int)Math.Min(_blockSize, part.LeftStart - left)));
            left = part.LeftStart + part.LeftCount;
            right = part.RightStart + part.RightCount;
        }

        bool areEqual = true;
        Parallelism.For(equal.Count, _cancellationToken, (i, state) =>
        {
            var (leftStart, rightStart, size) = equal[(int)i];
            Read(leftStart, rightStart, size, (a, b) =>
            {
                if (a.SequenceEqual(b)) return;
                Volatile.Write(ref areEqual, false);
                state.Stop();
            });
        });
        return areEqual;
    }

    /// <summary>Compares bytes at the same distance from the start of a part, with a gap after the first ones if one side is longer.</summary>
    private List<ByteHunk> CompareAligned(Part part, long head)
    {
        var blocks = new List<ByteHunk>[(head + _blockSize - 1) / _blockSize];
        int limit = (int)Math.Max(64, (double)MaxHunks * _blockSize / Math.Max(_left.Length, _right.Length));
        ForEachBlock(head, _blockSize, (offset, size) =>
        {
            var hunks = blocks[offset / _blockSize] = [];
            Read(part.LeftStart + offset, part.RightStart + offset, size, (left, right) =>
                ByteAligner.AddDifferences(hunks, left, part.LeftStart + offset, right, part.RightStart + offset, left.Length));
            Condense(hunks, limit);
        });

        var result = blocks.SelectMany(block => block).ToList();
        if (part.LeftCount != part.RightCount)
        {
            result.Add(new ByteHunk(part.LeftStart + head, part.LeftCount - head, part.RightStart + head, part.RightCount - head, 0));
        }

        ByteHunk.Join(result, ByteAligner.MinimumRun);
        return result;
    }

    /// <summary>Compares many parts at once, the large ones first, and returns their differences in order.</summary>
    private List<ByteHunk> CompareParts(int count, Func<int, long> getSize, Func<int, List<ByteHunk>> compare)
    {
        var results = new List<ByteHunk>[count];
        var order = Enumerable.Range(0, count).OrderByDescending(getSize).ToArray();
        Parallelism.For(count, _cancellationToken, (i, _) => results[order[i]] = compare(order[i]));
        return [.. results.SelectMany(result => result)];
    }

    /// <summary>How many bytes are the same, going forward from the start or backward from the end.</summary>
    /// <param name="locate">Turns a distance into the offsets on both sides.</param>
    private long FindCommonLength(long length, Func<long, (long Left, long Right)> locate, bool fromEnd)
    {
        long common = length;
        ForEachBlock(length, _blockSize, (offset, size) =>
        {
            // Another thread may already have found a difference before this block.
            if (offset >= Volatile.Read(ref common)) return;
            var (leftStart, rightStart) = locate(fromEnd ? offset + size : offset);
            Read(leftStart, rightStart, size, (left, right) =>
            {
                int equal = fromEnd ? ByteMath.CommonSuffixLength(left, right) : left.CommonPrefixLength(right);
                if (equal == size) return;
                long found = offset + equal, current;
                while (found < (current = Volatile.Read(ref common)) && Interlocked.CompareExchange(ref common, found, current) != current)
                {
                }
            });
        });
        return common;
    }

    private void ForEachBlock(long length, int blockSize, Action<long, int> action) =>
        Parallelism.For((length + blockSize - 1) / blockSize, _cancellationToken, (block, _) =>
            action(block * blockSize, (int)Math.Min(blockSize, length - block * blockSize)));

    private void Read(long leftStart, long rightStart, int size, ReadOnlySpanAction compare)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(2 * size);
        try
        {
            _left.Read(leftStart, buffer.AsSpan(0, size));
            _right.Read(rightStart, buffer.AsSpan(size, size));
            compare(buffer.AsSpan(0, size), buffer.AsSpan(size, size));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private delegate void ReadOnlySpanAction(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right);

    /// <summary>Joins differences that are close to each other until there are few enough.</summary>
    private static void Condense(List<ByteHunk> hunks, int limit)
    {
        for (long run = 4 * ByteAligner.MinimumRun; hunks.Count > limit && run < int.MaxValue; run *= 4) ByteHunk.Join(hunks, run);
    }

    private void Report(long bytes)
    {
        if (_progress is null) return;
        _progress.Report(Math.Min(0.99, (double)Interlocked.Add(ref _done, bytes) / _work));
    }
}
