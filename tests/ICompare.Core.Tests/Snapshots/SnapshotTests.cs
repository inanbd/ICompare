using System.IO.Compression;
using System.Text;
using ICompare.Core.Archives;
using ICompare.Core.Automation;
using ICompare.Core.Folders;
using ICompare.Core.Settings;
using ICompare.Core.Snapshots;
using ICompare.Core.Tests.Archives;
using ICompare.Core.Tests.Folders;
using ICompare.Core.Text;
using static ICompare.Core.Tests.Folders.TestFolders;

namespace ICompare.Core.Tests.Snapshots;

public sealed class SnapshotTests : IDisposable
{
    private readonly TestFolders _folders = new();

    private string File1 => Path.Combine(_folders.Outside, "Before.icsnap");

    public void Dispose() => _folders.Dispose();

    /// <summary>A snapshot of the right folder as it is now.</summary>
    private async Task<string> Take(SnapshotOptions? options = null, string name = "Before.icsnap")
    {
        string file = Path.Combine(_folders.Outside, name);
        Assert.Empty((await Snapshot.CreateAsync(_folders.Right, file, options ?? new SnapshotOptions())).Problems);
        return file;
    }

    private static async Task<FolderCompareSession> Open(string left, string right, FolderCompareMode mode = FolderCompareMode.ContentsIfDateDiffers)
    {
        var session = await FolderCompareSession.OpenAsync(left, right, new FolderCompareOptions { Mode = mode });
        await session.CompareContentsAsync();
        return session;
    }

    private static string Statuses(FolderCompareSession session) => string.Join(
        ", ", FolderCompareSession.EnumerateItems(session.Root).Where(item => item is not FolderNode).Select(item => $"{item.Name} {item.Status}"));

    [Theory]
    [InlineData(FolderCompareMode.SizeAndDate)]
    [InlineData(FolderCompareMode.ContentsIfDateDiffers)]
    [InlineData(FolderCompareMode.Contents)]
    public async Task Shows_what_has_changed_since_then(FolderCompareMode mode)
    {
        _folders.Write(CompareSide.Right, "changed.txt", "first");
        _folders.Write(CompareSide.Right, "gone.txt", "gone");
        _folders.Write(CompareSide.Right, "sub/deep/same.txt", "same");
        _folders.Write(CompareSide.Right, "empty.txt", "");
        Directory.CreateDirectory(Path.Combine(_folders.Right, "nothing"));
        string file = await Take();

        _folders.Write(CompareSide.Right, "changed.txt", "other", 60);
        _folders.Write(CompareSide.Right, "sub/new.txt", "new");
        File.Delete(Path.Combine(_folders.Right, "gone.txt"));
        var session = await Open(file, _folders.Right, mode);

        Assert.Equal("same.txt Same, new.txt RightOnly, changed.txt RightNewer, empty.txt Same, gone.txt LeftOnly", Statuses(session));
        Assert.Equal(ItemStatus.Same, Find(session, "nothing").Status);
        Assert.StartsWith("Snapshot from ", session.GetDescription(CompareSide.Left));
        Assert.Equal((false, false, true), (session.CanOpen(CompareSide.Left), session.CanChange(CompareSide.Left), session.CanOpen(CompareSide.Right)));
        Assert.Equal(Find(session, "changed.txt").Left.ModifiedUtc, Noon);
    }

    [Fact]
    public async Task Is_the_same_as_the_folder_right_after_it_was_made()
    {
        _folders.Write(CompareSide.Right, "ünïcödé “&\\u0041.txt".Replace('\\', '_'), "text");
        _folders.Write(CompareSide.Right, "sub/READ.me", "read");
        string big = _folders.Write(CompareSide.Right, "big.bin", "");
        var bytes = new byte[3_000_000];
        new Random(1).NextBytes(bytes);
        await File.WriteAllBytesAsync(big, bytes);
        File.SetAttributes(big, FileAttributes.ReadOnly);
        string file = await Take();

        foreach (var mode in Enum.GetValues<FolderCompareMode>())
        {
            foreach (var session in new[] { await Open(file, _folders.Right, mode), await Open(_folders.Right, file, mode), await Open(file, file, mode) })
            {
                Assert.Equal(ItemStatus.Same, session.Root.Status);
                Assert.Equal(3, session.Root.GetCount(ItemStatus.Same));

                // Only the folder itself knows when something was created, and only the snapshot has the checksum already.
                var (left, right) = (Find(session, "big.bin").Left, Find(session, "big.bin").Right);
                Assert.Equal(left with { CreatedTicks = 0 }, right with { Checksum = left.Checksum, CreatedTicks = 0 });
            }
        }

        // It must not be as large as what it describes.
        Assert.InRange(new FileInfo(file).Length, 100, 1500);
    }

    [Fact]
    public async Task Finds_other_contents_with_the_same_size_and_date()
    {
        _folders.Write(CompareSide.Right, "a.txt", "one");
        string file = await Take();
        _folders.Write(CompareSide.Right, "a.txt", "two");

        Assert.Equal("a.txt Same", Statuses(await Open(file, _folders.Right)));
        Assert.Equal("a.txt Different", Statuses(await Open(file, _folders.Right, FolderCompareMode.Contents)));
        Assert.Equal("a.txt Different", Statuses(await Open(_folders.Right, file, FolderCompareMode.Contents)));
    }

    [Theory]
    [InlineData(ContentMethod.Bytes)]
    [InlineData(ContentMethod.Checksum)]
    [InlineData(ContentMethod.Text)]
    public async Task Compares_contents_in_every_way(ContentMethod method)
    {
        _folders.Write(CompareSide.Right, "a.txt", "one");
        _folders.Write(CompareSide.Right, "b.txt", "same");
        string file = await Take();
        _folders.Write(CompareSide.Right, "a.txt", "two");
        var session = await Open(file, _folders.Right, FolderCompareMode.SizeAndDate);

        Assert.Equal(new ContentSummary(1, 0, 1, 0), await session.CompareContentsAsync(session.Root.Children, new ContentOptions { Method = method }));
    }

    [Fact]
    public async Task Knows_only_dates_if_nothing_was_read()
    {
        _folders.Write(CompareSide.Right, "a.txt", "one");
        _folders.Write(CompareSide.Right, "b.txt", "one");
        string file = await Take(new SnapshotOptions { ReadsContents = false });
        _folders.Write(CompareSide.Right, "a.txt", "one", 5);

        foreach (var mode in Enum.GetValues<FolderCompareMode>())
        {
            var session = await Open(file, _folders.Right, mode);
            Assert.Equal("a.txt RightNewer, b.txt Same", Statuses(session));
            Assert.EndsWith(", only sizes and dates", session.GetDescription(CompareSide.Left));
        }
    }

    [Fact]
    public async Task Looks_later_only_at_the_names_that_it_knows()
    {
        _folders.Write(CompareSide.Right, "a.cs", "a");
        _folders.Write(CompareSide.Right, "a.txt", "a");
        _folders.Write(CompareSide.Right, "bin/b.cs", "b");
        _folders.Write(CompareSide.Right, "docs/b.txt", "b");
        string file = await Take(new SnapshotOptions { Filter = "*.cs;*.txt;-bin" }), code = await Take(new SnapshotOptions { Filter = "*.cs" }, "Code.icsnap");

        _folders.Write(CompareSide.Right, "bin/c.cs", "c");
        _folders.Write(CompareSide.Right, "d.png", "d");
        var session = await Open(file, _folders.Right);
        Assert.Equal("b.txt Same, a.cs Same, a.txt Same", Statuses(session));
        Assert.EndsWith(", only *.cs;*.txt;-bin", session.GetDescription(CompareSide.Left));

        // Together with what the user wants to see, and with folders that are empty then.
        var filtered = await FolderCompareSession.OpenAsync(_folders.Right, file, new FolderCompareOptions { Filter = "*.cs;*.png" });
        Assert.Equal("a.cs Same", Statuses(filtered));
        Assert.Equal(["a.cs"], filtered.Root.Children.Select(child => child.Name));
        var both = await Open(file, code);
        Assert.Equal("a.cs Same", Statuses(both));

        // It is still that way after something has changed.
        _folders.Write(CompareSide.Right, "e.png", "e");
        _folders.Write(CompareSide.Right, "e.cs", "e");
        await session.RescanAsync([.. session.Root.Children]);
        Assert.Equal("b.txt Same, a.cs Same, a.txt Same, e.cs RightOnly", Statuses(session));
    }

    [Theory]
    [InlineData("solid.7z")]
    [InlineData("Deflate.zip")]
    public async Task Works_with_archives(string name)
    {
        string archive = ArchiveTests.GetFile(name);
        var result = await Snapshot.CreateAsync(archive, File1, new SnapshotOptions());
        Assert.Equal((6, 0), (result.Files, result.Problems.Count));

        foreach (var mode in Enum.GetValues<FolderCompareMode>())
        {
            foreach (string other in new[] { "solid.7z", "Deflate.zip" })
            {
                Assert.Equal(6, (await Open(File1, ArchiveTests.GetFile(other), mode)).Root.GetCount(ItemStatus.Same));
                Assert.Equal(6, (await Open(ArchiveTests.GetFile(other), File1, mode)).Root.GetCount(ItemStatus.Same));
            }
        }
    }

    [Fact]
    public async Task Opens_a_folder_in_a_snapshot()
    {
        _folders.Write(CompareSide.Right, "sub/deep/a.txt", "a");
        string file = await Take();
        string inside = Path.Combine(file, "sub");

        var session = await Open(inside, Path.Combine(_folders.Right, "sub"));

        Assert.Equal("a.txt Same", Statuses(session));
        Assert.True(AnyPath.IsFolder(inside) && AnyPath.IsFolder(Path.Combine(inside, "DEEP")) && !AnyPath.IsFolder(Path.Combine(file, "none")) && !AnyPath.IsFolder(file));
        Assert.True(AnyPath.IsArchive(file) && AnyPath.IsArchive(inside) && AnyPath.IsFile(file));
        Assert.Equal((file, file), (AnyPath.GetOuterPath(file), AnyPath.GetOuterPath(inside)));
        Assert.Equal(FileKind.Archive, FileKinds.Detect(file, file));
        Assert.Equal((_folders.Right, "", "", ""), (Snapshot.FindFolder(file), Snapshot.FindFolder(inside), Snapshot.FindFolder(_folders.Right), Snapshot.FindFolder("")));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => Open(Path.Combine(file, "none"), _folders.Right));
    }

    [Fact]
    public async Task Remembers_where_links_lead()
    {
        _folders.Write(CompareSide.Right, "target/a.txt", "a");
        Directory.CreateSymbolicLink(Path.Combine(_folders.Right, "same"), "target");
        Directory.CreateSymbolicLink(Path.Combine(_folders.Right, "other"), "target");
        string file = await Take();
        Directory.Delete(Path.Combine(_folders.Right, "other"));
        Directory.CreateSymbolicLink(Path.Combine(_folders.Right, "other"), "elsewhere");

        Assert.Equal("a.txt Same, other Different, same Same", Statuses(await Open(file, _folders.Right)));
    }

    [Fact]
    public async Task Cannot_be_changed_copied_or_made_a_snapshot_of()
    {
        _folders.Write(CompareSide.Right, "a.txt", "a");
        _folders.Write(CompareSide.Right, "gone.txt", "gone");
        string file = await Take();
        File.Delete(Path.Combine(_folders.Right, "gone.txt"));
        _folders.Write(CompareSide.Right, "new.txt", "new");
        var session = await Open(file, _folders.Right);

        var copying = await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync(FolderPlan.Synchronize(session.Root, SyncMode.UpdateRight), _folders));
        Assert.Equal("A snapshot does not contain the files themselves.", copying.Message);
        Assert.Equal(copying.Message, Assert.Throws<IOException>(() => AnyPath.OpenFile(Path.Combine(file, "a.txt"))).Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync(FolderPlan.Synchronize(session.Root, SyncMode.UpdateLeft), _folders));
        await Assert.ThrowsAsync<NotSupportedException>(() => Snapshot.CreateAsync(file, Path.Combine(_folders.Outside, "again.icsnap"), new SnapshotOptions()));
        Assert.Equal([file], Directory.GetFiles(_folders.Outside));

        // What is in the folder itself can still be deleted.
        Assert.Equal(1, (await session.RunAsync(FolderPlan.Delete([Find(session, "new.txt")], CompareSide.Right), _folders)).Deleted);
        Assert.Equal(["a.txt"], _folders.Read(CompareSide.Right).Keys);
    }

    [Theory]
    [InlineData(SyncMode.UpdateRight)]
    [InlineData(SyncMode.MirrorToRight)]
    public async Task Is_never_synchronised_automatically(SyncMode mode)
    {
        _folders.Write(CompareSide.Right, "a.txt", "a");
        string file = await Take();
        _folders.Write(CompareSide.Right, "new.txt", "new");
        File.Delete(Path.Combine(_folders.Right, "a.txt"));
        var saved = new SavedComparison("Job", new HistoryEntry("Folders", file, _folders.Right)) { Sync = new SyncJob(Guid.NewGuid(), mode) };
        var sync = new AutomaticSync(_folders, new UndoStore(Path.Combine(_folders.Outside, "undo")), new SyncLogs(Path.Combine(_folders.Outside, "logs")));

        var run = await sync.RunAsync(saved, false, _ => { });

        Assert.Equal(SyncOutcome.NotDone, run.Outcome);
        Assert.Contains("is a snapshot", run.Summary);
        Assert.Equal(["new.txt"], _folders.Read(CompareSide.Right).Keys);
    }

    [Fact]
    public async Task Is_left_alone_in_the_folder_that_it_is_compared_with()
    {
        _folders.Write(CompareSide.Right, "a.txt", "a");
        string file = Path.Combine(_folders.Right, "Before.icsnap");
        await Snapshot.CreateAsync(_folders.Right, file, new SnapshotOptions());
        var session = await Open(file, _folders.Right);

        var result = await session.RunAsync(FolderPlan.Delete([Find(session, "Before.icsnap")], CompareSide.Right), _folders);

        Assert.Equal("a.txt Same, Before.icsnap RightOnly", Statuses(session));
        Assert.Contains("is being compared", Assert.Single(result.Problems).Message);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task Replaces_an_older_one_only_when_it_is_complete()
    {
        _folders.Write(CompareSide.Right, "a.txt", "a");
        string file = await Take();
        byte[] before = await File.ReadAllBytesAsync(file);
        _folders.Write(CompareSide.Right, "b.txt", "b");

        using var cancelled = new CancellationTokenSource();
        var progress = new Cancelling(cancelled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Snapshot.CreateAsync(_folders.Right, file, new SnapshotOptions(), progress, cancelled.Token));
        Assert.Equal(before, await File.ReadAllBytesAsync(file));

        await Take();
        Assert.Equal("a.txt Same, b.txt Same", Statuses(await Open(file, _folders.Right)));
        Assert.Equal([file], Directory.GetFiles(_folders.Outside));
    }

    private sealed class Cancelling(CancellationTokenSource source) : IProgress<double>
    {
        public void Report(double value) => source.Cancel();
    }

    [Fact]
    public async Task Tells_which_files_could_not_be_read()
    {
        byte[] damaged = await File.ReadAllBytesAsync(ArchiveTests.GetFile("blocks.7z"));
        damaged[60] ^= 0x55;
        string archive = Path.Combine(_folders.Outside, "damaged.7z");
        await File.WriteAllBytesAsync(archive, damaged);

        var result = await Snapshot.CreateAsync(archive, File1, new SnapshotOptions());

        Assert.Equal(7, result.Files);
        Assert.Contains(result.Problems, problem => problem.Path.EndsWith("page3.txt", StringComparison.Ordinal) && problem.Message == "The archive is damaged.");

        // Its size and date are known all the same.
        Assert.Equal(ItemStatus.Same, Find(await Open(File1, archive), "docs/page3.txt").Status);
    }

    [Fact]
    public async Task Counts_what_it_contains_and_tells_how_far_it_is()
    {
        _folders.Write(CompareSide.Right, "a.txt", "12345");
        _folders.Write(CompareSide.Right, "sub/b.txt", "123");
        var reported = new List<double>();

        var result = await Snapshot.CreateAsync(_folders.Right, File1, new SnapshotOptions(), new Listening(reported));

        Assert.Equal((2, 1, 8L), (result.Files, result.Folders, result.Size));
        Assert.Equal(1, reported.Max());
        var snapshot = Snapshot.Open(File1);
        Assert.Equal((_folders.Right, true, ""), (snapshot.Folder, snapshot.HasContents, snapshot.Filter));
        Assert.InRange(DateTime.UtcNow - snapshot.CreatedUtc, TimeSpan.Zero, TimeSpan.FromMinutes(1));
    }

    private sealed class Listening(List<double> reported) : IProgress<double>
    {
        public void Report(double value)
        {
            lock (reported) reported.Add(value);
        }
    }

    [Fact]
    public async Task Explains_what_is_wrong_with_a_file()
    {
        await File.WriteAllTextAsync(File1, "Something else");
        Assert.Equal("Before.icsnap is not a snapshot.", (await Assert.ThrowsAsync<NotSupportedException>(() => Open(File1, _folders.Right))).Message);

        _folders.Write(CompareSide.Right, "a.txt", "a");
        byte[] good = await File.ReadAllBytesAsync(await Take());
        await File.WriteAllBytesAsync(File1, good[..^20]);
        Assert.Contains("is damaged", (await Assert.ThrowsAsync<NotSupportedException>(() => Open(File1, _folders.Right))).Message);

        foreach (string json in new[]
        {
            """{"version":2,"date":"2026-05-01T12:00:00Z","items":[]}""", """{"version":1,"date":"2026-05-01T12:00:00Z"}""", "[]", "", "{",
            """{"version":1,"date":"2026-05-01T12:00:00Z","items":[{"name":"../evil.txt","date":"2026-05-01T12:00:00Z","size":1}]}""",
            """{"version":1,"date":"2026-05-01T12:00:00Z","items":[{"name":"..","date":"2026-05-01T12:00:00Z","items":[]}]}""",
        })
        {
            await Write(json);
            Assert.Contains("is damaged, or was made with a newer version", (await Assert.ThrowsAsync<NotSupportedException>(() => Open(File1, _folders.Right))).Message);
        }

        // Unknown properties do no harm, and items can be in any order.
        await Write("""{"version":1,"new":{"x":[1]},"date":"2026-05-01T12:00:00Z","items":[{"name":"b.txt","date":"2026-05-01T12:00:00Z","size":1,"more":[1,2]},{"name":"a.txt","date":"2026-05-01T12:00:00Z","size":1}]}""");
        Assert.Equal("a.txt Same, b.txt LeftOnly", Statuses(await Open(File1, _folders.Right)));

        async Task Write(string json)
        {
            await using var stream = File.Create(File1);
            stream.Write("ICompare snapshot\n"u8);
            await using var packed = new GZipStream(stream, CompressionLevel.Fastest);
            packed.Write(Encoding.UTF8.GetBytes(json));
        }
    }

    [Fact]
    public async Task Keeps_names_that_differ_only_in_case_and_deep_folders()
    {
        string archive = Path.Combine(_folders.Outside, "a.zip"), deep = string.Join('/', Enumerable.Repeat("d", 190)) + "/x.txt";
        await File.WriteAllBytesAsync(archive, new ZipWriter().Add("read.txt", "lower").Add("READ.txt", "UPPER").Add(deep, "deep").Build());
        await Snapshot.CreateAsync(archive, File1, new SnapshotOptions());

        var session = await Open(File1, archive, FolderCompareMode.Contents);

        Assert.Equal("x.txt Same, READ.txt Same, read.txt Same", Statuses(session));
    }
}
