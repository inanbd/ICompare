using System.Buffers;
using System.Text;
using System.Text.Unicode;

namespace ICompare.Core.Text;

/// <summary>An immutable text file that is indexed by line but not loaded into memory.</summary>
public sealed class TextSource : IDisposable
{
    private TextSource(ByteSource bytes, TextFormat format, LineIndex lines, bool looksBinary, string? path)
    {
        Bytes = bytes;
        Format = format;
        Lines = lines;
        LooksBinary = looksBinary;
        Path = path;
    }

    public ByteSource Bytes { get; }
    public TextFormat Format { get; }
    public LineIndex Lines { get; }

    /// <summary>True if the start of the file contains zero bytes that UTF-16 does not explain.</summary>
    public bool LooksBinary { get; }

    /// <summary>The full path, <see cref="NoFile.Path"/>, or null for text that did not come from a file.</summary>
    public string? Path { get; }

    public int LineCount => Lines.LineCount;

    public static Task<TextSource> OpenAsync(
        string path, TextFormat? format = null, IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            if (NoFile.Is(path)) return Open(new MemoryByteSource(default), format, NoFile.Path, progress, cancellationToken);
            var bytes = new FileByteSource(path, cancellationToken);
            return Open(bytes, format, bytes.Path, progress, cancellationToken);
        }, cancellationToken);

    public static TextSource FromBytes(ReadOnlyMemory<byte> data, TextFormat? format = null) =>
        Open(new MemoryByteSource(data), format, null, null, default);

    public static TextSource FromString(string text) => FromBytes(Encoding.UTF8.GetBytes(text), TextFormat.Utf8);

    /// <summary>Opens a source and takes ownership of <paramref name="bytes"/>, even on failure.</summary>
    internal static TextSource Open(
        ByteSource bytes, TextFormat? format, string? path, IProgress<double>? progress, CancellationToken cancellationToken,
        int blockSize = LineIndex.DefaultBlockSize)
    {
        try
        {
            var sample = new byte[Math.Min(bytes.Length, EncodingDetector.SampleSize)];
            bytes.Read(0, sample);
            var (detected, looksBinary) = EncodingDetector.Detect(sample);

            // A forced format must not claim a byte order mark that the file does not have.
            if (format is not null && format.HasByteOrderMark && !sample.AsSpan().StartsWith(format.ByteOrderMark))
            {
                format = new TextFormat(format.Encoding, false);
            }

            var actual = format ?? detected;
            var lines = LineIndex.Build(bytes, actual, blockSize, progress, cancellationToken);

            // CR and LF have the same bytes in UTF-8 and Windows-1252, so the index stays valid after this switch.
            if (format is null && ReferenceEquals(detected, TextFormat.Utf8) && !IsValidUtf8(bytes, lines, cancellationToken))
            {
                actual = TextFormat.Windows1252;
            }

            return new TextSource(bytes, actual, lines, looksBinary, path);
        }
        catch
        {
            bytes.Dispose();
            throw;
        }
    }

    /// <summary>Decodes one line. At most <paramref name="maxBytes"/> bytes are read, to keep huge lines displayable.</summary>
    public string GetLineText(int line, int maxBytes = int.MaxValue)
    {
        var bounds = Lines.GetBounds(line);
        int length = (int)Math.Min(bounds.Length, Math.Min(maxBytes, Array.MaxLength));
        if (length == 0) return "";

        byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            Bytes.Read(bounds.Start, buffer.AsSpan(0, length));
            if (length == bounds.Length) return Format.Encoding.GetString(buffer, 0, length);

            // A cut line may end inside a character; a decoder that is not flushed drops the partial tail.
            var decoder = Format.Encoding.GetDecoder();
            var chars = new char[Format.Encoding.GetMaxCharCount(length)];
            return new string(chars, 0, decoder.GetChars(buffer.AsSpan(0, length), chars, flush: false));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void Dispose() => Bytes.Dispose();

    private static bool IsValidUtf8(ByteSource source, LineIndex lines, CancellationToken cancellationToken)
    {
        // Blocks are cut at arbitrary bytes, so each task first skips the continuation bytes that belong to the
        // previous block and reads three bytes past its end to finish its last character.
        long length = source.Length;
        bool valid = true;
        Parallelism.For(lines.BlockCount, cancellationToken, (block, state) =>
        {
            long offset = block * lines.BlockSize;
            int size = (int)Math.Min(lines.BlockSize, length - offset);
            int available = (int)Math.Min(size + 3L, length - offset);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(available);
            try
            {
                var bytes = buffer.AsSpan(0, available);
                source.Read(offset, bytes);

                int start = 0;
                if (block > 0)
                {
                    while (start < 3 && start < size && IsContinuation(bytes[start])) start++;
                }

                int end = size;
                while (end < available && IsContinuation(bytes[end])) end++;

                if (!Utf8.IsValid(bytes[start..end]))
                {
                    Volatile.Write(ref valid, false);
                    state.Stop();
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        });
        return valid;

        static bool IsContinuation(byte value) => (value & 0xC0) == 0x80;
    }
}
