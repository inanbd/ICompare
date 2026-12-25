using ICompare.Core.Checking;
using ICompare.Core.Diff;
using ICompare.Core.Editing;
using ICompare.Core.Merge;
using ICompare.Core.Text;

namespace ICompare.Core.Tests.Checking;

public sealed class ProblemFinderTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-tests-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Write(string name, string text)
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllText(path, text);
        return path;
    }

    private Task<TextCompareSession> CompareAsync(string left, string leftText, string right, string rightText) =>
        TextCompareSession.OpenAsync(Write(left, leftText), Write(right, rightText), CompareOptions.Default);

    private static ProblemFinder Find(ITextSession session) => new(session, TimeSpan.FromMilliseconds(20));

    private static string Describe(ProblemFinder finder) => string.Join(' ', finder.Problems.Select(problem => $"{problem.Side}{problem.Problem.Position.Line + 1}"));

    private static TextSelection At(CompareSide side, int line, int column, int length = 0) => new(side, new TextPosition(line, column), new TextPosition(line, column + length));

    [Fact]
    public async Task FollowsEditsOnBothSides()
    {
        using var session = await CompareAsync("a.json", "{\n\"a\": 1,\n}", "b.json", "{\n\"a\": 1\n}");
        using var finder = Find(session);
        int changes = 0;
        finder.Changed += (_, _) => Interlocked.Increment(ref changes);
        await finder.Completion;
        Assert.Equal("Left2", Describe(finder));
        Assert.Single(finder.GetProblems(CompareSide.Left, 1));
        Assert.Empty(finder.GetProblems(CompareSide.Left, 0));
        Assert.Empty(finder.GetProblems(CompareSide.Right, 1));

        // The same mistake in another line. Until that is known, nothing is marked at a wrong place.
        session.ReplaceText(At(CompareSide.Left, 0, 1), "\n");
        Assert.Empty(finder.GetProblems(CompareSide.Left, 1));
        Assert.Equal("Left2", Describe(finder));
        await finder.Completion;
        Assert.Equal("Left3", Describe(finder));

        session.ReplaceText(At(CompareSide.Right, 1, 5, 1), "x");
        session.ReplaceText(At(CompareSide.Left, 2, 6, 1), "");
        await finder.Completion;
        Assert.Equal("Right2", Describe(finder));
        await session.UndoAsync();
        await session.UndoAsync();
        await finder.Completion;
        Assert.Equal("Left3", Describe(finder));
        Assert.InRange(changes, 4, 8);
    }

    [Fact]
    public async Task WaitsUntilTheUserStopsTyping()
    {
        using var session = await CompareAsync("a.json", "[]", "b.json", "[]");
        using var finder = new ProblemFinder(session, TimeSpan.FromMilliseconds(300));
        await finder.Completion;
        int changes = 0;
        finder.Changed += (_, _) => Interlocked.Increment(ref changes);
        for (int i = 0; i < 20; i++) session.ReplaceText(At(CompareSide.Left, 0, 1 + i), i == 19 ? "x" : "1");
        await finder.Completion;
        Assert.Equal("Left1", Describe(finder));
        Assert.Equal(1, changes);
    }

    [Theory]
    [InlineData("a.txt", "b.txt", "")]
    [InlineData("a.cs", "b.cs", "")]
    [InlineData("a_LOCAL_12", "b.json", "Left1 Right1")]
    [InlineData("a.vue", "b.vue", "")]
    public async Task KnowsWhichFilesToCheck(string left, string right, string expected)
    {
        using var session = await CompareAsync(left, "{", right, "{");
        using var finder = Find(session);
        await finder.Completion;
        Assert.Equal(expected, Describe(finder));
    }

    [Fact]
    public async Task ASideWithoutAFileHasNoMistakes()
    {
        using var session = await TextCompareSession.OpenAsync(NoFile.Path, Write("b.json", "[1 2]"), CompareOptions.Default);
        using var finder = Find(session);
        await finder.Completion;
        Assert.Equal("Right1", Describe(finder));
    }

    [Fact]
    public async Task ChecksTheResultOfAMergeWithoutAName()
    {
        string left = Write("left.json", "{\n\"a\": 1,\n\"b\": 2\n}"), middle = Write("base.json", "{\n\"a\": 1\n}"), right = Write("right.json", "{\n\"a\": 1\n}");
        using var session = await MergeSession.OpenAsync(left, middle, right, null);
        using var finder = Find(session);
        await finder.Completion;
        Assert.Equal("", Describe(finder));
        session.ReplaceText(At(CompareSide.Result, 1, 6, 1), "");
        await finder.Completion;
        Assert.Equal("Result2", Describe(finder));
    }

    [Fact]
    public async Task StopsWhenItIsClosed()
    {
        var session = await CompareAsync("a.json", "[" + string.Concat(Enumerable.Repeat("1,\n", 3_000_000)) + "2]", "b.json", "[]");
        var finder = Find(session);
        finder.Changed += (_, _) => Assert.Fail("It is closed.");
        finder.Dispose();
        session.Dispose();
        await finder.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(finder.Problems);
    }
}
