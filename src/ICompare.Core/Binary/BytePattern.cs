using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using ICompare.Core.Text;

namespace ICompare.Core.Binary;

/// <summary>Bytes to search for.</summary>
public sealed class BytePattern
{
    private const int BlockSize = 1024 * 1024;

    private BytePattern(params ImmutableArray<byte[]> alternatives) => Alternatives = alternatives;

    /// <summary>Different ways to write the same thing. Finding any of them is a match.</summary>
    internal ImmutableArray<byte[]> Alternatives { get; }

    /// <summary>Reads bytes like "4D 5A", "4d5a" or "0x4D, 0x5A". Returns null if the text is something else.</summary>
    public static BytePattern? FromHex(string text)
    {
        var digits = new StringBuilder();
        foreach (string part in text.Split([' ', ',', ';', '-', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string bytes = part.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? part[2..] : part;

            // A single digit is fine where the bytes are separated.
            if (bytes.Length % 2 == 1) bytes = "0" + bytes;
            digits.Append(bytes);
        }

        string hex = digits.ToString();
        return hex.Length > 0 && hex.All(char.IsAsciiHexDigit) ? new BytePattern(Convert.FromHexString(hex)) : null;
    }

    /// <summary>Finds text that is stored as UTF-8 or as UTF-16. Returns null for an empty text.</summary>
    public static BytePattern? FromText(string text) =>
        text.Length == 0 ? null : new BytePattern(Encoding.UTF8.GetBytes(text), Encoding.Unicode.GetBytes(text));

    /// <summary>Reads an offset, which is hexadecimal as on screen. Returns null if the text is not a number.</summary>
    public static long? ParseOffset(string text)
    {
        string digits = text.Trim().Replace(" ", "");
        if (digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) digits = digits[2..];
        if (digits.EndsWith('h') || digits.EndsWith('H')) digits = digits[..^1];
        return long.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long offset) && offset >= 0 ? offset : null;
    }

    /// <summary>The first match that starts at or after <paramref name="start"/> and before <paramref name="end"/>.</summary>
    internal (long Offset, int Length)? FindFirst(ByteSource source, long start, long end, Action<long>? read, CancellationToken cancellationToken)
    {
        int overlap = Alternatives.Max(bytes => bytes.Length) - 1;
        var buffer = new byte[BlockSize + overlap];
        for (long offset = start; offset < end; offset += BlockSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = (int)Math.Min(BlockSize, end - offset);
            var block = Load(source, buffer, offset, count + overlap);
            (int Index, int Length)? first = null;
            foreach (byte[] bytes in Alternatives)
            {
                int index = block.IndexOf(bytes);
                if (index >= 0 && index < count && !(index >= first?.Index)) first = (index, bytes.Length);
            }

            if (first is { } match) return (offset + match.Index, match.Length);
            read?.Invoke(count);
        }

        return null;
    }

    /// <summary>The last match that starts at or after <paramref name="start"/> and before <paramref name="end"/>.</summary>
    internal (long Offset, int Length)? FindLast(ByteSource source, long start, long end, Action<long>? read, CancellationToken cancellationToken)
    {
        int overlap = Alternatives.Max(bytes => bytes.Length) - 1;
        var buffer = new byte[BlockSize + overlap];
        for (long blockEnd = end; blockEnd > start; blockEnd -= BlockSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long offset = Math.Max(start, blockEnd - BlockSize);
            int count = (int)(blockEnd - offset);
            var block = Load(source, buffer, offset, count + overlap);
            (int Index, int Length)? last = null;
            foreach (byte[] bytes in Alternatives)
            {
                // A match may go on after the block, but has to start in it.
                int index = block[..Math.Min(block.Length, count + bytes.Length - 1)].LastIndexOf(bytes);
                if (index >= 0 && !(index <= last?.Index)) last = (index, bytes.Length);
            }

            if (last is { } match) return (offset + match.Index, match.Length);
            read?.Invoke(count);
        }

        return null;
    }

    private static ReadOnlySpan<byte> Load(ByteSource source, byte[] buffer, long offset, int count)
    {
        var block = buffer.AsSpan(0, (int)Math.Min(count, source.Length - offset));
        source.Read(offset, block);
        return block;
    }
}
