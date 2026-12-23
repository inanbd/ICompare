namespace ICompare.Core.Text;

/// <summary>Guesses a file's encoding from its first bytes.</summary>
internal static class EncodingDetector
{
    public const int SampleSize = 64 * 1024;

    /// <summary>
    /// Returns the format suggested by <paramref name="sample"/>. UTF-8 without a byte order mark is only
    /// provisional: the caller must validate the whole file and fall back to a single-byte encoding.
    /// </summary>
    public static (TextFormat Format, bool LooksBinary) Detect(ReadOnlySpan<byte> sample)
    {
        // UTF-32 LE must be tested before UTF-16 LE because its mark starts with the same two bytes.
        if (sample.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE, 0, 0])) return (TextFormat.Utf32LittleEndian, false);
        if (sample.StartsWith((ReadOnlySpan<byte>)[0, 0, 0xFE, 0xFF])) return (TextFormat.Utf32BigEndian, false);
        if (sample.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) return (TextFormat.Utf8Bom, false);
        if (sample.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])) return (TextFormat.Utf16LittleEndian, false);
        if (sample.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF])) return (TextFormat.Utf16BigEndian, false);

        int evenZeros = 0, oddZeros = 0;
        for (int i = 0; i < sample.Length; i++)
        {
            if (sample[i] == 0)
            {
                if ((i & 1) == 0) evenZeros++;
                else oddZeros++;
            }
        }

        if (evenZeros + oddZeros == 0) return (TextFormat.Utf8, false);

        // Mostly-Latin UTF-16 without a mark has zeros in almost every high byte and nowhere else.
        int pairs = sample.Length / 2;
        if (pairs >= 2)
        {
            if (oddZeros > pairs * 0.4 && evenZeros < pairs * 0.05)
                return (new TextFormat(TextFormat.Utf16LittleEndian.Encoding, false), false);
            if (evenZeros > pairs * 0.4 && oddZeros < pairs * 0.05)
                return (new TextFormat(TextFormat.Utf16BigEndian.Encoding, false), false);
        }

        return (TextFormat.Utf8, true);
    }
}
