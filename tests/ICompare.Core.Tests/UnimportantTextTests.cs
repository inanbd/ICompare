using System.Text;
using ICompare.Core.Diff;
using ICompare.Core.Editing;
using ICompare.Core.Syntax;
using ICompare.Core.Text;

namespace ICompare.Core.Tests;

public sealed class UnimportantTextTests : IDisposable
{
    private static readonly CompareOptions Options = new() { Unimportant = new UnimportantText { BlankLines = false } };

    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-tests-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private Task<TextCompareSession> CompareAsync(string left, string right, CompareOptions? options = null, string name = "a.cs")
    {
        string leftPath = Path.Combine(_folder, "left-" + name), rightPath = Path.Combine(_folder, "right-" + name);
        File.WriteAllText(leftPath, left);
        File.WriteAllText(rightPath, right);
        return TextCompareSession.OpenAsync(leftPath, rightPath, options ?? Options);
    }

    private static TextSelection At(CompareSide side, int line, int column) => new(side, new TextPosition(line, column));

    /// <summary>One letter for each difference: small if it does not count.</summary>
    private static string Describe(TextCompareSession session) => string.Concat(session.Diff.Hunks.Select(hunk => hunk.IsUnimportant ? 'u' : 'I'));

    [Theory]
    [InlineData("a(); // one", "a(); // two", "u")]
    [InlineData("a(); // one", "a();", "u")]
    [InlineData("a();    // one", "a(); // one", "u")]
    [InlineData("a /* one */ b", "a /* two */ b", "u")]
    [InlineData("a /* one */ b", "a b", "u")]
    [InlineData("  /* one */ a", "  a", "u")]
    [InlineData("a\n// one\nb", "a\nb", "u")]
    [InlineData("a\n/* one\n\n   two */\nb", "a\nb", "u")]
    [InlineData("a\n/* one\n\n   two */\nb", "a\n/* one\n   2\n   3 */\nb", "u")]
    [InlineData("a\n// one\nb();", "a\nb(); // one", "u")]
    [InlineData("a(1); // one", "a(2); // one", "I")]
    [InlineData("a(1); // one", "a(2); // two", "I")]
    [InlineData("\"// one\"", "\"// two\"", "I")]
    [InlineData("a\n\nb", "a\nb", "I")]
    [InlineData("// one\na\nb\nc", "// two\na\nb\nd", "uI")]
    public async Task CommentsDoNotCount(string left, string right, string expected)
    {
        using var session = await CompareAsync(left, right);
        Assert.Equal(expected, Describe(session));
        Assert.Equal(expected.Count(c => c == 'I'), session.Diff.ImportantCount);
        Assert.False(session.Diff.IsIdentical);

        // Without the option, everything counts.
        await session.SetOptionsAsync(CompareOptions.Default);
        Assert.Equal(expected.Length, session.Diff.ImportantCount);
        await session.SetOptionsAsync(Options);
        Assert.Equal(expected, Describe(session));
    }

    [Theory]
    [InlineData("/*\na();\n*/", "a();")]
    [InlineData("a();\nb();\nc();", "/* a();\nb();\nc(); */")]
    [InlineData("x\n/*\na();\n\nb();\n*/\ny", "x\na();\n\nb();\ny")]
    public async Task CodeThatBecomesACommentCounts(string left, string right)
    {
        using var session = await CompareAsync(left, right);
        Assert.Equal(session.Diff.Hunks.Length, session.Diff.ImportantCount);

        // The row with only the start of the comment must not look harmless either.
        for (long row = 0; row < session.Rows.RowCount; row++) Assert.False(session.IsUnimportant(session.Rows[row]));
    }

    [Theory]
    [InlineData("a\n\n  \nb", "a\nb", "", "u")]
    [InlineData("a\nx\n\nb", "a\nb", "", "I")]
    [InlineData("built 2024-01-02 ok", "built 2025-11-12 ok", @"\d{4}-\d\d-\d\d", "u")]
    [InlineData("built 2024-01-02 ok", "built 2025-11-12 no", @"\d{4}-\d\d-\d\d", "I")]
    [InlineData("a\nVersion: 1\nb", "a\nb", "^Version:.*", "u")]
    [InlineData("id=1; time=2", "id=5; time=6", "id=\\d+\ntime=\\d+", "u")]
    [InlineData("id=1; time=2", "id=5; time=6", "id=\\d+\n(\nTIME=\\d+", "I")]
    public async Task OwnPatternsAndBlankLinesDoNotCount(string left, string right, string patterns, string expected)
    {
        var options = new CompareOptions { Unimportant = new UnimportantText { Patterns = patterns } };
        using var session = await CompareAsync(left, right, options, "a.txt");
        Assert.Equal(expected, Describe(session));
    }

    [Fact]
    public async Task OtherRulesStillApply()
    {
        var options = new CompareOptions { IgnoreCase = true, Whitespace = WhitespaceMode.IgnoreAll, Unimportant = new UnimportantText { Patterns = "id=\\d+" } };
        using var session = await CompareAsync("A( 1 ); // one\nx\nID=1", "a(1);\nx\nid=2", options);
        Assert.Equal("uu", Describe(session));

        // A line break of another kind is no comment.
        using var other = await CompareAsync("a\r\nb // one\r\n", "a\r\nb // two\n", Options with { IgnoreLineEndings = false });
        Assert.Equal("I", Describe(other));
        using var same = await CompareAsync("a\r\nb // one\r\n", "a\r\nb // two\r\n", Options with { IgnoreLineEndings = false });
        Assert.Equal("u", Describe(same));
    }

    [Fact]
    public async Task RowsAndTextInADifferenceThatCountsAreToldApart()
    {
        using var session = await CompareAsync("a\n// one\nb(1); // one\nz", "a\n// two\nb(2); // two\nz");
        Assert.Equal("I", Describe(session));
        Assert.Equal([false, true, false, false], Enumerable.Range(0, 4).Select(row => session.IsUnimportant(session.Rows[row])));

        var rows = new DisplayRows(session);
        Assert.True(rows[1].IsUnimportant);
        Assert.Empty(rows[1].Left!.Highlights);
        Assert.Equal(["one", "two"], [Cut(rows[1].Left!), Cut(rows[1].Right!)]);
        Assert.False(rows[2].IsUnimportant);
        Assert.Equal("2", rows[2].Right!.Text.Substring(rows[2].Right!.Highlights[0].Start, rows[2].Right!.Highlights[0].Length));
        Assert.Single(rows[2].Right!.Highlights);
        Assert.Equal("two", Cut(rows[2].Right!));

        static string Cut(DisplayLine line) => string.Join('|', line.PaleHighlights.Select(span => line.Text.Substring(span.Start, span.Length)));
    }

    [Fact]
    public async Task TypingACommentIsNoDifferenceThatCounts()
    {
        const string Code = "a();\nb();\nc();\n";
        using var session = await CompareAsync(Code, Code);
        session.ReplaceText(At(CompareSide.Right, 1, 4), " //", EditKind.Typing);
        Assert.Equal("u", Describe(session));
        session.ReplaceText(At(CompareSide.Right, 1, 0), "x", EditKind.Typing);
        Assert.Equal("I", Describe(session));
        await session.UndoAsync();
        Assert.Equal("u", Describe(session));
        await session.RefineAsync();
        Assert.Equal((0, 1), (session.Diff.ImportantCount, session.Diff.UnimportantCount));
        await session.UndoAsync();
        Assert.Empty(session.Diff.Hunks);
    }

    [Fact]
    public async Task ACommentThatIsOpenedChangesWhatCountsFurtherDown()
    {
        string lines = string.Concat(Enumerable.Range(0, 20_000).Select(i => $"a({i});\n"));
        using var session = await CompareAsync(lines, lines.Replace("a(15000);", "a(15000); // one"));
        Assert.Equal("u", Describe(session));

        // Far away, so it is found out only after a pause.
        session.ReplaceText(At(CompareSide.Right, 5, 0), "/*");
        Assert.Equal('I', Describe(session)[0]);
        await session.RefineAsync();
        Assert.Equal("II", Describe(session));
        Assert.False(session.IsUnimportant(session.Rows[15_000]));
        await session.UndoAsync();
        Assert.Equal("u", Describe(session));
        Assert.True(session.IsUnimportant(session.Rows[15_000]));
    }

    [Fact]
    public async Task CopyingAllLeavesWhatDoesNotCount()
    {
        const string Left = "// one\na\nb\nx\ny\nc\nd // one\ne\nf(1)\n", Right = "// two\na\nb\nc\nd // two\ne\nf(2)\n";
        foreach (var target in new[] { CompareSide.Left, CompareSide.Right })
        {
            using var session = await CompareAsync(Left, Right);
            Assert.Equal("uIuI", Describe(session));
            session.CopyAllHunks(target);
            Assert.Equal("uu", Describe(session));
            var copied = session.Diff.Hunks;
            await session.RefineAsync();
            Assert.Equal(copied.AsEnumerable(), session.Diff.Hunks);
            string[] expected = target == CompareSide.Right ? ["// two", "a", "b", "x", "y", "c", "d // two", "e", "f(1)", ""] : ["// one", "a", "b", "c", "d // one", "e", "f(2)", ""];
            var document = session.GetDocument(target);
            Assert.Equal(expected, Enumerable.Range(0, document.LineCount).Select(line => document.GetLineText(line)));

            // A single one can still be copied.
            session.CopyHunk(0, target);
            Assert.Equal("u", Describe(session));
            await session.UndoAsync();
            await session.UndoAsync();
            Assert.Equal("uIuI", Describe(session));
        }
    }

    [Fact]
    public async Task OnlyDifferencesThatCountAreShownOnRequest()
    {
        string left = string.Concat(Enumerable.Range(0, 100).Select(i => i is 20 or 40 ? $"a{i}; // one\n" : i == 60 ? "b(1);\n" : $"a{i};\n"));
        using var session = await CompareAsync(left, left.Replace("one", "two").Replace("a40; ", "// more\na40; ").Replace("b(1)", "b(2)"));
        Assert.Equal("uuI", Describe(session));
        session.Selection = At(CompareSide.Left, 60, 0);
        session.ShowsOnlyDifferences = true;
        Assert.Equal(["58 hidden", "57|58", "58|59", "59|60", "60|61", "61|62", "62|63", "63|64", "37 hidden"], ShowRows());
        Assert.Equal((0L, 0L, 0L), (session.Rows.GetHunkRow(0), session.Rows.GetHunkRow(1), session.Rows.GetHunkRowCount(1)));
        Assert.Equal(2, session.Rows.FindHunkAfter(0));
        Assert.Equal(1, session.Rows.FindHunkBefore(1));
        Assert.Equal(0, session.Rows.GetHiddenLine(CompareSide.Left, 0));

        // The line with the cursor stays on screen, with those around it.
        session.Reveal(CompareSide.Right, 40);
        Assert.Equal(["37 hidden", "37|37", "38|38", "39|39", "-1|40", "40|41", "41|42", "42|43", "14 hidden"], ShowRows()[..9]);
        Assert.Equal(4, session.Rows.GetHunkRow(1));

        List<string> ShowRows() => [.. Enumerable.Range(0, (int)session.Rows.RowCount).Select(i => session.Rows[i]).Select(row =>
            row.Kind == RowKind.Hidden ? $"{row.HiddenLines} hidden" : $"{row.LeftLine}|{row.RightLine}")];
    }

    /// <summary>Everything that counts in a text, found in a simple way.</summary>
    private static string Strip(string text, Language language)
    {
        var result = new StringBuilder();
        var tokens = new TokenList();
        int state = 0;
        foreach (string line in text.Split('\n'))
        {
            state = language.Scan(line, state, tokens);
            var kept = new StringBuilder(line);
            foreach (var token in tokens.Take().Reverse()) if (token.Kind == TokenKind.Comment) kept.Remove(token.Start, token.Length);
            string rest = string.Concat(kept.ToString().Where(c => c != ' '));
            if (rest.Length > 0) result.Append(rest).Append('\n');
        }

        return result.ToString();
    }

    [Fact]
    public async Task NothingThatCountsIsEverHidden()
    {
        var random = new Random(9);
        var language = Languages.Find("a.cs")!;
        string[] parts = ["/*", "*/", "//", "\"", "a", "b", " ", "\n", "\n", "\n", "a();\n", "b();\n", "// c\n", "/* d */", "@\""];
        int harmless = 0;
        for (int round = 0; round < 3000; round++)
        {
            var left = Enumerable.Range(0, random.Next(1, 30)).Select(_ => parts[random.Next(parts.Length)]).ToList();
            var right = left.ToList();
            for (int i = random.Next(1, 4); i > 0; i--)
            {
                int index = random.Next(right.Count + 1);
                if (random.Next(2) == 0 && index < right.Count) right.RemoveAt(index);
                else right.Insert(index, parts[random.Next(parts.Length)]);
            }

            string leftText = string.Concat(left), rightText = string.Concat(right);
            var options = new CompareOptions { Unimportant = new UnimportantText() };
            using var session = await CompareAsync(leftText, rightText, options);
            if (session.Diff.ImportantCount > 0) continue;
            string expected = Strip(leftText, language), actual = Strip(rightText, language);
            Assert.True(expected == actual, $"“{leftText}” and “{rightText}” differ.");
            if (session.Diff.UnimportantCount > 0) harmless++;
        }

        Assert.True(harmless > 200, $"Only {harmless} of the texts were worth a test.");
    }

    [Fact]
    public void MistakesInPatternsAreExplained()
    {
        Assert.Null(new UnimportantText().FindMistake());
        Assert.Null(new UnimportantText { Patterns = "a+\r\n\r\n\\d" }.FindMistake());
        Assert.StartsWith("Line 2: ", new UnimportantText { Patterns = "a+\r\n(b\r\n" }.FindMistake());
    }

    [Fact]
    public void RowsWithHiddenDifferencesKeepTheirOrder()
    {
        var random = new Random(10);
        for (int round = 0; round < 2000; round++)
        {
            var hunks = new List<DiffHunk>();
            int left = 0, right = 0;
            for (int i = random.Next(6); i > 0; i--)
            {
                int equal = random.Next(1, 12), leftCount = random.Next(4), rightCount = random.Next(leftCount == 0 ? 1 : 0, 4);
                hunks.Add(new DiffHunk(left + equal, leftCount, right + equal, rightCount, random.Next(2) == 0));
                (left, right) = (hunks[^1].LeftEnd, hunks[^1].RightEnd);
            }

            int rest = random.Next(12), leftLines = left + rest + 1, rightLines = right + rest + 1, context = random.Next(4);
            var diff = new TextDiff([.. hunks], [.. hunks.Select(_ => System.Collections.Immutable.ImmutableArray<LinePair>.Empty)], false);
            var visible = (Side: random.Next(2) == 0 ? CompareSide.Left : CompareSide.Right, Line: random.Next(Math.Min(leftLines, rightLines)));
            var rows = new RowMap(diff, leftLines, context, visible);
            var all = new RowMap(diff, leftLines);

            // Every row is either there or part of a hidden one, in the same order as without hiding.
            long source = 0;
            for (long i = 0; i < rows.RowCount; i++)
            {
                if (rows[i].Kind != RowKind.Hidden)
                {
                    Assert.Equal(all[source++], rows[i]);
                    continue;
                }

                Assert.True(rows[i].HiddenLines > 1);
                for (int hidden = 0; hidden < rows[i].HiddenLines; hidden++, source++)
                {
                    var row = all[source];
                    Assert.True(row.Hunk < 0 || hunks[row.Hunk].IsUnimportant);
                    foreach (var side in new[] { CompareSide.Left, CompareSide.Right })
                    {
                        if (row.GetLine(side) < 0) continue;
                        Assert.Equal(i, rows.GetRow(side, row.GetLine(side)));
                        Assert.NotEqual(visible, (side, row.GetLine(side)));
                    }
                }
            }

            Assert.Equal(all.RowCount, source);
            for (int i = 0; i < hunks.Count; i++)
            {
                long first = Enumerable.Range(0, (int)rows.RowCount).FirstOrDefault(row => rows[row].Hunk == i, -1);
                if (first >= 0) Assert.Equal(first, rows.GetHunkRow(i));
                else Assert.Equal(RowKind.Hidden, rows[rows.GetHunkRow(i)].Kind);
                if (!hunks[i].IsUnimportant) Assert.Equal(all.GetHunkRowCount(i), rows.GetHunkRowCount(i));
            }
        }
    }
}
