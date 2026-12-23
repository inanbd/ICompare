using System.Text;
using ICompare.Core.Text;

namespace ICompare.Core.Tests;

public class LineIndexTests
{
    public static TheoryData<string> Formats => ["utf-8", "utf-8-bom", "utf-16le", "utf-16be", "utf-32le", "utf-32be", "1252"];

    private static TextFormat Format(string name) => name switch
    {
        "utf-8" => TextFormat.Utf8,
        "utf-8-bom" => TextFormat.Utf8Bom,
        "utf-16le" => TextFormat.Utf16LittleEndian,
        "utf-16be" => TextFormat.Utf16BigEndian,
        "utf-32le" => TextFormat.Utf32LittleEndian,
        "utf-32be" => TextFormat.Utf32BigEndian,
        _ => TextFormat.Windows1252,
    };

    internal static TextSource Open(byte[] bytes, int blockSize, TextFormat? format = null) =>
        TextSource.Open(new MemoryByteSource(bytes), format, null, null, default, blockSize);

    [Theory]
    [MemberData(nameof(Formats))]
    public void MatchesNaiveSplitForEveryBlockSize(string name)
    {
        var format = Format(name);
        var random = new Random(1);
        for (int round = 0; round < 400; round++)
        {
            // Few distinct characters, so that every CR/LF combination lands on a block boundary.
            string text = string.Concat(Enumerable.Range(0, random.Next(0, 40)).Select(_ => "\r\n\r\naéb"[random.Next(7)]));
            byte[] bytes = [.. format.ByteOrderMark, .. format.Encoding.GetBytes(text)];
            using var source = Open(bytes, 4 * random.Next(1, 5), format);

            var expected = NaiveSplit(text);
            Assert.Equal(expected.Count, source.LineCount);
            var bulk = new LineBounds[expected.Count];
            source.Lines.GetBounds(0, bulk);
            for (int i = 0; i < expected.Count; i++)
            {
                Assert.Equal(expected[i].Text, source.GetLineText(i));
                Assert.Equal(expected[i].Ending, source.Lines.GetBounds(i).Ending);
                Assert.Equal(source.Lines.GetBounds(i), bulk[i]);
            }

            int first = random.Next(expected.Count + 1);
            var part = new LineBounds[random.Next(expected.Count - first + 1)];
            source.Lines.GetBounds(first, part);
            Assert.Equal(bulk[first..(first + part.Length)], part);

            Assert.Equal(expected.Count(l => l.Ending == LineEnding.CrLf), source.Lines.CrLfCount);
        }
    }

    [Theory]
    [InlineData("", 1)]
    [InlineData("a", 1)]
    [InlineData("a\n", 2)]
    [InlineData("\n", 2)]
    [InlineData("a\r\nb", 2)]
    public void CountsLinesLikeAnEditor(string text, int expected) =>
        Assert.Equal(expected, TextSource.FromString(text).LineCount);

    [Fact]
    public void DetectsEncodings()
    {
        string text = "Hello wörld\nsecond line\n";
        Assert.Equal("UTF-8", Detect(Encoding.UTF8.GetBytes(text)));
        Assert.Equal("UTF-8 BOM", Detect([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(text)]));
        Assert.Equal("Windows-1252", Detect(TextFormat.Windows1252.Encoding.GetBytes(text)));
        Assert.Equal("UTF-16 LE", Detect([0xFF, 0xFE, .. Encoding.Unicode.GetBytes(text)]));
        Assert.Equal("UTF-16 LE", Detect(Encoding.Unicode.GetBytes(text)));
        Assert.Equal("UTF-16 BE", Detect(Encoding.BigEndianUnicode.GetBytes(text)));
        Assert.Equal("UTF-32 LE", Detect([0xFF, 0xFE, 0, 0, .. Encoding.UTF32.GetBytes(text)]));
        Assert.True(TextSource.FromBytes(new byte[] { 1, 0, 0, 0, 0, 7, 9, 200 }).LooksBinary);

        static string Detect(byte[] bytes) => TextSource.FromBytes(bytes).Format.DisplayName;
    }

    [Fact]
    public void ValidatesUtf8AcrossBlockBoundaries()
    {
        var random = new Random(2);
        string[] characters = ["a", "é", "€", "😀", "\n"];
        for (int round = 0; round < 2000; round++)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 20).Select(_ => characters[random.Next(5)])));
            if (round % 2 == 1) bytes[random.Next(bytes.Length)] = (byte)random.Next(128, 256);
            using var source = Open(bytes, 4 * random.Next(1, 4));
            bool valid = System.Text.Unicode.Utf8.IsValid(bytes);
            Assert.Equal(valid ? "UTF-8" : "Windows-1252", source.Format.DisplayName);
        }
    }

    [Fact]
    public void CutsLongLinesAtACharacterBoundary()
    {
        using var source = TextSource.FromString("ab€cd");
        Assert.Equal("ab", source.GetLineText(0, 4));
        Assert.Equal("ab€", source.GetLineText(0, 5));
    }

    private static List<(string Text, LineEnding Ending)> NaiveSplit(string text)
    {
        var lines = new List<(string, LineEnding)>();
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                lines.Add((text[start..i], LineEnding.Lf));
                start = i + 1;
            }
            else if (text[i] == '\r')
            {
                bool pair = i + 1 < text.Length && text[i + 1] == '\n';
                lines.Add((text[start..i], pair ? LineEnding.CrLf : LineEnding.Cr));
                if (pair) i++;
                start = i + 1;
            }
        }

        lines.Add((text[start..], LineEnding.None));
        return lines;
    }
}
