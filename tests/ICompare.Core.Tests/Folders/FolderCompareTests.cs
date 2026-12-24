using System.Diagnostics;
using ICompare.Core.Folders;

namespace ICompare.Core.Tests.Folders;

public sealed class FolderCompareTests : IDisposable
{
    private readonly TestFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    [Theory]
    //          right text, minutes, size and date, date differs, contents
    [InlineData("text", 0, ItemStatus.Same, ItemStatus.Same, ItemStatus.Same)]
    [InlineData("text", 0.02, ItemStatus.Same, ItemStatus.Same, ItemStatus.Same)]
    [InlineData("text", 5, ItemStatus.RightNewer, ItemStatus.Same, ItemStatus.Same)]
    [InlineData("TEXT", 0, ItemStatus.Same, ItemStatus.Same, ItemStatus.Different)]
    [InlineData("TEXT", 5, ItemStatus.RightNewer, ItemStatus.RightNewer, ItemStatus.RightNewer)]
    [InlineData("TEXT", -5, ItemStatus.LeftNewer, ItemStatus.LeftNewer, ItemStatus.LeftNewer)]
    [InlineData("longer", 0, ItemStatus.Different, ItemStatus.Different, ItemStatus.Different)]
    [InlineData("longer", 5, ItemStatus.RightNewer, ItemStatus.RightNewer, ItemStatus.RightNewer)]
    public async Task JudgesPairsOfFiles(string right, double minutes, ItemStatus quick, ItemStatus smart, ItemStatus full)
    {
        _folders.Write(CompareSide.Left, "a.txt", "text");
        _folders.Write(CompareSide.Right, "a.txt", right, minutes);
        foreach (var (mode, expected) in new[]
        {
            (FolderCompareMode.SizeAndDate, quick), (FolderCompareMode.ContentsIfDateDiffers, smart), (FolderCompareMode.Contents, full),
        })
        {
            var session = await _folders.Open(new FolderCompareOptions { Mode = mode });
            Assert.Equal(expected, session.Root.Children.Single().Status);
            Assert.Equal(1, session.Root.GetCount(expected));
        }
    }

    [Fact]
    public async Task SummarizesFolders()
    {
        _folders.WriteBoth("same/deep/a.txt", "1");
        _folders.WriteBoth("mixed/deep/a.txt", "1");
        _folders.Write(CompareSide.Left, "mixed/deep/b.txt", "1");
        _folders.Write(CompareSide.Right, "mixed/c.txt", "1");
        _folders.Write(CompareSide.Left, "only/x/y.txt", "1");
        Directory.CreateDirectory(Path.Combine(_folders.Right, "empty"));

        var session = await _folders.Open();
        Assert.Equal(["empty", "mixed", "only", "same"], session.Root.Children.Select(child => child.Name));
        Assert.Equal(ItemStatus.RightOnly, TestFolders.Find(session, "empty").Status);
        Assert.Equal(ItemStatus.Different, TestFolders.Find(session, "mixed").Status);
        Assert.Equal(ItemStatus.LeftOnly, TestFolders.Find(session, "only").Status);
        Assert.Equal(ItemStatus.Same, TestFolders.Find(session, "same").Status);

        // b.txt, only, x and y.txt on the left; c.txt and empty on the right.
        Assert.Equal((2, 4, 2), (session.Root.GetCount(ItemStatus.Same), session.Root.GetCount(ItemStatus.LeftOnly), session.Root.GetCount(ItemStatus.RightOnly)));
        Assert.Equal(Path.Combine(_folders.Right, "only", "x"), TestFolders.Find(session, "only/x").GetPath(CompareSide.Right));
    }

    [Fact]
    public async Task FindsLateDifferencesInLargeFiles()
    {
        byte[] content = new byte[1_000_000];
        new Random(1).NextBytes(content);
        foreach (var (name, change) in new[] { ("equal", -1), ("first", 0), ("middle", 300_000), ("last", 999_999) })
        {
            string left = _folders.Write(CompareSide.Left, name, ""), right = _folders.Write(CompareSide.Right, name, "");
            File.WriteAllBytes(left, content);
            byte[] other = [.. content];
            if (change >= 0) other[change]++;
            File.WriteAllBytes(right, other);
        }

        var progress = new List<double>();
        var session = await FolderCompareSession.OpenAsync(_folders.Left, _folders.Right, new FolderCompareOptions { Mode = FolderCompareMode.Contents });
        Assert.Equal(4, session.Root.GetCount(ItemStatus.Pending));
        await session.CompareContentsAsync(new SynchronousProgress(progress.Add));
        Assert.Equal(["equal"], session.Root.Children.Where(child => child.Status == ItemStatus.Same).Select(child => child.Name));
        Assert.Equal(0, session.Root.GetCount(ItemStatus.Pending));
        Assert.Equal(1, progress[^1]);
    }

    [Fact]
    public async Task CancellingLeavesFilesUncompared()
    {
        for (int i = 0; i < 20; i++) _folders.WriteBoth($"{i}.txt", "same size");
        var session = await FolderCompareSession.OpenAsync(_folders.Left, _folders.Right, new FolderCompareOptions { Mode = FolderCompareMode.Contents });
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.CompareContentsAsync(null, cancelled.Token));
        Assert.Equal(ItemStatus.Pending, session.Root.Status);
        Assert.All(FolderPlan.Synchronize(session.Root, SyncMode.MirrorToRight).Skipped, item => Assert.Contains("not been compared", item.Reason));

        await session.CompareContentsAsync();
        Assert.Equal(ItemStatus.Same, session.Root.Status);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => FolderCompareSession.OpenAsync(_folders.Left, _folders.Right, FolderCompareOptions.Default, null, cancelled.Token));
    }

    [Fact]
    public async Task PairsNamesThatDifferInCase()
    {
        _folders.Write(CompareSide.Left, "Docs/ReadMe.txt", "a");
        _folders.Write(CompareSide.Right, "docs/README.txt", "a");
        var session = await _folders.Open();
        Assert.Equal(ItemStatus.Same, session.Root.Status);
        var file = TestFolders.Find(session, "Docs/ReadMe.txt");
        Assert.Equal(Path.Combine(_folders.Right, "docs", "README.txt"), file.GetPath(CompareSide.Right));
    }

    [Fact]
    public async Task PairsExactNamesFirstWhereCaseMatters()
    {
        _folders.Write(CompareSide.Left, "a", "1");
        _folders.Write(CompareSide.Left, "A", "2");
        if (File.ReadAllText(Path.Combine(_folders.Left, "a")) == "2") return; // The usual case on Windows.

        _folders.Write(CompareSide.Right, "a", "1");
        _folders.Write(CompareSide.Left, "b", "1");
        _folders.Write(CompareSide.Right, "B", "1");
        _folders.Write(CompareSide.Right, "b", "1");
        var session = await _folders.Open();
        Assert.Equal(["A|", "a|a", "b|b", "|B"], session.Root.Children.Select(child => $"{child.LeftName}|{child.RightName}"));
    }

    [Theory]
    [InlineData("", "bin bin/x.cs readme src src/a.cs src/a.tmp src/bin")]
    [InlineData("-bin", "readme src src/a.cs src/a.tmp")]
    [InlineData("-bin\\; -*.tmp", "readme src src/a.cs src/bin")]
    [InlineData("*.CS", "bin bin/x.cs src src/a.cs")]
    [InlineData("*.cs;readme;-bin/", "readme src src/a.cs")]
    [InlineData("*.*;-src", "bin bin/x.cs readme")]
    public async Task FiltersByName(string filter, string expected)
    {
        foreach (string path in new[] { "bin/x.cs", "readme", "src/a.cs", "src/a.tmp", "src/bin" }) _folders.WriteBoth(path, "1");
        var session = await _folders.Open(new FolderCompareOptions { Filter = filter });
        var paths = FolderCompareSession.EnumerateItems(session.Root).Select(item => Path.GetRelativePath(_folders.Left, item.GetPath(CompareSide.Left)).Replace('\\', '/'));
        Assert.Equal(expected.Split(' ').Order(StringComparer.Ordinal), paths.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task DoesNotFollowLinks()
    {
        _folders.WriteBoth("a/file", "1");
        File.WriteAllText(Path.Combine(_folders.Outside, "secret"), "1");
        Directory.CreateSymbolicLink(Path.Combine(_folders.Left, "a", "loop"), _folders.Left);
        Directory.CreateSymbolicLink(Path.Combine(_folders.Right, "a", "loop"), _folders.Left);
        Directory.CreateSymbolicLink(Path.Combine(_folders.Left, "out"), _folders.Outside);
        Directory.CreateSymbolicLink(Path.Combine(_folders.Right, "out"), _folders.Right);

        var session = await _folders.Open();
        Assert.Equal(["a", "file", "loop", "out"], FolderCompareSession.EnumerateItems(session.Root).Select(item => item.Name));
        Assert.Equal(ItemStatus.Same, TestFolders.Find(session, "a").Status);
        Assert.Equal(ItemStatus.Different, TestFolders.Find(session, "out").Status);
        var plan = FolderPlan.Synchronize(session.Root, SyncMode.MirrorToRight);
        Assert.Empty(plan.Actions);
        Assert.Contains("Links", Assert.Single(plan.Skipped).Reason);
    }

    [Fact]
    public async Task UnreadableFoldersAreNeverTakenForEmptyOnes()
    {
        if (!OperatingSystem.IsWindows() && Environment.UserName == "root") return; // Nothing is unreadable for root.
        _folders.WriteBoth("a/file", "1");
        _folders.WriteBoth("b", "1");
        string locked = Path.Combine(_folders.Left, "a");
        SetReadable(locked, false);
        try
        {
            var session = await _folders.Open();
            var folder = Assert.IsType<FolderNode>(TestFolders.Find(session, "a"));
            Assert.Equal((ItemStatus.Unreadable, 0), (folder.Status, folder.Children.Count));
            Assert.Equal(ItemStatus.Unreadable, session.Root.Status);
            foreach (var mode in Enum.GetValues<SyncMode>())
            {
                var plan = FolderPlan.Synchronize(session.Root, mode);
                Assert.Empty(plan.Actions);
                Assert.Single(plan.Skipped);
            }
        }
        finally
        {
            SetReadable(locked, true);
        }

        static void SetReadable(string path, bool isReadable)
        {
            if (OperatingSystem.IsWindows())
            {
                // S-1-1-0 is "Everyone" in every language, and RD the right to list a folder.
                string rule = isReadable ? "/remove:d *S-1-1-0" : "/deny *S-1-1-0:(RD)";
                using var process = Process.Start(new ProcessStartInfo("icacls", $"\"{path}\" {rule}") { RedirectStandardOutput = true })!;
                process.WaitForExit();
                Assert.Equal(0, process.ExitCode);
            }
            else
            {
                File.SetUnixFileMode(path, isReadable ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute : UnixFileMode.None);
            }
        }
    }

    [Fact]
    public async Task RefreshesEditedFiles()
    {
        _folders.WriteBoth("x/a.txt", "old");
        _folders.WriteBoth("x/b.txt", "old");
        var session = await _folders.Open();
        var file = TestFolders.Find(session, "x/a.txt");
        int changes = 0;
        session.Changed += (_, _) => changes++;

        await session.RefreshAsync([file]);
        Assert.Equal(0, changes);
        _folders.Write(CompareSide.Right, "x/a.txt", "new", 5);
        await session.RefreshAsync([file]);
        Assert.Equal((ItemStatus.RightNewer, 1), (file.Status, session.Root.GetCount(ItemStatus.RightNewer)));
        _folders.Write(CompareSide.Left, "x/a.txt", "new", 9);
        await session.RefreshAsync([file]);
        Assert.Equal((ItemStatus.Same, ItemStatus.Same, 2), (file.Status, session.Root.Status, session.Root.GetCount(ItemStatus.Same)));

        // Another program can also delete or create something. Afterwards there is nothing left to look at.
        File.Delete(Path.Combine(_folders.Left, "x", "a.txt"));
        File.Delete(Path.Combine(_folders.Right, "x", "a.txt"));
        _folders.Write(CompareSide.Left, "x/new.txt", "1");
        await session.RefreshAsync([file]);
        Assert.Equal(["b.txt", "new.txt"], file.Parent!.Children.Select(child => child.Name));
        changes = 0;
        await session.RefreshAsync([file]);
        Assert.Equal(0, changes);
        _folders.Write(CompareSide.Right, "x/new.txt", "1");
        await session.RefreshAsync([file.Parent]);
        Assert.Equal((ItemStatus.Same, 2), (session.Root.Status, session.Root.GetCount(ItemStatus.Same)));
    }

    [Fact]
    public async Task ReportsMissingFolders()
    {
        var error = await Assert.ThrowsAsync<DirectoryNotFoundException>(
            () => FolderCompareSession.OpenAsync(_folders.Left, Path.Combine(_folders.Right, "none"), FolderCompareOptions.Default));
        Assert.Contains("none", error.Message);
    }

    private sealed class SynchronousProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
