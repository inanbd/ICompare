using System.Buffers;
using System.Text;

namespace ICompare.Core.Text;

/// <summary>Thrown when copied text contains characters that the target file's encoding cannot store.</summary>
public sealed class UnrepresentableTextException(int line, string encodingName, Exception inner)
    : IOException($"Line {line + 1:N0} contains characters that cannot be saved as {encodingName}.", inner)
{
    /// <summary>Zero-based line number.</summary>
    public int Line { get; } = line;
}

/// <summary>Writes documents to disk, copying unchanged parts byte for byte.</summary>
public static class TextDocumentWriter
{
    private const int BufferSize = 1024 * 1024;

    /// <summary>
    /// Saves to a temporary file next to <paramref name="path"/> and then swaps it in, so a failure never
    /// leaves a half-written file behind.
    /// </summary>
    public static void Save(TextDocument document, string path, TextFormat? format = null, CancellationToken cancellationToken = default)
    {
        // Follow symbolic links so that the link itself is not replaced by a regular file.
        string target = File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? Path.GetFullPath(path);
        string temporary = Path.Combine(Path.GetDirectoryName(target)!, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize))
            {
                Write(document, stream, format, cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            // Checked last, so that a change made while the file was being written is noticed too.
            if (!document.IsIntact)
            {
                throw new SourceChangedException("One of the files was modified by another program. Reload the comparison before saving.");
            }

            if (File.Exists(target)) Replace(temporary, target);
            else File.Move(temporary, target);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    public static void Write(TextDocument document, Stream stream, TextFormat? format = null, CancellationToken cancellationToken = default)
    {
        format ??= document.Primary.Format;
        stream.Write(format.ByteOrderMark);

        var endings = new byte[4][];
        for (int i = 0; i < endings.Length; i++) endings[i] = format.GetLineEndingBytes((LineEnding)i);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            for (int i = 0; i < document.Pieces.Length; i++)
            {
                WritePiece(document, i, stream, format, endings, buffer, cancellationToken);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void WritePiece(
        TextDocument document, int index, Stream stream, TextFormat format, byte[][] endings, byte[] buffer,
        CancellationToken cancellationToken)
    {
        var piece = document.Pieces[index];
        var source = piece.Source;
        var lines = source.Lines;
        int documentLine = document.GetPieceFirstLine(index);
        int line = piece.FirstLine;
        int end = piece.FirstLine + piece.Count;
        bool sameEncoding = source.Format.CodePage == format.CodePage;
        bool keepsEndings = !piece.AdoptEnding || (!lines.HasMixedEndings && lines.DominantEnding == document.DefaultEnding);

        if (sameEncoding && keepsEndings)
        {
            // Everything but the last line can be copied in one go, terminators included.
            int bulkEnd = end - 1;
            if (bulkEnd > line)
            {
                long start = lines.GetBounds(line).Start;
                CopyBytes(source.Bytes, start, lines.GetBounds(bulkEnd).Start, stream, buffer, cancellationToken);
                documentLine += bulkEnd - line;
                line = bulkEnd;
            }
        }

        Transcoder? transcoder = sameEncoding ? null : new Transcoder(source.Format, format);
        for (; line < end; line++, documentLine++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bounds = lines.GetBounds(line);
            if (transcoder is null)
            {
                CopyBytes(source.Bytes, bounds.Start, bounds.End, stream, buffer, cancellationToken);
            }
            else
            {
                try
                {
                    transcoder.Copy(source.Bytes, bounds, stream, buffer);
                }
                catch (Exception e) when (e is EncoderFallbackException or DecoderFallbackException)
                {
                    throw new UnrepresentableTextException(documentLine, format.DisplayName, e);
                }
            }

            stream.Write(endings[(int)document.ResolveEnding(documentLine, piece, bounds.Ending)]);
        }
    }

    private static void CopyBytes(
        ByteSource source, long start, long end, Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        while (start < end)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var chunk = buffer.AsSpan(0, (int)Math.Min(buffer.Length, end - start));
            source.Read(start, chunk);
            stream.Write(chunk);
            start += chunk.Length;
        }
    }

    private static void Replace(string temporary, string target)
    {
        try
        {
            // Keeps the target's permissions, attributes and creation time.
            File.Replace(temporary, target, null, ignoreMetadataErrors: true);
        }
        catch (Exception e) when (e is PlatformNotSupportedException or IOException && File.Exists(temporary))
        {
            // Some network and FAT volumes do not support replacing.
            File.Move(temporary, target, overwrite: true);
        }
    }

    /// <summary>Converts between encodings and fails instead of substituting characters.</summary>
    private sealed class Transcoder(TextFormat from, TextFormat to)
    {
        private readonly Decoder _decoder = Strict(from).GetDecoder();
        private readonly Encoder _encoder = Strict(to).GetEncoder();
        private readonly char[] _chars = new char[from.Encoding.GetMaxCharCount(BufferSize)];
        private byte[] _bytes = [];

        public void Copy(ByteSource source, in LineBounds line, Stream stream, byte[] buffer)
        {
            _decoder.Reset();
            _encoder.Reset();
            for (long position = line.Start; position < line.End;)
            {
                var chunk = buffer.AsSpan(0, (int)Math.Min(BufferSize, line.End - position));
                source.Read(position, chunk);
                position += chunk.Length;
                bool last = position == line.End;

                int chars = _decoder.GetChars(chunk, _chars, last);
                int needed = to.Encoding.GetMaxByteCount(chars);
                if (_bytes.Length < needed) _bytes = new byte[needed];
                int bytes = _encoder.GetBytes(_chars.AsSpan(0, chars), _bytes, last);
                stream.Write(_bytes, 0, bytes);
            }
        }

        private static Encoding Strict(TextFormat format)
        {
            var encoding = (Encoding)format.Encoding.Clone();
            encoding.EncoderFallback = EncoderFallback.ExceptionFallback;
            encoding.DecoderFallback = DecoderFallback.ExceptionFallback;
            return encoding;
        }
    }
}
