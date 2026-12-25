using System.Text;
using ICompare.Core.Diff;
using ICompare.Core.Editing;
using ICompare.Core.Text;

namespace ICompare.Core.Tests;

public sealed class TextEditorTests : IDisposable
{
    private static TextCompareSession Session(TextEditor editor) => (TextCompareSession)editor.Session;

    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-editor").FullName;
    private readonly List<TextCompareSession> _sessions = [];
    private readonly List<string> _refusals = [];

    public void Dispose()
    {
        foreach (var session in _sessions) session.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private async Task<TextEditor> Open(string left, string right, CompareOptions? options = null, TextFormat? rightFormat = null)
    {
        string leftPath = Path.Combine(_folder, $"left{_sessions.Count}.txt"), rightPath = Path.Combine(_folder, $"right{_sessions.Count}.txt");
        File.WriteAllText(leftPath, left);
        File.WriteAllBytes(rightPath, (rightFormat ?? TextFormat.Utf8).Encoding.GetBytes(right));
        var session = await TextCompareSession.OpenAsync(leftPath, rightPath, options ?? CompareOptions.Default);
        _sessions.Add(session);
        var editor = new TextEditor(session);
        editor.Refused += (_, reason) => _refusals.Add(reason);
        return editor;
    }

    private static string GetText(TextDocument document)
    {
        var stream = new MemoryStream();
        TextDocumentWriter.Write(document, stream);
        return document.Primary.Format.Encoding.GetString(stream.ToArray());
    }

    private static void Click(TextEditor editor, CompareSide side, int line, int column, bool extend = false) =>
        editor.SetCaret(side, Session(editor).Rows.GetRow(side, line), column, extend);

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task RandomEditsKeepTextDifferencesAndUndoCorrect(bool filtered, bool ignoreEndings)
    {
        var random = new Random(9);
        string[] words = ["a", "}", "same line", "other line", "", "é"];
        string[] endings = ["\n", "\r\n"];
        string RandomText(int lines) =>
            string.Concat(Enumerable.Range(0, lines).Select(_ => words[random.Next(words.Length)] + endings[random.Next(ignoreEndings ? 1 : 2)])) + "end";

        for (int round = 0; round < 60; round++)
        {
            var editor = await Open(RandomText(random.Next(20)), RandomText(random.Next(20)), new CompareOptions { IgnoreLineEndings = ignoreEndings });
            var session = Session(editor);
            session.ShowsOnlyDifferences = filtered;
            var history = new Stack<(string Left, string Right, TextSelection Selection)>();
            for (int step = 0; step < 15; step++)
            {
                var side = random.Next(2) == 0 ? CompareSide.Left : CompareSide.Right;
                var document = session.GetDocument(side);
                TextPosition Pick()
                {
                    int line = random.Next(document.LineCount);
                    return new TextPosition(line, random.Next(document.GetLineText(line).Length + 1));
                }

                var start = Pick();
                var end = random.Next(3) > 0 ? start : Pick();
                if (end < start) (start, end) = (end, start);
                string inserted = random.Next(3) switch { 0 => "", 1 => words[random.Next(words.Length)], _ => RandomText(random.Next(3)) };
                if (start == end && inserted.Length == 0) continue;

                // The same edit on plain strings.
                string before = GetText(document);
                int from = Offset(document, start), to = Offset(document, end);
                string ending = document.DefaultEnding == LineEnding.CrLf ? "\r\n" : "\n";
                string expected = before[..from] + inserted.Replace("\r\n", "\n").Replace("\n", ending) + before[to..];

                session.Selection = new TextSelection(side, end, start);
                history.Push((GetText(session.Left), GetText(session.Right), session.Selection));
                session.ReplaceText(session.Selection, inserted);

                Assert.Equal(expected, GetText(session.GetDocument(side)));
                Assert.Equal(history.Peek().Left == GetText(session.Left), side == CompareSide.Right || before == expected);
                TextCompareSessionTests.AssertHunksDescribeDocuments(session);
                TextComparerTests.AssertRowsCoverEveryLine(session.Diff, session.Left, session.Right);
                Assert.False(session.Rows.IsAnyHidden(side, session.Selection.Caret.Line, session.Selection.Caret.Line), "The cursor must stay visible.");

                if (random.Next(4) == 0)
                {
                    await session.RefineAsync();
                    Assert.False(session.IsApproximate);
                    TextCompareSessionTests.AssertHunksDescribeDocuments(session);
                    Assert.Equal(TextComparer.Compare(session.Left, session.Right, session.Options).Hunks.ToArray(), session.Diff.Hunks.ToArray());
                }
            }

            string finalLeft = GetText(session.Left), finalRight = GetText(session.Right);
            int steps = history.Count;
            while (history.TryPop(out var expected))
            {
                await session.UndoAsync();
                Assert.Equal((expected.Left, expected.Right, expected.Selection), (GetText(session.Left), GetText(session.Right), session.Selection));
                TextCompareSessionTests.AssertHunksDescribeDocuments(session);
            }

            Assert.False(session.CanUndo);
            Assert.False(session.IsModified(CompareSide.Left) || session.IsModified(CompareSide.Right));
            for (int i = 0; i < steps; i++) await session.RedoAsync();
            Assert.Equal((finalLeft, finalRight), (GetText(session.Left), GetText(session.Right)));
        }

        static int Offset(TextDocument document, TextPosition position) => position.Column + Enumerable.Range(0, position.Line)
            .Sum(line => document.GetLineText(line).Length + (document.GetEnding(line) == LineEnding.CrLf ? 2 : 1));
    }

    [Fact]
    public async Task TypingUpdatesTheDifferencesAtOnce()
    {
        var editor = await Open("one\ntwo\nthree\n", "one\n2\nthree\n");
        Click(editor, CompareSide.Right, 1, 1);
        editor.Delete(-1, false);
        editor.Type("t");
        editor.Type("w");
        Assert.Single(Session(editor).Diff.Hunks);
        editor.Type("o");
        Assert.Empty(Session(editor).Diff.Hunks);
        Assert.Equal(new TextPosition(1, 3), editor.Selection.Caret);
    }

    [Fact]
    public async Task GroupsTypingIntoWordsForUndo()
    {
        var editor = await Open("x", "");
        editor.GoToRow(0);
        Click(editor, CompareSide.Right, 0, 0);
        foreach (char c in "hello big world") editor.Type(c.ToString());
        editor.Delete(-1, false);
        editor.Delete(-1, false);

        var texts = new List<string>();
        while (Session(editor).CanUndo)
        {
            await Session(editor).UndoAsync();
            texts.Add(GetText(Session(editor).Right));
        }

        Assert.Equal(["hello big world", "hello big ", "hello ", ""], texts);
        await Session(editor).RedoAsync();
        Assert.Equal("hello ", GetText(Session(editor).Right));

        // Moving the cursor or saving ends a group.
        editor.MoveToLineEnd(false);
        editor.Type("a");
        await Session(editor).SaveAsync(CompareSide.Right);
        editor.Type("b");
        await Session(editor).UndoAsync();
        Assert.Equal("hello a", GetText(Session(editor).Right));
        Assert.False(Session(editor).IsModified(CompareSide.Right));
    }

    [Fact]
    public async Task KeepsLineEndingsOfUntouchedLines()
    {
        var editor = await Open("x", "a\r\nb\nc\r\nd");
        Click(editor, CompareSide.Right, 1, 1);
        editor.Type("!");
        Assert.Equal("a\r\nb!\nc\r\nd", GetText(Session(editor).Right));
        editor.InsertNewLine();
        Assert.Equal("a\r\nb!\r\n\nc\r\nd", GetText(Session(editor).Right));

        // Form feeds and Unicode separators are text here and not line breaks.
        editor.Paste("\f\u2028");
        Assert.Contains("\n\f\u2028\n", GetText(Session(editor).Right));
    }

    [Fact]
    public async Task TypingACharacterTheEncodingLacksIsReportedWhenSaving()
    {
        var editor = await Open("é", "é", rightFormat: TextFormat.Windows1252);
        Click(editor, CompareSide.Right, 0, 1);
        editor.Type("ü");
        await Session(editor).SaveAsync(CompareSide.Right);
        Assert.Equal([0xE9, 0xFC], File.ReadAllBytes(Session(editor).GetPath(CompareSide.Right)));

        editor.Type("漢");
        Assert.Equal("éü漢", Session(editor).Right.GetLineText(0));
        await Assert.ThrowsAsync<UnrepresentableTextException>(() => Session(editor).SaveAsync(CompareSide.Right));
        await Session(editor).SaveAsync(CompareSide.Right, TextFormat.Utf8);
        Assert.Equal("éü漢", File.ReadAllText(Session(editor).GetPath(CompareSide.Right)));
    }

    [Fact]
    public async Task MovesByCharacterWordLineAndDocument()
    {
        var editor = await Open("x", "int count = 😀e\u0301;\n\n\ttab");
        Click(editor, CompareSide.Right, 0, 0);
        Assert.Equal([4, 10, 12, 16, 17], Repeat(5, () => editor.MoveHorizontally(1, true, false)));
        Assert.Equal([16, 12, 10, 4, 0, 0], Repeat(6, () => editor.MoveHorizontally(-1, true, false)));

        Click(editor, CompareSide.Right, 0, 12);
        Assert.Equal([14, 16, 17], Repeat(3, () => editor.MoveHorizontally(1, false, false)));
        editor.MoveHorizontally(1, false, false);
        Assert.Equal(new TextPosition(1, 0), editor.Selection.Caret);

        // The column is remembered across a shorter line, and a tab counts as four columns.
        Click(editor, CompareSide.Right, 0, 4);
        editor.MoveVertically(2, false);
        Assert.Equal(new TextPosition(2, 1), editor.Selection.Caret);
        editor.MoveVertically(-1, false);
        editor.MoveVertically(-1, false);
        Assert.Equal(new TextPosition(0, 4), editor.Selection.Caret);

        editor.MoveToDocumentEnd(true);
        Assert.Equal(new TextSelection(CompareSide.Right, new TextPosition(0, 4), new TextPosition(2, 4)), editor.Selection);
        editor.MoveToLineStart(false);
        Assert.Equal(1, editor.Selection.Caret.Column);
        editor.MoveToLineStart(false);
        Assert.Equal(0, editor.Selection.Caret.Column);

        int[] Repeat(int times, Action action) => Enumerable.Range(0, times).Select(_ =>
        {
            action();
            return editor.Selection.Caret.Column;
        }).ToArray();
    }

    [Fact]
    public async Task DeletesCharactersWordsAndLineBreaks()
    {
        var editor = await Open("x", "one two\nthree 😀");
        Click(editor, CompareSide.Right, 1, 8);
        editor.Delete(-1, false);
        Assert.Equal("one two\nthree ", GetText(Session(editor).Right));
        editor.Delete(-1, true);
        editor.Delete(-1, false);
        Assert.Equal("one two", GetText(Session(editor).Right));
        Click(editor, CompareSide.Right, 0, 0);
        editor.Delete(-1, false);
        editor.Delete(1, true);
        Assert.Equal("two", GetText(Session(editor).Right));
        Assert.Empty(_refusals);
    }

    [Fact]
    public async Task IndentsLikeTheLinesAbove()
    {
        var editor = await Open("x", "\tif\nplain");
        Click(editor, CompareSide.Right, 0, 3);
        editor.InsertNewLine();
        editor.InsertTab();
        editor.Type("go");
        Assert.Equal("\tif\n\t\tgo\nplain", GetText(Session(editor).Right));

        editor = await Open("x", "a");
        Click(editor, CompareSide.Right, 0, 1);
        editor.InsertTab();
        Assert.Equal("a   ", GetText(Session(editor).Right));
    }

    [Fact]
    public async Task SelectsAndCopiesText()
    {
        var editor = await Open("x", "var name = 1;\nsecond");
        Click(editor, CompareSide.Right, 0, 6);
        editor.SelectWord();
        Assert.Equal("name", editor.GetSelectedText());
        editor.SelectLine();
        Assert.Equal("var name = 1;" + Environment.NewLine, editor.GetSelectedText());
        editor.SelectAll();
        Assert.Equal("var name = 1;" + Environment.NewLine + "second", editor.GetSelectedText());
        Click(editor, CompareSide.Right, 1, 2);
        Assert.Equal("second" + Environment.NewLine, editor.GetSelectedText());
    }

    [Fact]
    public async Task GapsHaveNoCursorButCanBeCurrent()
    {
        var editor = await Open("a\nb\nc", "a\nnew\nb\nc");
        Assert.Equal(CompareSide.Left, editor.Side);
        editor.GoToRow(1);
        Assert.Equal((CompareSide.Right, new TextPosition(1, 0), 1L), (editor.Side, editor.Selection.Caret, editor.Row));

        // Clicking the gap selects the difference, with the cursor at the end of the line above.
        editor.SetCaret(CompareSide.Left, 1, 0, false);
        Assert.Equal((CompareSide.Left, new TextPosition(0, 1), 1L), (editor.Side, editor.Selection.Caret, editor.Row));
        editor.MoveVertically(1, false);
        Assert.Equal((new TextPosition(1, 1), 2L), (editor.Selection.Caret, editor.Row));
        editor.MoveVertically(-1, false);
        Assert.Equal((new TextPosition(0, 1), 0L), (editor.Selection.Caret, editor.Row));
        editor.MoveVertically(-1, false);
        Assert.Equal(new TextPosition(0, 1), editor.Selection.Caret);
    }

    [Fact]
    public async Task NeverChangesHiddenLines()
    {
        string text = string.Concat(Enumerable.Range(0, 100).Select(i => $"line {i}\n"));
        var editor = await Open(text, text.Replace("line 50\n", "changed\n"));
        Session(editor).ShowsOnlyDifferences = true;

        // Line 47 is the first of the three lines of context.
        Click(editor, CompareSide.Right, 47, 0);
        editor.Delete(-1, false);
        editor.SelectAll();
        editor.Type("x");
        Assert.Equal(2, _refusals.Count);
        Assert.False(Session(editor).IsModified(CompareSide.Right));

        // Line 53 is the last one before hidden lines. Deleting it as a whole does not change those.
        Click(editor, CompareSide.Right, 53, 0);
        editor.SelectLine();
        editor.Delete(1, false);
        Assert.Equal(text.Replace("line 50\n", "changed\n").Replace("line 53\n", ""), GetText(Session(editor).Right));
        await Session(editor).UndoAsync();
        Assert.Equal(2, _refusals.Count);

        // The cursor steps over hidden lines instead of vanishing in them.
        Click(editor, CompareSide.Right, 47, 0);
        editor.MoveHorizontally(-1, false, false);
        Assert.False(Session(editor).Rows.IsAnyHidden(CompareSide.Right, editor.Selection.Caret.Line, editor.Selection.Caret.Line));

        Session(editor).Reveal(CompareSide.Right, 80);
        Assert.False(Session(editor).Rows.IsAnyHidden(CompareSide.Right, 77, 83));
        Session(editor).ShowsOnlyDifferences = false;
        Assert.Equal(101, Session(editor).Rows.RowCount);
    }

    [Fact]
    public async Task RefusesToTypeInHugeLinesAndWhileLocked()
    {
        var editor = await Open("x", new string('y', DisplayRows.MaxLineBytes + 1));
        Click(editor, CompareSide.Right, 0, 0);
        editor.Type("a");
        Assert.Contains("too long", Assert.Single(_refusals));
        Click(editor, CompareSide.Left, 0, 0);
        editor.IsLocked = true;
        editor.Type("a");
        Assert.Single(_refusals);
        Assert.False(Session(editor).CanUndo);
    }

    [Fact]
    public async Task ReportsReadErrorsInsteadOfFailing()
    {
        // Files of this size stay on disk, so they can become unreadable at any time.
        string text = string.Concat(Enumerable.Repeat(new string('z', 99) + "\n", 170_000));
        var editor = await Open(text, "x");
        using (var file = new FileStream(Session(editor).GetPath(CompareSide.Left), FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            file.SetLength(10);
        }

        Click(editor, CompareSide.Left, 100_000, 5);
        editor.Type("a");
        editor.InsertNewLine();
        editor.MoveHorizontally(1, true, false);
        Assert.NotEmpty(_refusals);
        Assert.False(Session(editor).CanUndo);
    }

    [Fact]
    public async Task UndoesManyStepsInFilesWithManyDifferences()
    {
        const int differences = 12_000;
        var editor = await Open(string.Concat(Enumerable.Range(0, differences).Select(i => $"left {i}\nsame\n")),
            string.Concat(Enumerable.Range(0, differences).Select(i => $"right {i}\nsame\n")));
        var expected = new Stack<string>();
        Click(editor, CompareSide.Right, 1, 0);
        for (int i = 0; i < 30; i++)
        {
            expected.Push(Session(editor).Right.GetLineText(1));
            editor.Paste("x ");
        }

        // Older steps are compared again, which can group lines differently but must always be correct.
        string last = Session(editor).Right.GetLineText(1);
        while (expected.TryPop(out string? line))
        {
            await Session(editor).UndoAsync();
            Assert.Equal(line, Session(editor).Right.GetLineText(1));
            TextCompareSessionTests.AssertHunksDescribeDocuments(Session(editor));
        }

        Assert.False(Session(editor).CanUndo);
        Assert.Equal(differences, Session(editor).Diff.Hunks.Length);
        while (Session(editor).CanRedo) await Session(editor).RedoAsync();
        Assert.Equal(last, Session(editor).Right.GetLineText(1));
        TextCompareSessionTests.AssertHunksDescribeDocuments(Session(editor));
    }

    [Fact]
    public Task EditsMadeDuringABackgroundComparisonAreKept() => SingleThread.RunAsync(async () =>
    {
        var editor = await Open("a\nb", "a\nc");
        Click(editor, CompareSide.Right, 1, 1);
        editor.Type("1");
        var refine = Session(editor).RefineAsync();
        editor.Type("2");
        await refine;
        Assert.Equal("a\nc12", GetText(Session(editor).Right));
        Assert.True(Session(editor).IsApproximate);

        var options = Session(editor).SetOptionsAsync(new CompareOptions { IgnoreCase = true });
        editor.Type("3");
        await options;
        Assert.Equal("a\nc123", GetText(Session(editor).Right));
        Assert.True(Session(editor).Options.IgnoreCase);
    });
}
