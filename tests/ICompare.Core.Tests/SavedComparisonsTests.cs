using ICompare.Core.Diff;
using ICompare.Core.Folders;
using ICompare.Core.Settings;
using ICompare.Core.Tidying;

namespace ICompare.Core.Tests;

public sealed class SavedComparisonsTests : IDisposable
{
    private static readonly HistoryEntry Shop = new("folders", "/old/shop", "/new/shop") { LastUsedUtc = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc) };

    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-saved").FullName;

    private string FilePath => Path.Combine(_folder, "ICompare", "saved.json");

    public void Dispose() => Directory.Delete(_folder, true);

    private string[] ReadNames() => [.. new SavedComparisons(FilePath).Read().Select(comparison => comparison.Name)];

    private void WriteFile(string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, text);
    }

    [Fact]
    public void All_options_come_back()
    {
        var saved = new SavedComparisons(FilePath);
        Assert.Empty(saved.Read());
        var folders = new SavedComparison("Shop", Shop)
        {
            Folders = new SavedFolderOptions
            {
                Mode = FolderCompareMode.Contents, Filter = "*.cs;-bin", Shown = ItemFilter.LeftNewerOrOnly, Sort = new FolderSort(FolderColumn.Modified, CompareSide.Right, true),
                Ignored = ["a/b.txt", "c"], Aligned = [new SavedPair("", "old.txt", "new.txt")],
            },
        };
        var text = new SavedComparison("Prices", new HistoryEntry("text", "/a", "sftp://me@host/b", IsKindChosen: true))
        {
            ShowsOnlyDifferences = true,
            ComparesNumbers = true,
            Text = new CompareOptions
            {
                IgnoreCase = true, IgnoreLineEndings = false, Whitespace = WhitespaceMode.IgnoreAmount,
                Unimportant = new UnimportantText { Comments = false, Patterns = "\\d+\nv.*" },
            },
            Tidy = new TidyOptions(SortsNames: true),
        };
        var pictures = new SavedComparison("Logo", new HistoryEntry("image", "/a.png", "/b.png")) { Pictures = new SavedPictureOptions("Slider", 12, true) };
        foreach (var comparison in new[] { folders, text, pictures }) saved.Save(comparison);
        Assert.Equal([pictures, text, folders], new SavedComparisons(FilePath).Read());
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(FilePath)!));
    }

    [Fact]
    public void The_same_name_is_the_same_comparison()
    {
        var saved = new SavedComparisons(FilePath);
        foreach (string name in new[] { "Version 10", "version 9", "Shop" }) saved.Save(new SavedComparison(name, Shop));
        Assert.Equal(["Shop", "version 9", "Version 10"], ReadNames());
        saved.Save(new SavedComparison("SHOP", Shop) { ShowsOnlyDifferences = true });
        Assert.Equal(["SHOP", "version 9", "Version 10"], ReadNames());
        Assert.True(saved.Read()[0].ShowsOnlyDifferences);

        // Another name, only another spelling, and the name of another one.
        saved.Rename("shop", "Web shop");
        saved.Rename("Version 9", "Version 9");
        Assert.Equal(["Version 9", "Version 10", "Web shop"], ReadNames());
        saved.Rename("web shop", "version 10");
        Assert.Equal(["Version 9", "version 10"], ReadNames());
        Assert.True(saved.Read()[1].ShowsOnlyDifferences);
        saved.Rename("nobody", "somebody");
        saved.Remove("VERSION 9");
        saved.Remove("nobody");
        Assert.Equal(["version 10"], ReadNames());
    }

    [Fact]
    public void Tells_if_something_has_changed()
    {
        var saved = new SavedComparison("Shop", Shop) { Folders = new SavedFolderOptions { Ignored = ["a"], Aligned = [new SavedPair("x", "a", "b")] } };
        Assert.True(saved.IsSame(new SavedComparison("", Shop with { Left = "/old/../old/shop", LastUsedUtc = default })
        {
            Folders = new SavedFolderOptions { Ignored = ["a"], Aligned = [new SavedPair("x", "a", "b")] },
        }));
        Assert.False(saved.IsSame(saved with { Comparison = Shop with { Left = "/old" } }));
        Assert.False(saved.IsSame(saved with { Comparison = Shop with { Kind = "text" } }));
        Assert.False(saved.IsSame(saved with { ShowsOnlyDifferences = true }));
        Assert.False(saved.IsSame(saved with { Folders = null }));
        Assert.False(saved.IsSame(saved with { Folders = saved.Folders with { Ignored = ["b"] } }));
        Assert.False(saved.IsSame(saved with { Folders = saved.Folders with { Aligned = [] } }));
        Assert.False(saved.IsSame(saved with { Folders = saved.Folders with { Filter = "*.cs" } }));
    }

    [Fact]
    public async Task Folders_are_compared_with_the_saved_options()
    {
        string left = Path.Combine(_folder, "left"), right = Path.Combine(_folder, "right");
        foreach (string file in new[] { "left/a.txt", "left/docs/old.txt", "left/skip.log", "left/temp/x.txt", "right/a.txt", "right/docs/new.txt" })
        {
            string path = Path.Combine(_folder, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "same");
        }

        var session = await FolderCompareSession.OpenAsync(left, right, FolderCompareOptions.Default with { Mode = FolderCompareMode.Contents, Filter = "-*.log" });
        FolderItem Find(string name) => FolderCompareSession.EnumerateItems(session.Root).Single(item => item.Name == name);
        await session.SetIgnoredAsync([Find("temp")], true);
        await session.AlignAsync(Find("old.txt"), Find("new.txt"));
        await session.CompareContentsAsync();
        Assert.Equal((2, 0, 0, 2), Count());
        var options = SavedFolderOptions.Create(session.Options, ItemFilter.All, default);
        Assert.Equal(["temp"], options.Ignored);
        Assert.Equal([new SavedPair("docs", "old.txt", "new.txt")], options.Aligned);

        new SavedComparisons(FilePath).Save(new SavedComparison("Shop", Shop) { Folders = options });
        var again = new SavedComparisons(FilePath).Read()[0].Folders!.ToCompareOptions();
        Assert.Equal(options, SavedFolderOptions.Create(again, ItemFilter.All, default));
        session = await FolderCompareSession.OpenAsync(left, right, again);
        await session.CompareContentsAsync();
        Assert.Equal((2, 0, 0, 2), Count());

        (int, int, int, int) Count() =>
            (session.Root.GetCount(ItemStatus.Same), session.Root.GetCount(ItemStatus.LeftOnly), session.Root.GetCount(ItemStatus.RightOnly), session.Root.GetCount(ItemStatus.Ignored));
    }

    [Fact]
    public void What_a_newer_version_has_saved_stays_in_the_file()
    {
        const string Newer = """{ "name": "New", "comparison": { "kind": "folders", "left": "/a", "right": "/b" }, "folders": { "mode": "guess" } }""";
        const string Known = """{ "name": "Known", "comparison": { "kind": "folders", "left": "/a", "right": "/b" }, "folders": { "filter": "*.cs" }, "colour": "red" }""";
        WriteFile($$"""{ "comparisons": [ {{Newer}}, {{Known}}, null, 5, { "name": "Half" }, { "name": "", "comparison": { "kind": "text", "left": "/a", "right": "/b" } } ] }""");
        var saved = new SavedComparisons(FilePath);
        Assert.Equal(("Known", "*.cs"), (Assert.Single(saved.Read()).Name, saved.Read()[0].Folders!.Filter));
        saved.Save(new SavedComparison("Shop", Shop));
        Assert.Equal(["Known", "Shop"], ReadNames());
        string text = File.ReadAllText(FilePath);
        Assert.Contains("guess", text);
        Assert.Contains("Half", text);
        Assert.Contains("red", text);
    }

    [Theory]
    [InlineData("{ \"comparisons\": null }", false)]
    [InlineData("{ \"comparisons\": [ { \"name\": \"Shop\" ", true)]
    [InlineData("", true)]
    public void A_damaged_file_is_kept(string json, bool isDamaged)
    {
        WriteFile(json);
        Assert.Empty(ReadNames());
        new SavedComparisons(FilePath).Save(new SavedComparison("Shop", Shop));
        Assert.Equal(["Shop"], ReadNames());
        Assert.Equal(isDamaged, File.Exists(FilePath + ".damaged"));
        if (isDamaged) Assert.Equal(json, File.ReadAllText(FilePath + ".damaged"));
    }

    [Theory]
    [InlineData("\"folders\": { \"filter\": null }")]
    [InlineData("\"folders\": { \"ignored\": [ null ] }")]
    [InlineData("\"folders\": { \"aligned\": [ { \"folder\": \"a\" } ] }")]
    [InlineData("\"folders\": { \"aligned\": [ null ] }")]
    [InlineData("\"text\": { \"unimportant\": { \"patterns\": null } }")]
    [InlineData("\"pictures\": { \"tolerance\": 3 }")]
    public void Incomplete_options_do_no_harm(string options)
    {
        WriteFile($$"""{ "comparisons": [ { "name": "Shop", "comparison": { "kind": "text", "left": "/a", "right": "/b" }, {{options}} } ] }""");
        Assert.Empty(ReadNames());
    }
}
