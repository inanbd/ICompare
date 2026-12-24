using ICompare.Core.Settings;

namespace ICompare.Core.Tests;

public sealed class HistoryTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-history").FullName;

    private string FilePath => Path.Combine(_folder, "ICompare", "history.json");

    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public void The_latest_comparison_comes_first()
    {
        var history = new History(FilePath);
        Assert.Empty(history.Read());
        var folders = new HistoryEntry("folders", "/site/new", "sftp://me@host/var/www") { LastUsedUtc = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc) };
        var merge = new HistoryEntry("merge", "/a", "/b", "/base", "/result", IsKindChosen: true);
        history.Add(folders);
        history.Add(merge);
        Assert.Equal([merge, folders], new History(FilePath).Read());

        // The same again only moves, and takes over what is new.
        var again = folders with { Kind = "text", Left = "/site/../site/new", LastUsedUtc = folders.LastUsedUtc.AddDays(1) };
        history.Add(again);
        Assert.Equal([again, merge], history.Read());
        Assert.Equal(DateTimeKind.Utc, history.Read()[0].LastUsedUtc.Kind);

        // The other way around, and without a base, it is something else.
        history.Add(merge with { Base = "" });
        history.Add(folders with { Left = folders.Right, Right = folders.Left });
        Assert.Equal(4, history.Read().Count);

        history.Remove(folders);
        history.Remove(folders);
        Assert.Equal(3, history.Read().Count);
        history.Clear();
        Assert.Empty(history.Read());
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(FilePath)!));
    }

    [Fact]
    public void Old_comparisons_are_forgotten()
    {
        var history = new History(FilePath);
        for (int i = 0; i < History.Capacity + 5; i++) history.Add(new HistoryEntry("text", $"/{i}", "/b"));
        var entries = history.Read();
        Assert.Equal((History.Capacity, "/104", "/5"), (entries.Count, entries[0].Left, entries[^1].Left));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ \"comparisons\": null }")]
    [InlineData("{ \"comparisons\": [ null, { \"kind\": \"text\", \"left\": \"/a\" }, 5 ] }")]
    [InlineData("{ \"comparisons\": [ { \"kind\": \"text\", \"left\": \"/a\" } ] }")]
    public void A_damaged_file_does_no_harm(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, json);
        var history = new History(FilePath);
        Assert.Empty(history.Read());
        history.Add(new HistoryEntry("text", "/a", "sftp://not valid:port/"));
        history.Add(new HistoryEntry("text", "/a", "sftp://not valid:port/"));
        Assert.Single(history.Read());
    }

    [Fact]
    public void A_file_that_cannot_be_read_for_a_moment_is_not_overwritten()
    {
        var history = new History(FilePath);
        var (first, second, third) = (new HistoryEntry("text", "/1", "/b"), new HistoryEntry("text", "/2", "/b"), new HistoryEntry("text", "/3", "/b"));
        history.Add(first);
        using (new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            history.Add(second);
            Assert.Empty(history.Read());
            Assert.ThrowsAny<IOException>(history.Clear);
        }

        Assert.Equal([first], history.Read());

        // Most of the time, waiting a little is enough.
        var locked = new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var other = new Thread(() =>
        {
            Thread.Sleep(40);
            locked.Dispose();
        });
        other.Start();
        history.Add(third);
        other.Join();
        Assert.Equal([third, first], history.Read());
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(FilePath)!));
    }

    [Fact]
    public void Comparing_goes_on_if_nothing_can_be_saved()
    {
        File.WriteAllText(Path.Combine(_folder, "file"), "");
        var history = new History(Path.Combine(_folder, "file", "history.json"));
        history.Add(new HistoryEntry("text", "/a", "/b"));
        Assert.Empty(history.Read());
        Assert.ThrowsAny<IOException>(history.Clear);
    }
}
