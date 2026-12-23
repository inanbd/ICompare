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
        TextDocument document, CompareOptions options, bool raw, long seed, Action<double>? progress, CancellationToken cancellationToken)
    {
        var hashes = new ulong[document.LineCount];
        var chunks = LineChunk.Split(document);
        int done = 0;

        Parallelism.ForEach(
            chunks,
            cancellationToken,
            () => (Readers: new LineReaders(options), Bounds: new LineBounds[BatchSize]),
            (chunk, worker) =>
            {
                var reader = worker.Readers.Get(chunk.Piece.Source, chunk.FirstLine, chunk.Count);
                for (int start = 0; start < chunk.Count; start += BatchSize)
                {
                    var bounds = worker.Bounds.AsSpan(0, Math.Min(BatchSize, chunk.Count - start));
                    chunk.Piece.Source.Lines.GetBounds(chunk.FirstLine + start, bounds);
                    for (int i = 0; i < bounds.Length; i++)
                    {
                        int line = chunk.DocumentLine + start + i;
                        ulong hash = HashLine(reader, bounds[i], raw, seed);
                        if (!options.IgnoreLineEndings)
                        {
                            hash ^= (ulong)document.ResolveEnding(line, chunk.Piece, bounds[i].Ending) * 0x9E3779B97F4A7C15UL;
                        }

                        hashes[line] = hash;
                    }
                }

                progress?.Invoke((double)Interlocked.Increment(ref done) / chunks.Count);
            },
            worker => worker.Readers.Dispose());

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
