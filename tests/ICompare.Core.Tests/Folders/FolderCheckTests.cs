using ICompare.Core.Folders;
using ICompare.Core.Tests.Archives;
using ICompare.Core.Text;

namespace ICompare.Core.Tests.Folders;

public sealed class FolderCheckTests : IDisposable
{
    private readonly TestFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    private static string Describe(FolderCheckResult result, CompareSide side) =>
        $"{result.Checked}: {string.Join(", ", result.Broken.Select(file => $"{file.File.GetName(side)} {(file.Obstacle is null ? string.Join('+', file.Problems.Select(problem => problem.Position.Line + 1)) : "unreadable")}"))}";

    [Fact]
    public async Task FindsBrokenFilesOfOneSideInTheSelection()
    {
        _folders.WriteBoth("web/sub/page.html", "<div>\n</div></b>");
        _folders.Write(CompareSide.Left, "web/style.css", "a {\ncolor red;\n}\n}");
        _folders.Write(CompareSide.Right, "web/style.css", "a { }");
        _folders.WriteBoth("web/readme.txt", "{");
        _folders.WriteBoth("web/good.json", "{}");
        _folders.Write(CompareSide.Right, "web/only.json", "{");
        _folders.WriteBoth("other.js", "let = = 1;");
        _folders.WriteBoth("empty.json", "");
        using var stop = new CancellationTokenSource();
        var session = await _folders.Open();
        var progress = new List<double>();
        var web = TestFolders.Find(session, "web");

        // Selected together with something inside of it. That does not count twice.
        var result = await session.FindProblemsAsync([web, TestFolders.Find(session, "web/style.css")], CompareSide.Left, new Recorder(progress.Add));
        Assert.Equal("3: page.html 2, style.css 2+4", Describe(result, CompareSide.Left));
        Assert.Equal(1, progress.Max(), 0.001);
        Assert.Equal("4: page.html 2, only.json 1", Describe(await session.FindProblemsAsync([web], CompareSide.Right), CompareSide.Right));
        Assert.Equal("1: other.js 1", Describe(await session.FindProblemsAsync([TestFolders.Find(session, "other.js")], CompareSide.Left), CompareSide.Left));
        Assert.Equal("1: empty.json 1", Describe(await session.FindProblemsAsync([TestFolders.Find(session, "empty.json")], CompareSide.Left), CompareSide.Left));
        Assert.Equal("0: ", Describe(await session.FindProblemsAsync([TestFolders.Find(session, "web/readme.txt")], CompareSide.Left), CompareSide.Left));

        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.FindProblemsAsync([web], CompareSide.Left, null, stop.Token));
    }

    [Fact]
    public async Task TellsWhichFilesCannotBeRead()
    {
        _folders.WriteBoth("a.json", "{}");
        _folders.WriteBoth("b.json", "{");
        var session = await _folders.Open();
        File.Delete(Path.Combine(_folders.Left, "a.json"));
        Assert.Equal("2: a.json unreadable, b.json 1", Describe(await session.FindProblemsAsync([.. session.Root.Children], CompareSide.Left), CompareSide.Left));
    }

    [Theory]
    [InlineData("broken.7z")]
    [InlineData("broken.zip")]
    public async Task LooksIntoArchives(string name)
    {
        var session = await FolderCompareSession.OpenAsync(ArchiveTests.GetFile(name), NoFile.Path, FolderCompareOptions.Default);
        var result = await session.FindProblemsAsync([.. session.Root.Children], CompareSide.Left);
        Assert.Equal("3: broken.xml 3, broken.json 2", Describe(result, CompareSide.Left));
    }

    private sealed class Recorder(Action<double> record) : IProgress<double>
    {
        public void Report(double value)
        {
            lock (this) record(value);
        }
    }
}
