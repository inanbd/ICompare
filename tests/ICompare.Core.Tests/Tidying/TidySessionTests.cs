using ICompare.Core.Diff;
using ICompare.Core.Editing;
using ICompare.Core.Text;
using ICompare.Core.Tidying;

namespace ICompare.Core.Tests.Tidying;

/// <summary>Comparing the tidied up version of two files.</summary>
public sealed class TidySessionTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-tests-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Write(string name, string text)
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllText(path, text);
        return path;
    }

    private static Task<TextCompareSession> TidyAsync(TextCompareSession session, bool sortsNames = false) => session.TidyAsync(new TidyOptions(sortsNames), CompareOptions.Default);

    [Fact]
    public async Task OnlyRealDifferencesAreLeft()
    {
        string left = Write("left.json", """{"name":"Lamp","price":12,"tags":["a","b"]}""");
        string right = Write("right.json", "{\r\n    \"name\": \"Lamp\",\r\n    \"price\": 13,\r\n    \"tags\": [ \"a\", \"b\" ]\r\n}\r\n");
        using var session = await TextCompareSession.OpenAsync(left, right, CompareOptions.Default);
        Assert.True(session.CanTidy);
        Assert.False(session.IsTidied);

        using var tidied = await TidyAsync(session);
        Assert.True(tidied.IsTidied);
        Assert.False(tidied.CanTidy);
        Assert.Equal((left, right), (tidied.GetPath(CompareSide.Left), tidied.GetPath(CompareSide.Right)));
        var hunk = Assert.Single(tidied.Diff.Hunks);
        Assert.Equal("  \"price\": 12,", tidied.Left.GetLineText(hunk.LeftStart));
        Assert.Equal("  \"price\": 13,", tidied.Right.GetLineText(hunk.RightStart));

        // Every line knows where it comes from, and the other way round.
        Assert.Equal(new TextPosition(0, 15), tidied.GetPlaceInFile(CompareSide.Left, 2));
        Assert.Equal(new TextPosition(2, 4), tidied.GetPlaceInFile(CompareSide.Right, 2));
        Assert.Equal(2, tidied.FindTidiedLine(CompareSide.Left, new TextPosition(0, 20)));
        Assert.Equal(2, tidied.FindTidiedLine(CompareSide.Right, new TextPosition(2, 9)));
        Assert.Equal(0, tidied.FindTidiedLine(CompareSide.Left, new TextPosition(0, 0)));
    }

    [Fact]
    public async Task ATidiedUpTextCannotBeChanged()
    {
        using var session = await TextCompareSession.OpenAsync(Write("left.css", "a{color:red}"), Write("right.css", "a{color:blue}"), CompareOptions.Default);
        using var tidied = await TidyAsync(session);
        Assert.StartsWith("This is not how the text looks in the file.", tidied.GetObstacle(CompareSide.Left));
        Assert.Throws<InvalidOperationException>(() => { tidied.CopyHunk(0, CompareSide.Left); });
        Assert.Null(session.GetObstacle(CompareSide.Left));
    }

    [Fact]
    public async Task UnsavedChangesCountToo()
    {
        using var session = await TextCompareSession.OpenAsync(Write("left.css", "a{color:red}"), Write("right.css", "a {\n  color: blue;\n}\n"), CompareOptions.Default);
        var editor = new TextEditor(session);
        editor.Select(CompareSide.Left, 0, 8, 3);
        editor.Type("blue");
        using (var tidied = await TidyAsync(session)) Assert.True(tidied.Diff.IsIdentical);

        // Closing the tidied up version does not close the files.
        Assert.True(session.IsModified(CompareSide.Left));
        await session.SaveAsync(CompareSide.Left);
        Assert.Equal("a{color:blue}", File.ReadAllText(Path.Combine(_folder, "left.css")));
    }

    [Fact]
    public async Task AMissingFileStaysEmpty()
    {
        using var session = await TextCompareSession.OpenAsync(NoFile.Path, Write("right.xml", "<a><b/></a>"), CompareOptions.Default);
        using var tidied = await TidyAsync(session);
        Assert.False(tidied.HasFile(CompareSide.Left));
        Assert.Equal((1, 3), (tidied.Left.LineCount, tidied.Right.LineCount));
        Assert.Equal(0, tidied.FindTidiedLine(CompareSide.Left, default));
    }

    [Theory]
    [InlineData("left.txt", "right.txt", false)]
    [InlineData("left.json", "right.txt", true)] // Such as a temporary copy with another name.
    [InlineData("left.json", "right.xml", true)]
    [InlineData("left.json", "right.cs", false)]
    public async Task BothSidesMustHaveRules(string left, string right, bool expected)
    {
        using var session = await TextCompareSession.OpenAsync(Write(left, "1"), Write(right, "1"), CompareOptions.Default);
        Assert.Equal(expected, session.CanTidy);
    }

    [Fact]
    public async Task OptionsCanBeChangedInATidiedUpText()
    {
        using var session = await TextCompareSession.OpenAsync(Write("left.json", """{"A":1}"""), Write("right.json", """{ "a": 1 }"""), CompareOptions.Default);
        using var tidied = await TidyAsync(session);
        Assert.Equal(1, tidied.Diff.ImportantCount);
        await tidied.SetOptionsAsync(new CompareOptions { IgnoreCase = true });
        Assert.Equal(0, tidied.Diff.ImportantCount);
    }

    [Fact]
    public async Task StopsWhenCancelled()
    {
        using var session = await TextCompareSession.OpenAsync(Write("left.json", "[]"), Write("right.json", "[ ]"), CompareOptions.Default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.TidyAsync(new TidyOptions(), CompareOptions.Default, null, new CancellationToken(canceled: true)));
    }
}
