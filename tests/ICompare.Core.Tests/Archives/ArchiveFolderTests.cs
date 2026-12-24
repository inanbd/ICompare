using System.IO.Compression;
using ICompare.Core.Archives;
using ICompare.Core.Folders;
using ICompare.Core.Tests.Folders;
using ICompare.Core.Text;
using static ICompare.Core.Tests.Folders.TestFolders;

namespace ICompare.Core.Tests.Archives;

public sealed class ArchiveFolderTests : IDisposable
{
    private readonly TestFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    /// <summary>Packs a side into an archive next to it.</summary>
    private string Pack(CompareSide side, string name = "packed.zip")
    {
        string path = Path.Combine(_folders.Outside, name);
        System.IO.Compression.ZipFile.CreateFromDirectory(_folders.GetRoot(side), path);
        return path;
    }

    private static async Task<FolderCompareSession> Open(string left, string right, FolderCompareMode mode = FolderCompareMode.ContentsIfDateDiffers)
    {
        var session = await FolderCompareSession.OpenAsync(left, right, new FolderCompareOptions { Mode = mode });
        await session.CompareContentsAsync();
        return session;
    }

    private static string Statuses(FolderCompareSession session) => string.Join(
        ", ", FolderCompareSession.EnumerateItems(session.Root).Where(item => item is not FolderNode).Select(item => $"{item.Name} {item.Status}"));

    private void Unpack(string archive, CompareSide side)
    {
        var opened = Archive.Open(ArchiveTests.GetFile(archive));
        Unpack(opened.Root, "");

        void Unpack(ArchiveNode folder, string path)
        {
            Directory.CreateDirectory(Path.Combine(_folders.GetRoot(side), path));
            foreach (var child in folder.Children)
            {
                string childPath = Path.Combine(path, child.Name), target = Path.Combine(_folders.GetRoot(side), childPath);
                if (child.IsFolder)
                {
                    Unpack(child, childPath);
                    continue;
                }

                using (var file = File.Create(target)) opened.OpenRead(child).CopyTo(file);
                File.SetLastWriteTimeUtc(target, child.Details.ModifiedUtc);
            }
        }
    }

    [Theory]
    [InlineData(FolderCompareMode.SizeAndDate)]
    [InlineData(FolderCompareMode.ContentsIfDateDiffers)]
    [InlineData(FolderCompareMode.Contents)]
    public async Task ComparesAnArchiveWithAFolder(FolderCompareMode mode)
    {
        _folders.WriteBoth("same.txt", "same");
        _folders.WriteBoth("sub/deep/same.txt", "deep");
        _folders.Write(CompareSide.Left, "changed.txt", "left text", 60);
        _folders.Write(CompareSide.Right, "changed.txt", "right one");
        _folders.Write(CompareSide.Left, "packed only.txt", "x");
        _folders.Write(CompareSide.Right, "folder only.txt", "x");

        var session = await Open(Pack(CompareSide.Left), _folders.Right, mode);

        Assert.Equal("same.txt Same, changed.txt LeftNewer, folder only.txt RightOnly, packed only.txt LeftOnly, same.txt Same", Statuses(session));
        Assert.Equal(("ZIP archive", ""), (session.GetDescription(CompareSide.Left), session.GetDescription(CompareSide.Right)));
        Assert.Equal((false, true), (session.CanChange(CompareSide.Left), session.CanChange(CompareSide.Right)));
        Assert.False(session.IsOverlapping);
    }

    [Theory]
    [InlineData("solid.7z", "Deflate.zip")]
    [InlineData("Deflate.zip", "solid.7z")]
    [InlineData("solid.7z", "separate.7z")]
    [InlineData("bcj2.7z", "blocks.7z")]
    [InlineData("LZMA.zip", "PPMd.zip")]
    public async Task FindsTheSameFilesInArchivesOfAnyKind(string left, string right)
    {
        foreach (var mode in Enum.GetValues<FolderCompareMode>())
        {
            var session = await Open(ArchiveTests.GetFile(left), ArchiveTests.GetFile(right), mode);

            string more = right == "blocks.7z" ? "later.txt RightOnly, " : "";
            Assert.Equal(
                $"page1.txt Same, page2.txt Same, page3.txt Same, ünïcödé.txt Same, empty.txt Same, {more}program.bin Same", Statuses(session));
        }
    }

    [Theory]
    [InlineData("solid.7z")]
    [InlineData("blocks.7z")]
    [InlineData("Deflate.zip")]
    public async Task ReadsOnlyTheFolderIfTheArchiveHasChecksums(string name)
    {
        Unpack(name, CompareSide.Right);
        foreach (string file in Directory.GetFiles(_folders.Right, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, Noon.AddDays(9));
        string page = Path.Combine(_folders.Right, "docs", "page2.txt");
        File.WriteAllText(page, File.ReadAllText(page).Replace("page 2.", "page 3."));

        foreach (var mode in new[] { FolderCompareMode.ContentsIfDateDiffers, FolderCompareMode.Contents })
        {
            var session = await Open(ArchiveTests.GetFile(name), _folders.Right, mode);

            Assert.Equal(ItemStatus.RightNewer, Find(session, "docs/page2.txt").Status);
            Assert.Equal(1, session.Root.GetCount(ItemStatus.RightNewer));
            Assert.Equal(session.Root.GetCount(ItemStatus.Same) + 1, FolderCompareSession.EnumerateItems(session.Root).Count(item => item is not FolderNode));
        }
    }

    [Theory]
    [InlineData("solid.7z", null)]
    [InlineData("blocks.7z", null)]
    [InlineData("Deflate.zip", null)]
    [InlineData("solid.7z", "Deflate.zip")]
    [InlineData("solid.7z", "separate.7z")]
    public async Task ComparesContentsInTheChosenWay(string left, string? right)
    {
        // As a folder, one file has other line endings, and another one a changed letter.
        Unpack(left, CompareSide.Right);
        string text = Path.Combine(_folders.Right, "docs", "page1.txt"), changed = Path.Combine(_folders.Right, "docs", "page2.txt");
        File.WriteAllText(text, File.ReadAllText(text).ReplaceLineEndings(File.ReadAllText(text).Contains('\r') ? "\n" : "\r\n"));
        File.WriteAllText(changed, File.ReadAllText(changed).Replace("page 2.", "page 3."));

        var session = await Open(ArchiveTests.GetFile(left), right is null ? _folders.Right : ArchiveTests.GetFile(right), FolderCompareMode.SizeAndDate);
        int count = FolderCompareSession.EnumerateItems(session.Root).Count(FolderCompareSession.HasContents);
        foreach (var method in Enum.GetValues<ContentMethod>())
        {
            var expected = right is not null ? new ContentSummary(count, 0, 0, 0)
                : method == ContentMethod.Text ? new ContentSummary(count - 2, 1, 1, 0)
                : new ContentSummary(count - 2, 0, 2, 0);
            Assert.Equal(expected, await session.CompareContentsAsync(session.Root.Children, new ContentOptions { Method = method }));
        }
    }

    [Fact]
    public async Task NoticesOtherContentsWithTheSameSizeAndDate()
    {
        _folders.Write(CompareSide.Left, "a.txt", "one");
        _folders.Write(CompareSide.Right, "a.txt", "two");

        var session = await Open(Pack(CompareSide.Left, "1.zip"), Pack(CompareSide.Right, "2.zip"), FolderCompareMode.SizeAndDate);

        Assert.Equal("a.txt Different", Statuses(session));
    }

    [Fact]
    public async Task FindsDamageOnlyWhenEveryFileIsRead()
    {
        byte[] damaged = File.ReadAllBytes(ArchiveTests.GetFile("blocks.7z"));
        damaged[60] ^= 0x55;
        string path = Path.Combine(_folders.Outside, "damaged.7z");
        File.WriteAllBytes(path, damaged);

        foreach (string other in new[] { "solid.7z", "Deflate.zip" })
        {
            var quick = await Open(path, ArchiveTests.GetFile(other));
            var thorough = await Open(path, ArchiveTests.GetFile(other), FolderCompareMode.Contents);

            Assert.Equal(ItemStatus.Same, Find(quick, "docs/page3.txt").Status);
            Assert.Equal((ItemStatus.Unreadable, "The archive is damaged."), (Find(thorough, "docs/page3.txt").Status, Find(thorough, "docs/page3.txt").Problem));
            Assert.Equal(ItemStatus.Same, Find(thorough, "empty.txt").Status);
        }
    }

    [Fact]
    public async Task ComparesProtectedArchivesByTheirChecksums()
    {
        var known = await Open(ArchiveTests.GetFile("locked.7z"), ArchiveTests.GetFile("solid.7z"));
        var unknown = await Open(ArchiveTests.GetFile("aes.zip"), ArchiveTests.GetFile("solid.7z"), FolderCompareMode.Contents);

        Assert.Equal(6, known.Root.GetCount(ItemStatus.Same));
        Assert.Equal("It is protected with a password.", Find(unknown, "docs/page1.txt").Problem);
    }

    [Fact]
    public async Task OpensFoldersAndArchivesInsideArchives()
    {
        _folders.Write(CompareSide.Left, "sub/a.txt", "a");
        File.Copy(ArchiveTests.GetFile("solid.7z"), Path.Combine(_folders.Left, "sub", "inner.7z"));
        string outer = Pack(CompareSide.Left);

        var folder = await Open(Path.Combine(outer, "sub"), Path.Combine(_folders.Left, "sub"));
        var inner = await Open(Path.Combine(outer, "sub", "inner.7z"), ArchiveTests.GetFile("Deflate.zip"), FolderCompareMode.Contents);
        var innerFolder = await Open(Path.Combine(outer, "sub", "inner.7z", "docs"), NoFile.Path);

        Assert.Equal("a.txt Same, inner.7z Same", Statuses(folder));
        Assert.Equal(6, inner.Root.GetCount(ItemStatus.Same));
        Assert.Equal(Path.Combine(outer, "sub", "inner.7z", "docs", "page1.txt"), Find(inner, "docs/page1.txt").GetPath(CompareSide.Left));
        Assert.Equal(4, innerFolder.Root.GetCount(ItemStatus.LeftOnly));
    }

    [Fact]
    public async Task ExplainsWhyAFileIsNotAFolder()
    {
        string text = _folders.Write(CompareSide.Left, "a.txt", "text");

        Assert.Equal("a.txt is not a ZIP or 7z archive.", (await Assert.ThrowsAsync<NotSupportedException>(() => Open(text, _folders.Right))).Message);
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => Open(Path.Combine(_folders.Left, "none"), _folders.Right));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => Open(Path.Combine(ArchiveTests.GetFile("solid.7z"), "none"), _folders.Right));
    }

    [Theory]
    [InlineData("blocks.7z")]
    [InlineData("Deflate64.zip")]
    public async Task CopiesFilesOutOfAnArchive(string name)
    {
        _folders.Write(CompareSide.Right, "docs/page1.txt", "old", -600);
        _folders.Write(CompareSide.Right, "extra.txt", "extra");
        var session = await Open(ArchiveTests.GetFile(name), _folders.Right);

        var result = await session.RunAsync(FolderPlan.Synchronize(session.Root, SyncMode.MirrorToRight), _folders);

        Assert.Empty(result.Problems);
        Assert.Equal((name == "blocks.7z" ? 7 : 6, 1), (result.Copied, result.Deleted));
        Assert.Equal(["right/extra.txt"], _folders.Recycled);
        Assert.Equal(ItemStatus.Same, session.Root.Status);
        var again = await Open(ArchiveTests.GetFile(name), _folders.Right, FolderCompareMode.Contents);
        Assert.Equal(ItemStatus.Same, again.Root.Status);
        Assert.True(Directory.Exists(Path.Combine(_folders.Right, "empty")));
        Assert.Equal(Find(session, "docs/page1.txt").Left.ModifiedUtc, File.GetLastWriteTimeUtc(Path.Combine(_folders.Right, "docs", "page1.txt")));
        Assert.Empty(Directory.GetFiles(_folders.Right, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ReportsDamagedFilesAndCopiesTheOthers()
    {
        byte[] damaged = File.ReadAllBytes(ArchiveTests.GetFile("blocks.7z"));
        damaged[60] ^= 0x55;
        string path = Path.Combine(_folders.Outside, "damaged.7z");
        File.WriteAllBytes(path, damaged);
        _folders.Write(CompareSide.Right, "docs/page3.txt", "keep me", -600);
        var session = await Open(path, _folders.Right);

        var result = await session.RunAsync(FolderPlan.Copy(session.Root.Children, CompareSide.Right), _folders);

        Assert.Contains(result.Problems, problem => problem.Path.EndsWith("page3.txt", StringComparison.Ordinal) && problem.Message == "The archive is damaged.");
        Assert.Equal("keep me", File.ReadAllText(Path.Combine(_folders.Right, "docs", "page3.txt")));
        Assert.Equal("Added later\n", File.ReadAllText(Path.Combine(_folders.Right, "later.txt")));
        Assert.Empty(Directory.GetFiles(_folders.Right, "*.tmp", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("aux.txt")]
    [InlineData("file.txt:hidden")]
    [InlineData("dot.")]
    [InlineData("space ")]
    [InlineData("a\tb")]
    [InlineData("what?/inside.txt")]
    [InlineData("../evil.txt")]
    public async Task NeverWritesNamesThatWindowsUnderstandsDifferently(string name)
    {
        string archive = Path.Combine(_folders.Outside, "a.zip");
        File.WriteAllBytes(archive, new ZipWriter().Add(name, "evil").Add("good.txt", "good").Build());
        var session = await Open(archive, _folders.Right);

        var plan = FolderPlan.Copy(session.Root.Children, CompareSide.Right);
        var result = await session.RunAsync(plan, _folders);

        Assert.Single(plan.Skipped);
        Assert.Equal(1, result.Copied);
        Assert.Equal(["good.txt"], _folders.Read(CompareSide.Right).Keys);
        Assert.Single(Directory.GetFileSystemEntries(_folders.Outside));
    }

    [Fact]
    public async Task NamesThatDifferOnlyInCaseNeverReplaceEachOther()
    {
        string archive = Path.Combine(_folders.Outside, "a.zip");
        File.WriteAllBytes(archive, new ZipWriter().Add("read.txt", "lower").Add("READ.txt", "upper").Build());
        var session = await Open(archive, _folders.Right);

        var result = await session.RunAsync(FolderPlan.Copy(session.Root.Children, CompareSide.Right), _folders);

        // Windows can keep only one of them.
        if (File.Exists(Path.Combine(_folders.Right, "Read.txt")))
        {
            Assert.Equal((1, 1), (result.Copied, result.Problems.Count));
            Assert.Contains(File.ReadAllText(Path.Combine(_folders.Right, "Read.txt")), new[] { "lower", "upper" });
        }
        else
        {
            Assert.Equal((2, 0), (result.Copied, result.Problems.Count));
        }
    }

    [Fact]
    public async Task DoesNotWriteThroughLinks()
    {
        Directory.CreateSymbolicLink(Path.Combine(_folders.Right, "docs"), _folders.Outside);
        var session = await Open(ArchiveTests.GetFile("solid.7z"), _folders.Right);

        var result = await session.RunAsync(FolderPlan.Copy(session.Root.Children, CompareSide.Right), _folders);

        Assert.Contains(result.Problems, problem => problem.Message.Contains("in the way"));
        Assert.Empty(Directory.GetFileSystemEntries(_folders.Outside));
    }

    [Fact]
    public async Task NeverChangesAnArchive()
    {
        _folders.Write(CompareSide.Right, "a.txt", "a");
        var session = await Open(ArchiveTests.GetFile("solid.7z"), _folders.Right);

        foreach (var mode in new[] { SyncMode.UpdateBoth, SyncMode.UpdateLeft, SyncMode.MirrorToLeft })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync(FolderPlan.Synchronize(session.Root, mode), _folders));
        }
    }

    [Fact]
    public async Task KeepsTheComparedArchiveInTheOtherFolder()
    {
        _folders.Write(CompareSide.Left, "a.txt", "new", 60);
        Directory.CreateDirectory(Path.Combine(_folders.Right, "backups"));
        System.IO.Compression.ZipFile.CreateFromDirectory(_folders.Left, Path.Combine(_folders.Right, "backups", "b.zip"));
        System.IO.Compression.ZipFile.CreateFromDirectory(_folders.Left, Path.Combine(_folders.Right, "old.zip"));
        var session = await Open(Path.Combine(_folders.Right, "backups", "b.zip"), _folders.Right);

        var result = await session.RunAsync(FolderPlan.Synchronize(session.Root, SyncMode.MirrorToRight), _folders);

        Assert.Equal((1, 1), (result.Copied, result.Deleted));
        Assert.Contains("is being compared", Assert.Single(result.Problems).Message);
        Assert.Equal(["a.txt", "backups", "backups/b.zip"], _folders.Read(CompareSide.Right).Keys);
    }

    [Fact]
    public async Task ReportsAnArchiveThatWasReplacedMeanwhile()
    {
        string path = Path.Combine(_folders.Outside, "a.7z");
        File.Copy(ArchiveTests.GetFile("solid.7z"), path);
        var session = await Open(path, _folders.Right);
        File.Copy(ArchiveTests.GetFile("blocks.7z"), path, overwrite: true);
        File.SetLastWriteTimeUtc(path, Noon);

        var result = await session.RunAsync(FolderPlan.Copy(session.Root.Children, CompareSide.Right), _folders);

        Assert.Equal(0, result.Copied);
        Assert.Equal(6, result.Problems.Count);
        Assert.All(result.Problems, problem => Assert.Contains("changed by another program", problem.Message));
    }

    [Fact]
    public async Task ComparesLinksByWhereTheyLead()
    {
        string left = Path.Combine(_folders.Outside, "1.zip"), right = Path.Combine(_folders.Outside, "2.zip");
        const uint link = 0xA1FF0000;
        File.WriteAllBytes(left, new ZipWriter().Add("same", "a/b", attributes: link, system: 3).Add("other", "x", attributes: link, system: 3).Build());
        File.WriteAllBytes(right, new ZipWriter().Add("same", "a\\b", attributes: link, system: 3).Add("other", "y", attributes: link, system: 3).Build());

        Assert.Equal("other Different, same Same", Statuses(await Open(left, right)));
    }

    [Fact]
    public async Task CanBeCancelled()
    {
        using var cancellation = new CancellationTokenSource();
        var session = await FolderCompareSession.OpenAsync(
            ArchiveTests.GetFile("solid.7z"), ArchiveTests.GetFile("separate.7z"), new FolderCompareOptions { Mode = FolderCompareMode.Contents });
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.CompareContentsAsync(cancellationToken: cancellation.Token));
        Assert.Equal(5, session.Root.GetCount(ItemStatus.Pending));
    }
}
