using System.Diagnostics;
using System.Text;
using ICompare.Core.Diff;
using ICompare.Core.Editing;
using ICompare.Core.Merge;
using ICompare.Core.Text;

namespace ICompare.Core.Tests.Merge;

public sealed class MergeSessionTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-merge").FullName;
    private readonly List<MergeSession> _sessions = [];

    private string OutputPath => Path.Combine(_folder, "output.txt");

    public void Dispose()
    {
        foreach (var session in _sessions) session.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private string Write(string name, string text, Encoding? encoding = null)
    {
        // A session keeps large files open, so each one gets its own folder.
        string path = Path.Combine(_folder, $"{_sessions.Count}", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, encoding ?? new UTF8Encoding(false));
        return path;
    }

    private async Task<MergeSession> Open(string left, string middle, string right)
    {
        var session = await MergeSession.OpenAsync(Write("left.txt", left), Write("base.txt", middle), Write("right.txt", right), OutputPath);
        _sessions.Add(session);
        return session;
    }

    private static string GetText(TextDocument document)
    {
        var stream = new MemoryStream();
        TextDocumentWriter.Write(document, stream);
        return document.Primary.Format.Encoding.GetString(stream.ToArray());
    }

    private static string GetResult(MergeSession session) => GetText(session.Result);

    private static TextSelection At(int line, int column) => new(CompareSide.Result, new TextPosition(line, column));

    private static TextSelection Range(int line, int column, int endLine, int endColumn) =>
        new(CompareSide.Result, new TextPosition(line, column), new TextPosition(endLine, endColumn));

    private string Git(params string[] arguments)
    {
        // Other tests change the settings of Git at the same time, so do not use them here.
        var start = new ProcessStartInfo("git", arguments) { WorkingDirectory = _folder, RedirectStandardOutput = true };
        start.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(_folder, "no-settings");
        using var process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return output;
    }

    /// <summary>Checks that nothing is lost, doubled or out of order, and that lines between hunks are equal.</summary>
    private static void AssertConsistent(MergeSession session)
    {
        var next = new Dictionary<CompareSide, int> { [CompareSide.Left] = 0, [CompareSide.Base] = 0, [CompareSide.Right] = 0, [CompareSide.Result] = 0 };
        var filter = session.ShowsOnlyDifferences;
        session.ShowsOnlyDifferences = false;
        for (long row = 0; row < session.Rows.RowCount; row++)
        {
            var current = session.Rows[row];
            foreach (var side in session.Sides)
            {
                int line = current.GetLine(side);
                if (line < 0) continue;
                Assert.Equal(next[side]++, line);
                Assert.Equal(row, session.Rows.GetRow(side, line));
            }

            Assert.Equal(current.Kind == RowKind.Equal, current.Hunk < 0);
            if (current.Hunk >= 0) continue;
            string text = session.Base.GetLineText(current.BaseLine);
            foreach (var side in session.Sides) Assert.Equal(text, session.GetDocument(side).GetLineText(current.GetLine(side)));
        }

        foreach (var side in session.Sides) Assert.Equal(session.GetDocument(side).LineCount, next[side]);
        for (int i = 0; i < session.Hunks.Length; i++)
        {
            long row = session.Rows.GetHunkRow(i);
            Assert.Equal(i, session.Rows[row].Hunk);
            Assert.True(row == 0 || session.Rows[row - 1].Hunk != i);
            foreach (var side in session.Sides)
            {
                var range = side == CompareSide.Result ? session.GetResultRange(i) : session.Hunks[i].GetRange(side);
                var lines = Enumerable.Range(0, (int)session.Rows.GetHunkRowCount(i)).Select(r => session.Rows[row + r].GetLine(side)).Where(line => line >= 0);
                Assert.Equal(Enumerable.Range(range.Start, range.Count), lines);
            }
        }

        Assert.Equal(session.Hunks.Count(hunk => hunk.IsOpen), session.OpenCount);
        session.ShowsOnlyDifferences = filter;
        if (filter) AssertFiltered(session);
    }

    private static void AssertFiltered(MergeSession session)
    {
        long lines = 0;
        for (long row = 0; row < session.Rows.RowCount; row++)
        {
            var current = session.Rows[row];
            lines += current.Kind == RowKind.Hidden ? current.HiddenLines : current.BaseLine >= 0 ? 1 : 0;
        }

        Assert.Equal(session.Base.LineCount, lines);
        Assert.False(session.Rows.IsAnyHidden(CompareSide.Result, session.Selection.Caret.Line, session.Selection.Caret.Line)
            && session.Selection.Side == CompareSide.Result);
        for (int i = 0; i < session.Hunks.Length; i++) Assert.Equal(i, session.Rows[session.Rows.GetHunkRow(i)].Hunk);
    }

    private static void TakeAll(MergeSession session, MergeChoice choice)
    {
        // From the end, because a hunk that only has an edit of the user goes away.
        for (int i = session.Hunks.Length - 1; i >= 0; i--) session.Take(i, choice);
    }

    [Fact]
    public async Task CombinesChangesOfBothSides()
    {
        var session = await Open("ONE\n2\n3\n4\n5\n6\n", "1\n2\n3\n4\n5\n6\n", "1\n2\n3\nfour\n5\n6\n7\n");
        Assert.Equal("ONE\n2\n3\nfour\n5\n6\n7\n", GetResult(session));
        Assert.Equal([MergeKind.Left, MergeKind.Right, MergeKind.Right], session.Hunks.Select(hunk => hunk.Kind));
        Assert.Equal((0, 0), (session.ConflictCount, session.OpenCount));
        Assert.False(session.IsModified);
        AssertConsistent(session);
    }

    [Fact]
    public async Task TheSameChangeOnBothSidesIsNoConflict()
    {
        var session = await Open("1\nnew\n3\n4\n", "1\n2\n3\n4\n", "1\nnew\n3\n");
        Assert.Equal("1\nnew\n3\n", GetResult(session));
        Assert.Equal([MergeKind.Both, MergeKind.Right], session.Hunks.Select(hunk => hunk.Kind));
        AssertConsistent(session);
    }

    [Fact]
    public async Task ConflictsShowTheBaseUntilTheyAreDecided()
    {
        var session = await Open("1\nleft\n3\n", "1\n2\n3\n", "1\nright a\nright b\n3\n");
        Assert.Equal((1, 1), (session.ConflictCount, session.OpenCount));
        Assert.Equal("1\n2\n3\n", GetResult(session));

        foreach (var (choice, expected) in new[]
        {
            (MergeChoice.Left, "left\n"), (MergeChoice.Right, "right a\nright b\n"), (MergeChoice.LeftThenRight, "left\nright a\nright b\n"),
            (MergeChoice.RightThenLeft, "right a\nright b\nleft\n"), (MergeChoice.Base, "2\n"),
        })
        {
            session.Take(0, choice);
            Assert.Equal($"1\n{expected}3\n", GetResult(session));
            Assert.Equal((1, 0, choice), (session.ConflictCount, session.OpenCount, session.Hunks[0].Choice));
            AssertConsistent(session);
        }

        for (int i = 0; i < 5; i++) session.Undo();
        Assert.False(session.CanUndo);
        Assert.Equal((1, false), (session.OpenCount, session.IsModified));
        session.Redo();
        Assert.Equal("1\nleft\n3\n", GetResult(session));
    }

    [Fact]
    public async Task ChangesNextToEachOtherAreAConflict()
    {
        // Like Git: nobody can tell whether these two edits depend on each other.
        var session = await Open("1\nleft\n3\n4\n", "1\n2\n3\n4\n", "1\n2\nright\n4\n");
        Assert.Equal(1, session.OpenCount);
        Assert.Equal(new LineRange(1, 2), session.Hunks[0].Base);
    }

    [Fact]
    public async Task AddedTextIsOnlyAConflictWhereItDiffers()
    {
        // Git passes an empty base for a file that both sides added.
        var session = await Open("a\nb\nleft\nc\nd\n", "", "a\nb\nright\nc\nd\nmore\n");
        Assert.Equal([MergeKind.Both, MergeKind.Conflict, MergeKind.Both, MergeKind.Conflict], session.Hunks.Select(hunk => hunk.Kind));
        Assert.Equal("a\nb\nc\nd\n", GetResult(session));
        AssertConsistent(session);
        session.TakeForOpen(MergeChoice.Right);
        Assert.Equal("a\nb\nright\nc\nd\nmore\n", GetResult(session));
        AssertConsistent(session);
    }

    [Fact]
    public async Task MergesWithoutABase()
    {
        var session = await MergeSession.OpenAsync(Write("left.txt", "a\nb"), NoFile.Path, Write("right.txt", "a\nc\nd"), null);
        _sessions.Add(session);
        AssertConsistent(session);
        Assert.Equal(1, session.OpenCount);
        session.Take(session.FindOpen(-1, 1), MergeChoice.RightThenLeft);
        Assert.Equal("a\nc\nd\nb", GetResult(session));
        AssertConsistent(session);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.SaveAsync());
    }

    [Fact]
    public async Task FindsOpenConflictsInBothDirections()
    {
        var session = await Open("A\n2\nX\n4\nC\n6\nE\n", "1\n2\n3\n4\n5\n6\n7\n", "B\n2\n3\n4\nD\n6\nF\n");
        Assert.Equal([true, false, true, true], session.Hunks.Select(hunk => hunk.IsOpen));
        Assert.Equal((0, 2, 3, 0), (session.FindOpen(-1, 1), session.FindOpen(0, 1), session.FindOpen(2, 1), session.FindOpen(3, 1)));
        Assert.Equal((3, 0, 3), (session.FindOpen(-1, -1), session.FindOpen(2, -1), session.FindOpen(0, -1)));
        session.TakeForOpen(MergeChoice.Left);
        Assert.Equal(-1, session.FindOpen(0, 1));
        Assert.Equal("A\n2\nX\n4\nC\n6\nE\n", GetResult(session));
        session.Undo();
        Assert.Equal(3, session.OpenCount);
    }

    [Fact]
    public async Task TypingInAConflictDecidesIt()
    {
        var session = await Open("1\nleft\n3\n", "1\n2\n3\n", "1\nright\n3\n");
        session.ReplaceText(At(1, 1), "x", EditKind.Typing);
        session.ReplaceText(At(1, 2), "y", EditKind.Typing);
        Assert.Equal("1\n2xy\n3\n", GetResult(session));
        Assert.Equal((MergeChoice.Edited, 0), (session.Hunks[0].Choice, session.OpenCount));
        AssertConsistent(session);

        session.Take(0, MergeChoice.Left);
        Assert.Equal("1\nleft\n3\n", GetResult(session));
        session.Undo();
        session.Undo();
        Assert.Equal((1, false), (session.OpenCount, session.CanUndo));
    }

    [Fact]
    public async Task ANewLineCanFillAConflictWithoutLines()
    {
        var session = await Open("1\nleft\n2\n", "1\n2\n", "1\nright\n2\n");
        Assert.Equal("1\n2\n", GetResult(session));
        session.ReplaceText(At(0, 1), "\nmine");
        Assert.Equal("1\nmine\n2\n", GetResult(session));
        Assert.Equal((1, MergeChoice.Edited), (session.Hunks.Length, session.Hunks[0].Choice));
        session.ReplaceText(At(1, 4), "\nmore");
        Assert.Equal(new LineRange(1, 2), session.GetResultRange(Assert.Single(session.Hunks.Select((_, i) => i))));
        AssertConsistent(session);
    }

    [Fact]
    public async Task EditingOtherLinesDoesNotDecideAConflict()
    {
        var session = await Open("1\nleft\n3\n4\n", "1\n2\n3\n4\n", "1\nright\n3\n4\n");
        session.ReplaceText(At(0, 0), "x", EditKind.Typing);
        session.ReplaceText(At(2, 1), "\nnew");
        Assert.Equal("x1\n2\n3\nnew\n4\n", GetResult(session));
        Assert.Equal([MergeKind.Unchanged, MergeKind.Conflict, MergeKind.Unchanged], session.Hunks.Select(hunk => hunk.Kind));
        Assert.Equal(1, session.OpenCount);
        AssertConsistent(session);

        // Undoing an edit by hand leaves nothing behind.
        session.ReplaceText(Range(0, 0, 0, 1), "");
        session.ReplaceText(Range(2, 1, 3, 3), "");
        Assert.Equal([MergeKind.Conflict], session.Hunks.Select(hunk => hunk.Kind));
        AssertConsistent(session);

        // An edit across a conflict takes it over, with the lines around it.
        session.ReplaceText(Range(0, 1, 2, 0), "-");
        Assert.Equal("1-3\n4\n", GetResult(session));
        Assert.Equal((1, 0, new LineRange(0, 3)), (session.Hunks.Length, session.OpenCount, session.Hunks[0].Left));
        AssertConsistent(session);
        session.Take(0, MergeChoice.Right);
        Assert.Equal("1\nright\n3\n4\n", GetResult(session));
    }

    [Fact]
    public async Task OnlyTheResultCanBeEdited()
    {
        var session = await Open("a", "a", "b");
        var editor = new TextEditor(session);
        var refusals = new List<string>();
        editor.Refused += (_, reason) => refusals.Add(reason);
        Assert.Equal(CompareSide.Result, editor.Side);
        editor.SetCaret(CompareSide.Left, 0, 0, extend: false);
        editor.Type("x");
        Assert.Single(refusals);
        editor.SetCaret(CompareSide.Result, 0, 1, extend: false);
        editor.Type("x");
        Assert.Equal(("bx", 1), (GetResult(session), refusals.Count));
    }

    [Fact]
    public async Task TheLastLineCanBeRemoved()
    {
        var session = await Open("a\nb", "a\nb", "a\nb");
        session.ReplaceText(Range(0, 0, 1, 0), "");
        session.ReplaceText(Range(0, 0, 0, 1), "x");
        AssertConsistent(session);
        TakeAll(session, MergeChoice.Left);
        Assert.Equal("a\nb", GetResult(session));
        AssertConsistent(session);

        session = await Open("a\nb", "a\nb", "b");
        session.ReplaceText(Range(0, 0, 0, 1), "");
        AssertConsistent(session);
        TakeAll(session, MergeChoice.Right);
        Assert.Equal("b", GetResult(session));
        AssertConsistent(session);
    }

    [Theory]
    [InlineData("a\r\nL\r\n", "a\n2\n", "a\n2\nR\n", "a\r\nL\r\nR\r\n")] // The left side changed the line endings,
    [InlineData("a\nL\nb\nc\n", "a\n2\nb\nc\n", "a\r\n2\r\nb\r\nR\r\n", "a\r\nL\r\nb\r\nR\r\n")] // or the right side did.
    public async Task KeepsANewLineEnding(string left, string middle, string right, string expected)
    {
        var session = await Open(left, middle, right);
        while (session.FindOpen(-1, 1) is var open and >= 0) session.Take(open, MergeChoice.LeftThenRight);
        Assert.Equal(expected.Contains("L\r\nR", StringComparison.Ordinal) ? expected.Replace("R\r\n", "2\r\nR\r\n") : expected, GetResult(session));
    }

    [Fact]
    public async Task KeepsTheEncodingThatOneSideNeeds()
    {
        // The base and the left side have only plain letters, so their encoding is unknown.
        var session = await MergeSession.OpenAsync(
            Write("left.txt", "one\nleft\n3\nfour\n"), Write("base.txt", "one\ntwo\n3\nfour\n"),
            Write("right.txt", "one\ntwo\n3\ndreißig\n", Encoding.Unicode), OutputPath);
        _sessions.Add(session);
        await session.SaveAsync();
        Assert.Equal("one\nleft\n3\ndreißig\n", File.ReadAllText(OutputPath));
        Assert.Equal([0xFF, 0xFE], File.ReadAllBytes(OutputPath)[..2]);
    }

    [Fact]
    public async Task RefusesFilesThatAreNotText()
    {
        string picture = Write("picture.png", "\u0089PNG\0\0\0\u0001\0\0");
        var error = await Assert.ThrowsAsync<NotTextException>(() => MergeSession.OpenAsync(Write("a", "a"), Write("b", "b"), picture, OutputPath));
        Assert.Equal(picture, error.Path);
        File.Delete(picture); // It must not be left open.
    }

    [Fact]
    public async Task SavesOpenConflictsWithMarkers()
    {
        File.WriteAllText(OutputPath, "whatever Git left there");
        var session = await Open("1\nleft\n3\n4\nx\n", "1\n2\n3\n4\n5\n", "1\nright\n3\n4\ny\n");
        session.Take(1, MergeChoice.Right);
        Assert.True(session.IsModified);
        await session.SaveAsync();
        Assert.Equal((false, false), (session.IsModified, session.IsMerged));
        Assert.Equal(
            "1\n<<<<<<< left.txt\nleft\n||||||| base.txt\n2\n=======\nright\n>>>>>>> right.txt\n3\n4\ny\n", File.ReadAllText(OutputPath));

        // The markers are only in the file, so the work can go on.
        session.Take(0, MergeChoice.Base);
        Assert.True(session.IsModified);
        await session.SaveAsync();
        Assert.Equal((false, true), (session.IsModified, session.IsMerged));
        Assert.Equal("1\n2\n3\n4\ny\n", File.ReadAllText(OutputPath));
    }

    [Fact]
    public async Task DoesNotOverwriteChangesOfOtherPrograms()
    {
        File.WriteAllText(OutputPath, "old");
        var session = await Open("a\n", "b\n", "b\n");
        Assert.False(session.IsChangedOnDisk);
        File.WriteAllText(OutputPath, "changed");
        Assert.True(session.IsChangedOnDisk);
        await Assert.ThrowsAsync<SourceChangedException>(() => session.SaveAsync());
        Assert.Equal("changed", File.ReadAllText(OutputPath));
        await session.SaveAsync(overwriteExternalChanges: true);
        Assert.Equal("a\n", File.ReadAllText(OutputPath));

        string other = Path.Combine(_folder, "other.txt");
        await session.SaveAsync(other);
        Assert.Equal(("a\n", other, false), (File.ReadAllText(other), session.OutputPath, session.IsChangedOnDisk));
    }

    [Fact]
    public async Task HighlightsWhatChangedSinceTheBase()
    {
        var session = await Open("the brown fox\n", "the red fox\n", "the red wolf\n");
        var line = new DisplayRows(session)[0];
        Assert.Equal("brown", Cut(line.Left!));
        Assert.Equal("wolf", Cut(line.Right!));
        Assert.Equal("red|fox", Cut(line.Base!));
        Assert.Empty(line.Result!.Highlights);

        static string Cut(DisplayLine line) => string.Join('|', line.Highlights.Select(span => line.Text.Substring(span.Start, span.Length)));
    }

    /// <summary>Changes, inserts or removes some lines. Every new line is unique, so there is only one way to compare.</summary>
    private static List<string> Change(IReadOnlyList<string> lines, string name, Random random, int percent)
    {
        var result = new List<string>();
        for (int i = 0; i < lines.Count; i++)
        {
            switch (random.Next(100) < percent ? random.Next(3) : -1)
            {
                case 0: result.Add($"{name} changed {i}"); break;
                case 1: result.AddRange([$"{name} added {i}", lines[i]]); break;
                case 2: break;
                default: result.Add(lines[i]); break;
            }
        }

        return result;
    }

    [Fact]
    public async Task ReplacesOnlyWhatIsDecided()
    {
        var session = await Open("cat\n2\nleft cat\n4\n5 cat\n", "cat\n2\n3 cat\n4\n5\n", "cat\n2\nright cat\n4\n5\n");
        Assert.Equal((1, 2), (session.OpenCount, session.Hunks.Length));
        Assert.Equal(new ReplaceResult(2, 1), await session.ReplaceAllAsync(CompareSide.Result, new SearchQuery("cat"), "dog"));
        Assert.Equal("dog\n2\n3 cat\n4\n5 dog\n", GetResult(session));
        Assert.Equal((1, 3), (session.OpenCount, session.Hunks.Length));
        AssertConsistent(session);

        // Going back to what the base has is no change any more.
        session.Take(1, MergeChoice.Right);
        Assert.Equal(new ReplaceResult(2, 0), await session.ReplaceAllAsync(CompareSide.Result, new SearchQuery("dog"), "cat"));
        Assert.Equal(2, session.Hunks.Length);
        AssertConsistent(session);
        session.Undo();
        session.Undo();
        session.Undo();
        Assert.False(session.CanUndo);
        Assert.False(session.IsModified);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ReplaceAllAsync(CompareSide.Left, new SearchQuery("cat"), "dog"));
    }

    [Fact]
    public async Task ReplacesAnywhereWithoutLosingALine()
    {
        var random = new Random(9);
        int replaced = 0, skipped = 0;
        for (int round = 0; round < 150; round++)
        {
            var middle = Enumerable.Range(0, random.Next(30)).Select(i => $"line {i}").ToList();
            int percent = random.Next(5, 60);
            var session = await Open(ToText(Change(middle, "left", random, percent)), ToText(middle), ToText(Change(middle, "right", random, percent)));
            for (int step = 0; step < 4; step++)
            {
                if (session.Hunks.Length > 0) session.Take(random.Next(session.Hunks.Length), (MergeChoice)random.Next(1, 6));
                string[] before = GetResult(session).Split('\n');
                bool[] isOpen = new bool[before.Length];
                foreach (int hunk in Enumerable.Range(0, session.Hunks.Length).Where(i => session.Hunks[i].IsOpen))
                {
                    var range = session.GetResultRange(hunk);
                    for (int line = range.Start; line < range.End; line++) isOpen[line] = true;
                }

                // Some digits become two lines, others come back, and some lines stay the same.
                var (find, replacement) = random.Next(3) switch { 0 => ("[1-3]", "x\\n$0"), 1 => ("x", ""), _ => ("e ([4-7])", "e  $1") };
                int open = session.OpenCount;
                var result = await session.ReplaceAllAsync(CompareSide.Result, new SearchQuery(find, IsRegex: true), replacement);
                string expected = string.Join('\n', before.Select((line, i) => isOpen[i] ? line : System.Text.RegularExpressions.Regex.Replace(line, find, replacement.Replace("\\n", "\n"))));
                Assert.Equal(expected, GetResult(session));
                Assert.Equal(open, session.OpenCount);
                AssertConsistent(session);
                (replaced, skipped) = (replaced + result.Count, skipped + result.Skipped);
            }
        }

        Assert.True(replaced > 1000 && skipped > 100, $"{replaced} {skipped}");

        static string ToText(List<string> lines) => string.Concat(lines.Select(line => line + "\n"));
    }

    [Fact]
    public async Task MergesLikeGit()
    {
        var random = new Random(4);
        int conflicts = 0;
        for (int round = 0; round < 60; round++)
        {
            var middle = Enumerable.Range(0, random.Next(40)).Select(i => $"line {i}").ToList();
            int percent = random.Next(5, 40);
            var left = Change(middle, "left", random, percent);
            var right = Change(middle, "right", random, percent);
            foreach (string line in middle.Where(_ => random.Next(10) == 0))
            {
                if (left.IndexOf(line) is var l && right.IndexOf(line) is var r && l >= 0 && r >= 0) left[l] = right[r] = $"same {line}";
            }

            var session = await Open(ToText(left), ToText(middle), ToText(right));
            AssertConsistent(session);
            conflicts += session.OpenCount;
            await session.SaveAsync(OutputPath);
            string expected = Git(
                "merge-file", "-p", "--diff3", "-L", "left.txt", "-L", "base.txt", "-L", "right.txt",
                session.GetPath(CompareSide.Left), session.GetPath(CompareSide.Base), session.GetPath(CompareSide.Right));
            Assert.Equal(expected, File.ReadAllText(OutputPath));
        }

        Assert.True(conflicts > 100);

        static string ToText(List<string> lines) => string.Concat(lines.Select(line => line + "\n"));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task RandomEditsKeepEverythingInOrder(int seed, bool filtered)
    {
        var random = new Random(seed);
        string[] words = ["a", "}", "same line", "other line", "", "é"];
        for (int round = 0; round < 150; round++)
        {
            var middle = Enumerable.Range(0, random.Next(12)).Select(_ => words[random.Next(words.Length)]).ToList();
            var texts = new[] { Vary(middle), Vary(middle), Join(middle) };
            var session = await Open(texts[0], texts[2], texts[1]);
            session.ShowsOnlyDifferences = filtered;
            AssertConsistent(session);

            var history = new List<(string Text, int Open)> { (GetResult(session), session.OpenCount) };
            for (int step = 0; step < 15; step++)
            {
                if (session.Hunks.Length > 0 && random.Next(3) == 0)
                {
                    session.Take(random.Next(session.Hunks.Length), (MergeChoice)random.Next(1, 6));
                }
                else
                {
                    string text = random.Next(3) switch { 0 => "", 1 => words[random.Next(words.Length)], _ => $"{words[random.Next(words.Length)]}\n{words[random.Next(words.Length)]}" };
                    var range = new TextSelection(CompareSide.Result, RandomPosition(session.Result), RandomPosition(session.Result));
                    if (random.Next(2) == 0) range = new TextSelection(CompareSide.Result, range.Caret);
                    if (range.IsEmpty && text.Length == 0) continue;
                    session.ReplaceText(range, text);
                }

                AssertConsistent(session);
                history.Add((GetResult(session), session.OpenCount));
            }

            // Whatever happened, each version can still be taken completely.
            foreach (var (choice, text) in new[] { (MergeChoice.Left, texts[0]), (MergeChoice.Right, texts[1]), (MergeChoice.Base, texts[2]) })
            {
                // On the way there the text can become empty. The line it keeps then is replaced the second time.
                int count = session.Hunks.Length;
                TakeAll(session, choice);
                AssertConsistent(session);
                count += session.Hunks.Length;
                TakeAll(session, choice);
                AssertConsistent(session);
                Assert.Equal(text, GetResult(session));
                for (int i = 0; i < count; i++) session.Undo();
            }

            for (int i = history.Count - 1; i >= 0; i--)
            {
                Assert.Equal(history[i], (GetResult(session), session.OpenCount));
                session.Undo();
            }

            Assert.False(session.CanUndo);
            Assert.False(session.IsModified);
            while (session.CanRedo) session.Redo();
            AssertConsistent(session);
        }

        string Join(List<string> lines) => string.Join('\n', lines);

        string Vary(List<string> lines) => Join([.. lines.SelectMany<string, string>(line => random.Next(6) switch
        {
            0 => [words[random.Next(words.Length)]],
            1 => [line, words[random.Next(words.Length)]],
            2 => [],
            _ => [line],
        })]);

        TextPosition RandomPosition(TextDocument document)
        {
            int line = random.Next(document.LineCount);
            return new TextPosition(line, random.Next(document.GetLineText(line).Length + 1));
        }
    }
}
