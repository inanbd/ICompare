using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;

namespace ICompare.Core.Text;

/// <summary>Where a line's text lies in its source, excluding the terminator.</summary>
public readonly record struct LineBounds(long Start, long End, LineEnding Ending)
{
    public long Length => End - Start;
}

/// <summary>
/// Maps line numbers to byte offsets using about four bytes per line.
/// The content is cut into 4 MB blocks which are scanned in parallel. Each block stores, for every
/// terminator that begins inside it, the offset of the following line and the terminator's kind.
/// </summary>
/// <remarks>
/// Lines are the pieces between terminators, so "a\n" has two lines, "a" and "", and an empty file has one.
/// This keeps a missing final newline visible as a difference.
/// </remarks>
public sealed class LineIndex
{
    internal const int DefaultBlockSize = 4 * 1024 * 1024;
    private const int KindShift = 30;
    private const uint OffsetMask = (1u << KindShift) - 1;

    private readonly uint[][] _blocks;
    private readonly int[] _firstEntry; // _firstEntry[b] = terminators before block b; one extra item for the total.
    private readonly int _unit;
    private readonly int _blockSize;
    private readonly long _contentStart;
    private readonly long _end;

    private LineIndex(uint[][] blocks, int[] firstEntry, int unit, int blockSize, long contentStart, long end, long[] kinds)
    {
        _blocks = blocks;
        _firstEntry = firstEntry;
        _unit = unit;
        _blockSize = blockSize;
        _contentStart = contentStart;
        _end = end;
        LfCount = kinds[(int)LineEnding.Lf];
        CrLfCount = kinds[(int)LineEnding.CrLf];
        CrCount = kinds[(int)LineEnding.Cr];
    }

    public int LineCount => _firstEntry[^1] + 1;
    public long LfCount { get; }
    public long CrLfCount { get; }
    public long CrCount { get; }

    /// <summary>The most common terminator, or <see cref="LineEnding.None"/> for a single-line file.</summary>
    public LineEnding DominantEnding =>
        LfCount + CrLfCount + CrCount == 0 ? LineEnding.None
        : CrLfCount >= LfCount && CrLfCount >= CrCount ? LineEnding.CrLf
        : LfCount >= CrCount ? LineEnding.Lf
        : LineEnding.Cr;

    public bool HasMixedEndings => (LfCount > 0 ? 1 : 0) + (CrLfCount > 0 ? 1 : 0) + (CrCount > 0 ? 1 : 0) > 1;

    internal int BlockSize => _blockSize;

    internal int BlockCount => _blocks.Length;

    /// <summary>The lines whose first byte is decided by block <paramref name="block"/>.</summary>
    internal (int First, int End) GetBlockLines(int block) =>
        (block == 0 ? 0 : _firstEntry[block] + 1, _firstEntry[block + 1] + 1);

    internal int FindBlockOfLine(int line) => line == 0 ? 0 : FindBlock(line - 1);

    public LineBounds GetBounds(int line)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(line);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(line, LineCount);

        long start = line == 0 ? _contentStart : GetEntry(line - 1).NextLineStart;
        if (line == LineCount - 1) return new LineBounds(start, _end, LineEnding.None);

        var (next, kind) = GetEntry(line);
        return new LineBounds(start, next - (kind == LineEnding.CrLf ? 2 : 1) * _unit, kind);
    }

    /// <summary>Fills <paramref name="bounds"/> with consecutive lines, faster than repeated lookups.</summary>
    public void GetBounds(int firstLine, Span<LineBounds> bounds)
    {
        if (bounds.IsEmpty) return;
        ArgumentOutOfRangeException.ThrowIfNegative(firstLine);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(firstLine + (long)bounds.Length, LineCount);

        long start = firstLine == 0 ? _contentStart : GetEntry(firstLine - 1).NextLineStart;
        int total = _firstEntry[^1];
        int block = firstLine < total ? FindBlock(firstLine) : 0;
        int position = firstLine < total ? firstLine - _firstEntry[block] : 0;

        for (int i = 0; i < bounds.Length; i++)
        {
            if (firstLine + i == total)
            {
                bounds[i] = new LineBounds(start, _end, LineEnding.None);
                return;
            }

            while (position == _blocks[block].Length)
            {
                block++;
                position = 0;
            }

            uint entry = _blocks[block][position++];
            long next = _contentStart + (long)block * _blockSize + (entry & OffsetMask);
            var kind = (LineEnding)(entry >> KindShift);
            bounds[i] = new LineBounds(start, next - (kind == LineEnding.CrLf ? 2 : 1) * _unit, kind);
            start = next;
        }
    }

    private (long NextLineStart, LineEnding Kind) GetEntry(int entryIndex)
    {
        int block = FindBlock(entryIndex);
        uint entry = _blocks[block][entryIndex - _firstEntry[block]];
        return (_contentStart + (long)block * _blockSize + (entry & OffsetMask), (LineEnding)(entry >> KindShift));
    }

    private int FindBlock(int entryIndex)
    {
        // The last block whose first entry is <= entryIndex. Blocks without terminators repeat the same value.
        int low = 0, high = _blocks.Length - 1;
        while (low < high)
        {
            int middle = (low + high + 1) >>> 1;
            if (_firstEntry[middle] <= entryIndex) low = middle;
            else high = middle - 1;
        }

        return low;
    }

    internal static LineIndex Build(
        ByteSource source, TextFormat format, int blockSize, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        int unit = format.CodeUnitSize;
        long contentStart = format.ByteOrderMark.Length;
        long end = source.Length;
        long scanLength = (end - contentStart) / unit * unit;
        int blockCount = checked((int)Math.Max(1, (scanLength + blockSize - 1) / blockSize));

        var blocks = new uint[blockCount][];
        var kinds = new long[4];
        int done = 0;

        Parallelism.For(blockCount, cancellationToken, (block, _) =>
        {
            long offset = block * blockSize;
            int size = (int)Math.Min(blockSize, scanLength - offset);

            // One extra code unit shows whether a trailing CR is followed by LF; one before, whether a leading LF follows CR.
            int before = block == 0 ? 0 : unit;
            int after = offset + size < scanLength ? unit : 0;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(before + size + after);
            try
            {
                var bytes = buffer.AsSpan(0, before + size + after);
                source.Read(contentStart + offset - before, bytes);

                Span<long> localKinds = stackalloc long[4];
                blocks[block] = unit switch
                {
                    1 => Scan<byte>(bytes, before, size, (byte)'\r', (byte)'\n', unit, localKinds),
                    2 => Scan(MemoryMarshal.Cast<byte, ushort>(bytes), before / 2, size / 2,
                        ToFileOrder((ushort)'\r', format), ToFileOrder((ushort)'\n', format), unit, localKinds),
                    _ => Scan(MemoryMarshal.Cast<byte, uint>(bytes), before / 4, size / 4,
                        ToFileOrder((uint)'\r', format), ToFileOrder((uint)'\n', format), unit, localKinds),
                };

                for (int i = 0; i < 4; i++) Interlocked.Add(ref kinds[i], localKinds[i]);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            progress?.Report((double)Interlocked.Increment(ref done) / blockCount);
        });

        var firstEntry = new int[blockCount + 1];
        long total = 0;
        for (int i = 0; i < blockCount; i++)
        {
            total += blocks[i].Length;
            if (total >= int.MaxValue) throw new NotSupportedException("Files with more than 2 billion lines are not supported.");
            firstEntry[i + 1] = (int)total;
        }

        return new LineIndex(blocks, firstEntry, unit, blockSize, contentStart, end, kinds);
    }

    private static T ToFileOrder<T>(T value, TextFormat format) where T : IBinaryInteger<T>
    {
        if (format.IsBigEndian == !BitConverter.IsLittleEndian) return value;
        Span<byte> bytes = stackalloc byte[value.GetByteCount()];
        value.WriteBigEndian(bytes);
        return T.ReadLittleEndian(bytes, isUnsigned: true);
    }

    private static uint[] Scan<T>(ReadOnlySpan<T> data, int first, int count, T cr, T lf, int unit, Span<long> kinds)
        where T : unmanaged, IEquatable<T>
    {
        var entries = new List<uint>(Math.Max(16, count / 64));
        int position = first;
        int limit = first + count;

        // The LF of a CRLF split across blocks was already recorded by the previous block.
        if (first > 0 && count > 0 && data[first].Equals(lf) && data[first - 1].Equals(cr)) position++;

        while (position < limit)
        {
            int found = data[position..limit].IndexOfAny(cr, lf);
            if (found < 0) break;
            position += found;

            LineEnding kind;
            if (data[position].Equals(lf))
            {
                kind = LineEnding.Lf;
                position += 1;
            }
            else if (position + 1 < data.Length && data[position + 1].Equals(lf))
            {
                kind = LineEnding.CrLf;
                position += 2;
            }
            else
            {
                kind = LineEnding.Cr;
                position += 1;
            }

            kinds[(int)kind]++;
            entries.Add((uint)((position - first) * unit) | ((uint)kind << KindShift));
        }

        return entries.ToArray();
    }
}
