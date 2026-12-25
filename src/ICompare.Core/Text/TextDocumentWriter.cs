using System.Buffers;
using System.Text;
using ICompare.Core.Servers;

namespace ICompare.Core.Text;

/// <summary>Thrown when copied text contains characters that the target file's encoding cannot store.</summary>
public sealed class UnrepresentableTextException(int line, string encodingName, Exception inner)
    : IOException($"Line {line + 1:N0} contains characters that cannot be saved as {encodingName}.", inner)
{
    /// <summary>Zero-based line number.</summary>
    public int Line { get; } = line;
}

/// <summary>Writes documents to disk or to a server, copying unchanged parts byte for byte.</summary>
public static class TextDocumentWriter
{
    private const int BufferSize = 1024 * 1024;
    private const string Outdated = "One of the files was modified by another program. Reload the comparison before saving.";

    /// <summary>
    /// Saves to a temporary file next to <paramref name="path"/> and then swaps it in, so a failure never
    /// leaves a half-written file behind.
    /// </summary>
    public static void Save(TextDocument document, string path, TextFormat? format = null, CancellationToken cancellationToken = default)
    {
        if (AnyPath.IsInArchive(path)) throw new IOException("Files in archives cannot be changed. Choose a place outside the archive.");
        if (ServerPath.Is(path))
        {
            SaveOnServer(document, ServerPath.Parse(path), format, cancellationToken);
            return;
        }

        // Follow symbolic links so that the link itself is not replaced by a regular file.
        var file = new FileInfo(path);
        string target = file.LinkTarget is null ? file.FullName : file.ResolveLinkTarget(returnFinalTarget: true)!.FullName;
        string temporary = Path.Combine(Path.GetDirectoryName(target)!, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize))
            {
                Write(document, stream, format, cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            // Checked last, so that a change made while the file was being written is noticed too.
            if (!document.IsIntact) throw new SourceChangedException(Outdated);

            if (File.Exists(target)) FileReplacer.Replace(temporary, target);
            else File.Move(temporary, target);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    /// <summary>Writes the whole file here before it is sent, so that problems with the text show up before the server has anything.</summary>
    private static void SaveOnServer(TextDocument document, ServerPath path, TextFormat? format, CancellationToken cancellationToken)
    {
        var connection = ServerPool.Connect(path, true, cancellationToken);
        string target = connection.Resolve(path.Path, cancellationToken);
        bool exists = connection.ReadDetails(target, false, cancellationToken) is not null;

        // Follow symbolic links here too.
        if (exists) target = connection.GetRealPath(target, cancellationToken);
        using var contents = new FileStream(
            Path.Combine(Path.GetTempPath(), $"icompare-{Guid.NewGuid():N}.tmp"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, BufferSize, FileOptions.DeleteOnClose);
        Write(document, contents, format, cancellationToken);
        contents.Position = 0;
        if (!document.IsIntact) throw new SourceChangedException(Outdated);

        string temporary = connection.GetTemporaryPath(target);
        try
        {
            using var transfer = Transfer.StartUpload(target, contents.Length);
            connection.Create(temporary, contents, contents.Length, exists ? target : null, null, transfer.Add, cancellationToken);
            if (connection.ReadDetails(temporary, false, cancellationToken)?.Size != contents.Length) throw new IOException($"'{path}' was not saved completely.");
            if (exists) connection.Replace(temporary, target, cancellationToken);
            else connection.Move(temporary, target, cancellationToken);
        }
        catch
        {
            connection.TryDeleteFile(temporary);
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

    /// <summary>Converts between encodings and fails instead of substituting characters.</summary>
    private sealed class Transcoder(TextFormat from, TextFormat to)
    {
        private readonly Decoder _decoder = from.CreateStrictEncoding().GetDecoder();
        private readonly Encoder _encoder = to.CreateStrictEncoding().GetEncoder();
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
    }
}
