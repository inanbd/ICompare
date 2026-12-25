using System.Text.Json;
using ICompare.Core.Folders;
using ICompare.Core.Settings;

namespace ICompare.Core.Tests.Folders;

public sealed class DetailFilterTests : IDisposable
{
    // Clocks go forward at 2:00 on 29 March 2026 and back at 3:00 on 25 October 2026.
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    private readonly TestFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    [Theory]
    [InlineData(null, null, "a/one b/three b/two empty")]
    [InlineData(2, null, "b/three b/two")]
    [InlineData(null, 2, "a/one b/two empty")]
    [InlineData(2, 2, "b/two")]
    [InlineData(0, 0, "empty")]
    [InlineData(4, null, "")]
    [InlineData(3, 1, "")]
    public async Task FiltersBySize(int? min, int? max, string expected)
    {
        foreach (var (path, text) in new[] { ("a/one", "1"), ("b/two", "12"), ("b/three", "123"), ("empty", "") }) _folders.WriteBoth(path, text);
        Assert.Equal(expected, await List(new DetailFilter { MinSize = min, MaxSize = max }));
    }

    [Fact]
    public async Task APairStaysTogetherIfOneOfTheTwoFits()
    {
        // What was changed on one side must not look as if it was only there.
        _folders.Write(CompareSide.Left, "changed", "new");
        _folders.Write(CompareSide.Right, "changed", "old", -60 * 24 * 30);
        _folders.Write(CompareSide.Left, "grown", "long text");
        _folders.Write(CompareSide.Right, "grown", "x");
        _folders.Write(CompareSide.Right, "old", "old", -60 * 24 * 30);
        _folders.Write(CompareSide.Right, "folder/old", "old", -60 * 24 * 30);
        _folders.Write(CompareSide.Right, "gone/new", "new");
        _folders.Write(CompareSide.Right, "gone/old", "old", -60 * 24 * 30);
        var days = new DetailFilter { Limit = DateLimit.Days, FirstDay = DateOnly.FromDateTime(TestFolders.Noon.AddDays(-2)) };
        var session = await _folders.Open(new FolderCompareOptions { Details = days });
        Assert.Equal("changed:LeftNewer gone/new:RightOnly grown:Different", Describe(session));
        Assert.Equal("grown:Different", Describe(await _folders.Open(new FolderCompareOptions { Details = new DetailFilter { MinSize = 5 } })));

        // What is not in the list is left alone, and so are the folders around it.
        var plan = FolderPlan.Synchronize(session.Root, SyncMode.MirrorToRight);
        Assert.Equal((2, 1), (plan.CopyCount, plan.DeleteCount));
        var result = await session.RunAsync(plan, _folders);
        Assert.Equal((2, 1), (result.Copied, result.Deleted));
        Assert.Equal(["changed", "folder", "folder/old", "gone", "gone/old", "grown", "old"], _folders.Read(CompareSide.Right).Keys);
        Assert.Equal("new", _folders.Read(CompareSide.Right)["changed"].Text);
    }

    [Fact]
    public async Task ChangesInTheLastDaysAreFound()
    {
        var now = DateTime.UtcNow;
        foreach (var (name, hours) in new[] { ("now", 0), ("today", 5), ("this week", 100), ("last month", 24 * 20), ("in the future", -48) })
        {
            File.SetLastWriteTimeUtc(_folders.Write(CompareSide.Left, name, "1"), now.AddHours(-hours));
        }

        Assert.Equal("in the future now", await List(new DetailFilter { Limit = DateLimit.Within, Count = 4, Unit = TimeUnit.Hours }));
        Assert.Equal("in the future now this week today", await List(new DetailFilter { Limit = DateLimit.Within }));
        Assert.Equal("in the future last month now this week today", await List(new DetailFilter { Limit = DateLimit.Within, Count = 1, Unit = TimeUnit.Months }));
        Assert.Equal("last month", await List(new DetailFilter { Limit = DateLimit.Before }));
        Assert.Equal("last month this week", await List(new DetailFilter { Limit = DateLimit.Before, Count = 3 }));
        Assert.Equal("", await List(new DetailFilter { Limit = DateLimit.Before, Count = 100_000, Unit = TimeUnit.Years }));
    }

    [Theory]
    [InlineData(1, TimeUnit.Hours, "2026-03-29T11:00:00")]
    [InlineData(2, TimeUnit.Days, "2026-03-27T12:00:00")]
    [InlineData(2, TimeUnit.Weeks, "2026-03-15T12:00:00")]
    [InlineData(1, TimeUnit.Months, "2026-02-28T13:00:00")] // 14:00 in Berlin, as it is now.
    [InlineData(2, TimeUnit.Years, "2024-03-29T13:00:00")]
    [InlineData(int.MaxValue, TimeUnit.Weeks, "0001-01-01T00:00:00")]
    public void MonthsAndYearsFollowTheCalendar(int count, TimeUnit unit, string expected)
    {
        var filter = new DetailFilter { Limit = DateLimit.Within, Count = count, Unit = unit };
        Assert.Equal(DateTime.Parse(expected), new DateTime(filter.Resolve(new DateTime(2026, 3, 29, 12, 0, 0), Berlin).From));
    }

    [Theory]
    [InlineData("2026-03-29", "2026-03-29", "2026-03-28T23:00:00", "2026-03-29T22:00:00")]
    [InlineData("2026-10-25", "2026-10-26", "2026-10-24T22:00:00", "2026-10-26T23:00:00")]
    [InlineData("0001-01-01", "9999-12-31", "0001-01-01T00:00:00", "9999-12-31T23:59:59.9999999")]
    public void DaysAreThoseOfTheUser(string first, string last, string from, string to)
    {
        var filter = new DetailFilter { Limit = DateLimit.Days, FirstDay = DateOnly.Parse(first), LastDay = DateOnly.Parse(last) };
        var check = filter.Resolve(new DateTime(2026, 6, 1), Berlin);
        Assert.Equal((DateTime.Parse(from), DateTime.Parse(to)), (new DateTime(check.From), new DateTime(check.To)));
    }

    [Fact]
    public void WhatHasNoDateIsShown()
    {
        var item = new FolderItem(null, "a", null) { Left = new FileDetails(5, 0, FileAttributes.Normal) };
        Assert.True(new DetailFilter { Limit = DateLimit.Within }.Resolve().Matches(item));
        Assert.False(new DetailFilter { Limit = DateLimit.Within, MinSize = 6 }.Resolve().Matches(item));
        item.Problem = "Nobody knows how large it is.";
        Assert.True(new DetailFilter { MinSize = 6 }.Resolve().Matches(item));
    }

    [Fact]
    public void FiltersAreSaved()
    {
        var filter = new DetailFilter { MinSize = 5, Limit = DateLimit.Days, FirstDay = new DateOnly(2026, 1, 31) };
        var saved = SavedFolderOptions.Create(FolderCompareOptions.Default with { Details = filter }, ItemFilter.All, default);
        var read = JsonSerializer.Deserialize<SavedFolderOptions>(JsonSerializer.Serialize(saved, JsonFile.Options), JsonFile.Options)!;
        Assert.Equal(saved, read);
        Assert.Equal(filter, read.ToCompareOptions().Details);
        Assert.NotEqual(saved, saved with { Details = null });

        // As older versions have written it.
        Assert.True(JsonSerializer.Deserialize<SavedFolderOptions>("""{ "filter": "*.cs" }""", JsonFile.Options)!.ToCompareOptions().Details.IsEmpty);
        Assert.True(new DetailFilter { Limit = DateLimit.Days }.IsEmpty);
    }

    private static string Describe(FolderCompareSession session) => string.Join(' ', FolderCompareSession.EnumerateItems(session.Root)
        .Where(item => item is not FolderNode).Select(item => $"{item.GetRelativePath()}:{item.Status}").Order(StringComparer.Ordinal));

    private async Task<string> List(DetailFilter filter)
    {
        var session = await _folders.Open(new FolderCompareOptions { Details = filter });
        return string.Join(' ', FolderCompareSession.EnumerateItems(session.Root).Where(item => item is not FolderNode).Select(item => item.GetRelativePath()).Order(StringComparer.Ordinal));
    }
}
