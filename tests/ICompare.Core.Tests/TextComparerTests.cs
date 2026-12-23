using System.Text;
using ICompare.Core.Diff;
using ICompare.Core.Text;

namespace ICompare.Core.Tests;

public class TextComparerTests
{
    private static TextDocument Document(string text) => new(TextSource.FromString(text));

    private static TextDiff Compare(string left, string right, CompareOptions? options = null) =>
        TextComparer.Compare(Document(left), Document(right), options ?? CompareOptions.Default);

    [Fact]
    public void IdenticalFilesHaveNoHunks()
    {
        var diff = Compare("a\nb\n", "a\nb\n");
        Assert.Empty(diff.Hunks);
        Assert.True(diff.IsIdentical);
    }

    [Fact]
    public void FindsChangeInsertionAndDeletion()
    {
        var diff = Compare("one\ntwo\nthree\nfour\nfive\n", "one\n2\nthree\nfour\nextra\nfive");
        Assert.Equal([new DiffHunk(1, 1, 1, 1), new DiffHunk(4, 0, 4, 1), new DiffHunk(5, 1, 6, 0)], diff.Hunks.ToArray());
    }

    [Theory]
    [InlineData("a b", "A B", true, WhitespaceMode.Exact, true)]
    [InlineData("a b", "A B", false, WhitespaceMode.Exact, false)]
    [InlineData("straße É", "STRAßE é", true, WhitespaceMode.Exact, true)]
    [InlineData("a b", "a b  \t", false, WhitespaceMode.IgnoreTrailing, true)]
    [InlineData("a b", " a b", false, WhitespaceMode.IgnoreTrailing, false)]
    [InlineData("a  b", "a\tb ", false, WhitespaceMode.IgnoreAmount, true)]
    [InlineData("ab", "a b", false, WhitespaceMode.IgnoreAmount, false)]
    [InlineData("ab", "a b", false, WhitespaceMode.IgnoreAll, true)]
    [InlineData("a b", "a b ", false, WhitespaceMode.Exact, false)]
    public void HonoursOptions(string left, string right, bool ignoreCase, WhitespaceMode whitespace, bool equal)
    {
        var diff = Compare(left, right, new CompareOptions { IgnoreCase = ignoreCase, Whitespace = whitespace });
        Assert.Equal(equal, diff.Hunks.IsEmpty);
        Assert.False(diff.IsIdentical);
    }

    [Fact]
    public void LineEndingsMatterOnlyWhenAsked()
    {
        Assert.Empty(Compare("a\nb\nc", "a\r\nb\nc").Hunks);
        Assert.Equal([new DiffHunk(0, 1, 0, 1)], Compare("a\nb\nc", "a\r\nb\nc", new CompareOptions { IgnoreLineEndings = false }).Hunks.ToArray());
    }

    [Fact]
    public void ComparesTextAcrossEncodings()
    {
        string text = "naïve café\nsecond\n";
        var left = new TextDocument(TextSource.FromBytes(Encoding.UTF8.GetBytes(text)));
        foreach (var format in new[] { TextFormat.Utf16BigEndian, TextFormat.Windows1252, TextFormat.Utf8Bom })
        {
            byte[] bytes = [.. format.ByteOrderMark, .. format.Encoding.GetBytes(text)];
            var diff = TextComparer.Compare(left, new TextDocument(TextSource.FromBytes(bytes)), CompareOptions.Default);
            Assert.Empty(diff.Hunks);
            Assert.False(diff.IsIdentical);
        }
    }

    [Fact]
    public void InvalidBytesAreNotTreatedAsEqual()
    {
        var left = new TextDocument(TextSource.FromBytes(new byte[] { (byte)'a', 0xFF, (byte)'\n', (byte)'b' }));
        var right = new TextDocument(TextSource.FromBytes(new byte[] { (byte)'a', 0xFE, (byte)'\n', (byte)'b' }));
        Assert.Single(TextComparer.Compare(left, right, CompareOptions.Default).Hunks);
    }

    [Theory]
    [InlineData(WhitespaceMode.Exact)]
    [InlineData(WhitespaceMode.IgnoreTrailing)]
    [InlineData(WhitespaceMode.IgnoreAmount)]
    [InlineData(WhitespaceMode.IgnoreAll)]
    public void HandlesLinesLongerThanTheReadWindow(WhitespaceMode whitespace)
    {
        string longLine = string.Concat(Enumerable.Repeat("word é  😀\t", LineReader.WindowSize / 6));
        var options = new CompareOptions { Whitespace = whitespace };
        Assert.Empty(Compare("x\n" + longLine + "\ny", "z\n" + longLine + "\ny", options).Hunks.Skip(1));
        Assert.Equal(2, Compare("x\nsame\n" + longLine + "\ny", "z\nsame\n" + longLine + "!\ny", options).Hunks.Length);

        bool trailingIgnored = whitespace != WhitespaceMode.Exact;
        Assert.Equal(trailingIgnored, Compare(longLine, longLine + "  ", options).Hunks.IsEmpty);
    }

    [Theory]
    [InlineData(WhitespaceMode.Exact)]
    [InlineData(WhitespaceMode.IgnoreTrailing)]
    [InlineData(WhitespaceMode.IgnoreAmount)]
    [InlineData(WhitespaceMode.IgnoreAll)]
    public void NormalizingInChunksGivesTheSameResult(WhitespaceMode whitespace)
    {
        var random = new Random(6);
        var options = new CompareOptions { Whitespace = whitespace, IgnoreCase = true };
        for (int round = 0; round < 2000; round++)
        {
            string text = string.Concat(Enumerable.Range(0, 20).Select(_ => "aé  \tB"[random.Next(6)]));
            var whole = new LineNormalizer(options);
            whole.Append(text);

            var chunked = new LineNormalizer(options);
            var result = new StringBuilder();
            for (int position = 0; position < text.Length;)
            {
                int size = random.Next(1, text.Length - position + 1);
                chunked.Append(text.AsSpan(position, size));
                result.Append(chunked.Committed);
                chunked.DropCommitted();
                position += size;
            }

            Assert.Equal(whole.Committed.ToString(), result.ToString());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void VerifierCatchesHashCollisions(bool raw)
    {
        // Pretend that hashing reported no differences at all.
        var left = Document("a\nb\nc\nd\ne");
        var right = Document("a\nX\nY\nd\nZ");
        var hunks = LineVerifier.SplitFalseMatches(left, right, [], CompareOptions.Default, raw, default);
        Assert.Equal([new DiffHunk(1, 2, 1, 2), new DiffHunk(4, 1, 4, 1)], hunks);
    }

    [Fact]
    public void PlacesInsertedFunctionAtItsOwnStart()
    {
        string first = "void a()\n{\n    work();\n}\n\n";
        string added = "void b()\n{\n    work();\n}\n\n";
        string last = "void c()\n{\n    work();\n}\n";
        Assert.Equal([new DiffHunk(5, 0, 5, 5)], Compare(first + last, first + added + last).Hunks.ToArray());
    }

    [Fact]
    public void SeparatesAnEditedLineFromTheFunctionRemovedNextToIt()
    {
        string first = "int a()\n{\n    return first + 1;\n}\n\n";
        string removed = "int b()\n{\n    call();\n}\n\n";
        string last = "decimal c()\n{\n    return third;\n}\n";
        string firstEdited = first.Replace("+ 1", "+ 2"), lastEdited = last.Replace("c()", "c(int x)");

        // After the edited line, and before it, in both directions.
        Assert.Equal([new DiffHunk(2, 1, 2, 1), new DiffHunk(5, 5, 5, 0)], Compare(first + removed + last, firstEdited + last).Hunks.ToArray());
        Assert.Equal([new DiffHunk(2, 1, 2, 1), new DiffHunk(5, 0, 5, 5)], Compare(first + last, firstEdited + removed + last).Hunks.ToArray());

        string header = "x\n}\n\n";
        Assert.Equal([new DiffHunk(2, 5, 2, 0), new DiffHunk(8, 1, 3, 1)], Compare(header + removed + last, header + lastEdited).Hunks.ToArray());
    }

    [Fact]
    public void RandomDocumentsProduceConsistentRowsAndCopies()
    {
        var random = new Random(7);
        string[] endings = ["\n", "\r\n", "\r"];
        for (int round = 0; round < 1500; round++)
        {
            string left = RandomText(), right = RandomText();
            var options = new CompareOptions { IgnoreLineEndings = round % 2 == 0 };
            var leftDocument = Document(left);
            var rightDocument = Document(right);
            var diff = TextComparer.Compare(leftDocument, rightDocument, options);
            AssertRowsCoverEveryLine(diff, leftDocument, rightDocument);
            for (int i = 1; i < diff.Hunks.Length; i++) Assert.True(diff.Hunks[i].LeftStart > diff.Hunks[i - 1].LeftEnd, "Hunks must not touch.");

            // Applying the hunks to the right must reproduce the left file.
            var copied = rightDocument.ReplaceLines(
                diff.Hunks.Select(h => (h.RightStart, h.RightCount, h.LeftStart, h.LeftCount)), leftDocument, options.IgnoreLineEndings);
            var stream = new MemoryStream();
            TextDocumentWriter.Write(copied, stream);
            string result = Encoding.UTF8.GetString(stream.ToArray());
            if (options.IgnoreLineEndings) Assert.Equal(Unify(left), Unify(result));
            else Assert.Equal(left, result);
        }

        string RandomText() => string.Concat(Enumerable.Range(0, random.Next(12))
            .Select(_ => (random.Next(3) == 0 ? "}" : "some longer line " + (char)('a' + random.Next(5))) + endings[random.Next(3)])) + (random.Next(2) == 0 ? "end" : "");

        static string Unify(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');
    }

    internal static void AssertRowsCoverEveryLine(TextDiff diff, TextDocument left, TextDocument right)
    {
        var rows = new RowMap(diff, left.LineCount, right.LineCount);
        AssertRowsCoverEveryLine(rows, diff, left, right);
        AssertFilteredRows(diff, left, right);
    }

    /// <summary>Checks the filtered rows against the full ones.</summary>
    private static void AssertFilteredRows(TextDiff diff, TextDocument left, TextDocument right)
    {
        const int context = 2;
        var all = new RowMap(diff, left.LineCount, right.LineCount);
        int asked = left.LineCount / 2;
        long askedRow = all.GetRow(CompareSide.Left, asked);
        var filtered = new RowMap(diff, left.LineCount, right.LineCount, context, asked);

        var isShown = new bool[all.RowCount];
        for (long row = 0; row < all.RowCount; row++)
        {
            bool near = Enumerable.Range(-context, 2 * context + 1).Any(d => row + d >= 0 && row + d < all.RowCount && all[row + d].Hunk >= 0);
            isShown[row] = near || (all[askedRow].Hunk < 0 && Math.Abs(row - askedRow) <= context);
        }

        long position = 0;
        for (long row = 0; row < filtered.RowCount; row++)
        {
            var current = filtered[row];
            if (current.Kind == RowKind.Hidden)
            {
                Assert.True(current.HiddenLines > 1);
                for (int i = 0; i < current.HiddenLines; i++, position++)
                {
                    Assert.False(isShown[position]);
                    Assert.Equal(row, filtered.GetRow(CompareSide.Left, all[position].LeftLine));
                    Assert.Equal(row, filtered.GetRow(CompareSide.Right, all[position].RightLine));
                    Assert.True(filtered.IsAnyHidden(CompareSide.Right, all[position].RightLine, all[position].RightLine));
                }

                continue;
            }

            Assert.Equal(all[position], current);
            foreach (var side in Enum.GetValues<CompareSide>())
            {
                if (current.GetLine(side) is >= 0 and var line)
                {
                    Assert.Equal(row, filtered.GetRow(side, line));
                    Assert.False(filtered.IsAnyHidden(side, line, line));
                    Assert.Equal(row, filtered.FindRowWithLine(side, row, 1));
                }
                else
                {
                    long next = row, previous = row;
                    while (next < filtered.RowCount && filtered[next].GetLine(side) < 0) next++;
                    while (previous >= 0 && filtered[previous].GetLine(side) < 0) previous--;
                    Assert.Equal(next == filtered.RowCount ? -1 : next, filtered.FindRowWithLine(side, row, 1));
                    Assert.Equal(previous, filtered.FindRowWithLine(side, row, -1));
                }
            }

            position++;
        }

        Assert.Equal(all.RowCount, position);
        for (int i = 0; i < diff.Hunks.Length; i++) Assert.Equal(i, filtered[filtered.GetHunkRow(i)].Hunk);
    }

    private static void AssertRowsCoverEveryLine(RowMap rows, TextDiff diff, TextDocument left, TextDocument right)
    {
        int leftLine = 0, rightLine = 0;
        for (long row = 0; row < rows.RowCount; row++)
        {
            var current = rows[row];
            if (current.LeftLine >= 0) Assert.Equal(leftLine++, current.LeftLine);
            if (current.RightLine >= 0) Assert.Equal(rightLine++, current.RightLine);
            Assert.Equal(current.Kind == RowKind.LeftOnly, current.RightLine < 0);
            Assert.Equal(current.Kind == RowKind.RightOnly, current.LeftLine < 0);
            Assert.Equal(current.Kind == RowKind.Equal, current.Hunk < 0);
        }

        Assert.Equal(left.LineCount, leftLine);
        Assert.Equal(right.LineCount, rightLine);
        for (int i = 0; i < diff.Hunks.Length; i++)
        {
            long row = rows.GetHunkRow(i);
            Assert.Equal(i, rows[row].Hunk);
            Assert.True(row == 0 || rows[row - 1].Hunk != i);
            Assert.True(row + rows.GetHunkRowCount(i) == rows.RowCount || rows[row + rows.GetHunkRowCount(i)].Hunk != i);
            Assert.Equal(i, rows.FindHunkAfter(row - 1));
            Assert.Equal(i, rows.FindHunkBefore(row + 1));
        }
    }

    [Fact]
    public void AlignsEditedLinesInsideABlock()
    {
        var diff = Compare("start\nint count = 0;\nend", "start\n// brand new comment\nint count = 10;\nend");
        var rows = new RowMap(diff, 3, 4);
        Assert.Equal(new DiffRow(RowKind.RightOnly, -1, 1, 0), rows[1]);
        Assert.Equal(new DiffRow(RowKind.Changed, 1, 2, 0), rows[2]);
    }

    [Fact]
    public void ReadErrorsKeepTheirType()
    {
        var bytes = new FailingSource();
        var source = TextSource.Open(bytes, TextFormat.Utf8, null, null, default);
        bytes.Fails = true;
        Assert.Throws<IOException>(() => TextComparer.Compare(new TextDocument(source), Document("b"), CompareOptions.Default));
        Assert.Throws<IOException>(() => TextSource.Open(bytes, TextFormat.Utf8, null, null, default));
    }

    private sealed class FailingSource : ByteSource
    {
        public bool Fails { get; set; }

        public override long Length => 10;

        public override void Read(long offset, Span<byte> buffer)
        {
            if (Fails) throw new IOException("The network path was not found.");
            buffer.Fill((byte)'a');
        }
    }
}
