using System.Collections.Immutable;
using System.IO.Hashing;
using System.Security.Cryptography;
using ICompare.Core.Text;

namespace ICompare.Core.Diff;

/// <summary>Finds the differing lines of two documents.</summary>
public static class TextComparer
{
    private const int CompareBlockSize = 1024 * 1024;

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

        var sources = left.Pieces.Concat(right.Pieces).Select(piece => piece.Source).Distinct().ToList();
        bool raw = options.ComparesTextExactly && sources.All(source => source.Format.CodePage == sources[0].Format.CodePage);

        // A fresh seed per run keeps crafted files from provoking hash collisions.
        long seed = BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8));
        var hashes = new Dictionary<TextSource, ulong[]>();
        foreach (var source in sources)
        {
            int finished = hashes.Count;
            hashes[source] = LineHasher.HashLines(source, options, raw, seed,
                part => progress?.Report(0.8 * (finished + part) / sources.Count), cancellationToken);
        }

        var leftHashes = Assemble(left, hashes, options);
        var rightHashes = Assemble(right, hashes, options);
        hashes.Clear();

        var hunks = SequenceDiffer.Diff(leftHashes, rightHashes, cancellationToken);
        progress?.Report(0.9);
        HunkSlider.Slide(hunks, leftHashes, rightHashes, left, right, cancellationToken);
        hunks = HunkSlider.Split(hunks, leftHashes, rightHashes, left, right, cancellationToken);
        hunks = LineVerifier.SplitFalseMatches(left, right, hunks, options, raw, cancellationToken);
        progress?.Report(0.95);
        var alignments = LineAligner.Align(left, right, hunks, cancellationToken);
        progress?.Report(1);
        return new TextDiff([.. hunks], alignments, isIdentical: false);
    }

    /// <summary>Puts the line hashes of each piece in document order.</summary>
    private static ulong[] Assemble(TextDocument document, Dictionary<TextSource, ulong[]> hashes, CompareOptions options)
    {
        if (document.IsOriginal && options.IgnoreLineEndings) return hashes[document.Primary];

        var result = new ulong[document.LineCount];
        for (int i = 0; i < document.Pieces.Length; i++)
        {
            var piece = document.Pieces[i];
            int firstLine = document.GetPieceFirstLine(i);
            var target = result.AsSpan(firstLine, piece.Count);
            hashes[piece.Source].AsSpan(piece.FirstLine, piece.Count).CopyTo(target);
            if (options.IgnoreLineEndings) continue;

            var bounds = new LineBounds[Math.Min(4096, piece.Count)];
            for (int start = 0; start < piece.Count; start += bounds.Length)
            {
                var batch = bounds.AsSpan(0, Math.Min(bounds.Length, piece.Count - start));
                piece.Source.Lines.GetBounds(piece.FirstLine + start, batch);
                for (int j = 0; j < batch.Length; j++)
                {
                    target[start + j] ^= (ulong)document.ResolveEnding(firstLine + start + j, piece, batch[j].Ending) * 0x9E3779B97F4A7C15UL;
                }
            }
        }

        return result;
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
