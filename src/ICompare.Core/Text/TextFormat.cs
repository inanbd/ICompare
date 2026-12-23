using System.Text;

namespace ICompare.Core.Text;

/// <summary>How a line is terminated. Values are stored in two bits by <see cref="LineIndex"/>.</summary>
public enum LineEnding : byte
{
    /// <summary>The last line of a file, which has no terminator.</summary>
    None = 0,
    Lf = 1,
    CrLf = 2,
    Cr = 3,
}

/// <summary>A text encoding plus whether the file starts with a byte order mark.</summary>
public sealed record TextFormat
{
    public TextFormat(Encoding encoding, bool hasByteOrderMark)
    {
        Encoding = encoding;
        HasByteOrderMark = hasByteOrderMark;
        CodeUnitSize = encoding.CodePage switch
        {
            1200 or 1201 => 2,
            12000 or 12001 => 4,
            _ => 1,
        };
    }

    public static TextFormat Utf8 { get; } = new(new UTF8Encoding(false), false);
    public static TextFormat Utf8Bom { get; } = new(new UTF8Encoding(true), true);
    public static TextFormat Utf16LittleEndian { get; } = new(new UnicodeEncoding(false, true), true);
    public static TextFormat Utf16BigEndian { get; } = new(new UnicodeEncoding(true, true), true);
    public static TextFormat Utf32LittleEndian { get; } = new(new UTF32Encoding(false, true), true);
    public static TextFormat Utf32BigEndian { get; } = new(new UTF32Encoding(true, true), true);
    public static TextFormat Windows1252 { get; } = new(CodePagesEncodingProvider.Instance.GetEncoding(1252)!, false);

    public Encoding Encoding { get; }

    public bool HasByteOrderMark { get; }

    /// <summary>Bytes per code unit: 1, 2 or 4.</summary>
    public int CodeUnitSize { get; }

    public int CodePage => Encoding.CodePage;

    public bool IsBigEndian => CodePage is 1201 or 12001;

    public ReadOnlySpan<byte> ByteOrderMark => HasByteOrderMark ? Encoding.Preamble : default;

    public string DisplayName => CodePage switch
    {
        65001 => HasByteOrderMark ? "UTF-8 BOM" : "UTF-8",
        1200 => "UTF-16 LE",
        1201 => "UTF-16 BE",
        12000 => "UTF-32 LE",
        12001 => "UTF-32 BE",
        1252 => "Windows-1252",
        _ => Encoding.WebName,
    };

    /// <summary>The same encoding, but failing on characters it cannot represent instead of replacing them.</summary>
    internal Encoding CreateStrictEncoding()
    {
        var encoding = (Encoding)Encoding.Clone();
        encoding.EncoderFallback = EncoderFallback.ExceptionFallback;
        encoding.DecoderFallback = DecoderFallback.ExceptionFallback;
        return encoding;
    }

    internal bool CanEncode(string text)
    {
        try
        {
            CreateStrictEncoding().GetByteCount(text);
            return true;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    public byte[] GetLineEndingBytes(LineEnding ending) => Encoding.GetBytes(ending switch
    {
        LineEnding.Lf => "\n",
        LineEnding.CrLf => "\r\n",
        LineEnding.Cr => "\r",
        _ => "",
    });
}
