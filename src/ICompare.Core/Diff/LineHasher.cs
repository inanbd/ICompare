using System.IO.Hashing;
using System.Runtime.InteropServices;
using ICompare.Core.Text;

namespace ICompare.Core.Diff;

/// <summary>Computes one 64-bit hash per line, in parallel.</summary>
internal static class LineHasher
{
    private const int BatchSize = 1024;

    /// <param name="raw">Hash bytes instead of characters. Only valid if every compared source has the same encoding.</param>
    public static ulong[] HashLines(
        TextSource source, CompareOptions options, bool raw, long seed, Action<double>? progress, CancellationToken cancellationToken)
    {
        var lines = source.Lines;
        var hashes = new ulong[lines.LineCount];
        int done = 0;

        Parallel.For(0, lines.BlockCount, new ParallelOptions { CancellationToken = cancellationToken }, block =>
        {
            var (first, end) = lines.GetBlockLines(block);
            using var reader = new LineReader(source, options);
            var bounds = new LineBounds[Math.Min(BatchSize, end - first)];
            for (int batch = first; batch < end; batch += BatchSize)
            {
                var current = bounds.AsSpan(0, Math.Min(BatchSize, end - batch));
                lines.GetBounds(batch, current);
                for (int i = 0; i < current.Length; i++)
                {
                    hashes[batch + i] = HashLine(reader, current[i], raw, seed);
                }
            }

            progress?.Invoke((double)Interlocked.Increment(ref done) / lines.BlockCount);
        });

        return hashes;
    }

    private static ulong HashLine(LineReader reader, in LineBounds line, bool raw, long seed)
    {
        if (LineReader.FitsWindow(line))
        {
            return XxHash3.HashToUInt64(raw ? reader.GetBytes(line) : MemoryMarshal.AsBytes(reader.GetNormalized(line)), seed);
        }

        var hash = new XxHash3(seed);
        reader.AppendTo(hash, line, raw);
        return hash.GetCurrentHashAsUInt64();
    }
}
