using System.IO.Hashing;
using ICompare.Core.Text;

namespace ICompare.Core.Binary;

/// <summary>
/// Cuts bytes into chunks at places that depend only on the bytes right before them. Inserting something thus
/// changes the chunks around it, and all the others are found again on the other side at another offset.
/// </summary>
internal readonly struct ByteChunker
{
    private static readonly ulong[] Gear = CreateGear();

    private readonly ulong _mask;
    private readonly int _seed;

    /// <param name="average">The chunk size to aim for. A power of two, and at least 16.</param>
    public ByteChunker(int average, int seed)
    {
        int bits = System.Numerics.BitOperations.Log2((uint)average);

        // Bit n of the rolling hash depends on the last n + 1 bytes.
        Window = bits + 4;
        MinimumSize = average / 4;
        _mask = (ulong)(average - 1) << (Window - bits);
        _seed = seed;
    }

    /// <summary>How many bytes decide whether a chunk can start after them.</summary>
    private int Window { get; }

    private int MinimumSize { get; }

    /// <summary>How many bytes to read before a position to know whether a chunk starts there.</summary>
    public int Lead => Window + MinimumSize;

    /// <summary>What has to be remembered between two calls of <see cref="FindStart"/>.</summary>
    public struct State
    {
        public ulong Hash;
        public long LastCandidate;
    }

    /// <summary>
    /// Goes on until a chunk starts, and returns how many bytes were passed, or -1 if there is no start up to the end.
    /// </summary>
    /// <param name="position">The position of <paramref name="bytes"/>, counted from where the scan began.</param>
    /// <param name="isCut">True if there are bytes before the scan began, which its first positions would depend on.</param>
    public int FindStart(ReadOnlySpan<byte> bytes, long position, bool isCut, ref State state)
    {
        ulong hash = state.Hash;
        var gear = Gear;
        for (int i = 0; i < bytes.Length; i++)
        {
            hash = (hash << 1) + gear[bytes[i]];
            if ((hash & _mask) != 0) continue;

            // Only the first of several candidates close to each other counts. Unlike a minimum size that is
            // measured from the last chunk, this rule needs no knowledge of what is further away.
            long candidate = position + i + 1;
            if (isCut && candidate < Window) continue;
            bool isStart = candidate - state.LastCandidate > MinimumSize;
            state.LastCandidate = candidate;
            if (!isStart) continue;
            state.Hash = hash;
            return i + 1;
        }

        state.Hash = hash;
        return -1;
    }

    /// <summary>Cuts bytes that are in memory. Returns where the chunks start, followed by the end, and their hashes.</summary>
    public (List<int> Starts, ulong[] Hashes) Cut(ReadOnlySpan<byte> bytes)
    {
        var starts = new List<int> { 0 };
        var hashes = new List<ulong>();
        var state = new State();
        for (int position = 0; ;)
        {
            int length = FindStart(bytes[position..], position, false, ref state);
            position = length < 0 ? bytes.Length : position + length;
            if (position == bytes.Length && starts[^1] == position) break;
            hashes.Add(XxHash3.HashToUInt64(bytes[starts[^1]..position], _seed));
            starts.Add(position);
            if (position == bytes.Length) break;
        }

        return (starts, [.. hashes]);
    }

    /// <summary>Cuts a part of a source, using all processors.</summary>
    public (List<long> Starts, ulong[] Hashes) Cut(ByteSource source, long start, long length, Action<long>? read, CancellationToken cancellationToken)
    {
        const int blockSize = 4 * 1024 * 1024;
        var chunker = this;
        var blocks = new List<(long Start, ulong Hash)>[(length + blockSize - 1) / blockSize];
        Parallelism.For(blocks.Length, cancellationToken, (block, _) =>
        {
            long from = block * blockSize, to = Math.Min(length, from + blockSize);
            blocks[block] = chunker.CutBlock(source, start, length, from, to, cancellationToken);
            read?.Invoke(to - from);
        });

        int count = blocks.Sum(block => block.Count);
        var starts = new List<long>(count + 1);
        var hashes = new ulong[count];
        foreach (var chunk in blocks.SelectMany(block => block))
        {
            hashes[starts.Count] = chunk.Hash;
            starts.Add(chunk.Start);
        }

        starts.Add(length);
        return (starts, hashes);
    }

    /// <summary>Finds the chunks that start in a block. The last of them may end after it.</summary>
    private List<(long Start, ulong Hash)> CutBlock(ByteSource source, long origin, long length, long from, long to, CancellationToken cancellationToken)
    {
        const int pieceSize = 256 * 1024;
        var result = new List<(long, ulong)>();
        long scanStart = Math.Max(0, from - Lead);
        bool isCut = scanStart > 0;
        var state = new State();
        var hash = new XxHash3(_seed);
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(pieceSize);
        try
        {
            // The start of the chunk that is being hashed, or -1 until the first one begins.
            long chunk = from == 0 ? 0 : -1;
            for (long position = scanStart; position < length;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var piece = buffer.AsSpan(0, (int)Math.Min(pieceSize, length - position));
                source.Read(origin + position, piece);
                while (!piece.IsEmpty)
                {
                    int found = FindStart(piece, position - scanStart, isCut, ref state);
                    int size = found < 0 ? piece.Length : found;
                    if (chunk >= 0) hash.Append(piece[..size]);
                    position += size;
                    piece = piece[size..];

                    // The end of the file ends a chunk, too, but does not start another one.
                    if (found < 0 && position < length) continue;
                    if (position >= from && chunk >= 0)
                    {
                        result.Add((chunk, hash.GetCurrentHashAsUInt64()));
                        hash.Reset();
                    }

                    if (position >= to) return result;
                    if (position >= from) chunk = position;
                }
            }

            return result;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static ulong[] CreateGear()
    {
        // Any fixed set of random numbers will do. This is the SplitMix64 generator.
        var gear = new ulong[256];
        ulong state = 0x1C0_3BA6E;
        for (int i = 0; i < gear.Length; i++)
        {
            ulong z = state += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            gear[i] = z ^ (z >> 31);
        }

        return gear;
    }
}
