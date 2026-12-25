using ICompare.Core.Diff;
using ICompare.Core.Editing;
using ICompare.Core.Merge;
using ICompare.Core.Syntax;

namespace ICompare.Core.Tests.Syntax;

public sealed class SyntaxHighlighterTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-tests-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Write(string name, string text)
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllText(path, text);
        return path;
    }

    private static readonly string Lines = string.Concat(Enumerable.Repeat("int a;\n", 20_000));

    private static string Describe(SyntaxHighlighter syntax, CompareSide side, int line) =>
        string.Join(' ', syntax.GetTokens(side, line).Select(token => $"{token.Kind}{token.Start}-{token.End}"));

    private Task<TextCompareSession> CompareAsync(string left, string leftText, string right, string rightText) =>
        TextCompareSession.OpenAsync(Write(left, leftText), Write(right, rightText), CompareOptions.Default);

    [Fact]
    public async Task FollowsEditsAndGuessesWhatIsFarAwayFirst()
    {
        using var session = await CompareAsync("a.cs", Lines, "b.cs", Lines);
        using var syntax = new SyntaxHighlighter(session);
        int changes = 0;
        syntax.Changed += (_, _) => Interlocked.Increment(ref changes);
        Assert.Equal("Keyword0-3", Describe(syntax, CompareSide.Right, 15_000));
        await syntax.Completion;

        // An open comment goes on to the end of the file.
        session.ReplaceText(new TextSelection(CompareSide.Right, new TextPosition(5, 0), new TextPosition(5, 0)), "/*");
        changes = 0;
        Assert.Equal("Comment0-6", Describe(syntax, CompareSide.Right, 10));
        Assert.Equal("Keyword0-3", Describe(syntax, CompareSide.Right, 15_000));
        await syntax.Completion;
        Assert.Equal(1, changes);
        Assert.Equal("Comment0-6", Describe(syntax, CompareSide.Right, 15_000));
        Assert.Equal("Keyword0-3", Describe(syntax, CompareSide.Left, 15_000));

        // The end of the comment is near, so everything is known at once again.
        await session.UndoAsync();
        Assert.Equal("Keyword0-3", Describe(syntax, CompareSide.Right, 10));
        await syntax.Completion;
        Assert.Equal("Keyword0-3", Describe(syntax, CompareSide.Right, 15_000));
    }

    [Theory]
    [InlineData("a.cs", "b.txt", "C#", "C#")]
    [InlineData("a.tmp", "b.css", "CSS", "CSS")]
    [InlineData("a.js", "b.ts", "JavaScript", "TypeScript")]
    [InlineData("a.txt", "b.log", null, null)]
    public async Task TheOtherFileHelpsIfANameSaysNothing(string left, string right, string? leftLanguage, string? rightLanguage)
    {
        using var session = await CompareAsync(left, "a", right, "b");
        using var syntax = new SyntaxHighlighter(session);
        Assert.Equal(leftLanguage, syntax.GetLanguage(CompareSide.Left)?.Name);
        Assert.Equal(rightLanguage, syntax.GetLanguage(CompareSide.Right)?.Name);
        if (leftLanguage is null) Assert.Empty(syntax.GetTokens(CompareSide.Left, 0));
    }

    [Fact]
    public async Task KnowsAllDocumentsOfAMerge()
    {
        string left = Write("LOCAL", "int a; // l"), middle = Write("BASE", "int a;"), right = Write("REMOTE", "int a;");
        using var session = await MergeSession.OpenAsync(left, middle, right, Path.Combine(_folder, "a.cs"));
        using var syntax = new SyntaxHighlighter(session);
        Assert.Equal("Keyword0-3 Comment7-11", Describe(syntax, CompareSide.Left, 0));
        Assert.Equal("Keyword0-3 Comment7-11", Describe(syntax, CompareSide.Result, 0));
        Assert.Equal("Keyword0-3", Describe(syntax, CompareSide.Base, 0));
    }

    [Fact]
    public async Task AClosedFileIsNoProblem()
    {
        for (int i = 0; i < 20; i++)
        {
            var session = await CompareAsync("a.cs", Lines, "b.cs", Lines);
            var syntax = new SyntaxHighlighter(session);
            syntax.GetTokens(CompareSide.Left, 0);
            if (i % 2 == 0) syntax.Dispose();
            session.Dispose();
            await syntax.Completion;
            syntax.Dispose();
        }
    }
}
