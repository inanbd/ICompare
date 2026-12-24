using System.IO.Compression;
using System.Text;
using ICompare.Core.Binary;
using ICompare.Core.Diff;
using ICompare.Core.Folders;
using ICompare.Core.Merge;
using ICompare.Core.Servers;
using ICompare.Core.Tables;
using ICompare.Core.Tests.Archives;
using ICompare.Core.Text;
using Request = ICompare.Core.Tests.Servers.TestServer.Request;

namespace ICompare.Core.Tests.Servers;

[Collection("Servers")]
public sealed class ServerFileTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-files").FullName;
    private readonly TestServer _server = new();
    private readonly TestUser _user;

    public ServerFileTests() => _user = TestServer.UseSettings(_folder);

    private SortedDictionary<string, (string Text, DateTime Modified)> Data => _server.Files.Read("/data");

    public void Dispose()
    {
        _server.Dispose();
        ServerPool.SignIn = null;
        Directory.Delete(_folder, true);
    }

    [Fact]
    public async Task Text_on_a_server_is_edited_and_saved_with_its_permissions()
    {
        _server.Files.Write("/data/left.txt", "a\r\nb\r\nc\r\n", mode: 0x1C0);
        _server.Files.Link("/data/link.txt", "left.txt");
        using var session = await Open(Path("/data/link.txt"), Write("right.txt", "a\nB\nc\n"));
        Assert.Equal(Path("/data/link.txt"), session.GetPath(CompareSide.Left));
        Assert.Null(session.GetObstacle(CompareSide.Left));
        session.CopyHunk(0, CompareSide.Left);
        await session.SaveAsync(CompareSide.Left);
        Assert.Equal(["left.txt", "link.txt"], Data.Keys);
        Assert.Equal(("a\r\nB\r\nc\r\n", "-> left.txt"), (Data["left.txt"].Text, Data["link.txt"].Text));
        Assert.Equal(TestTree.FileKind | 0x1C0, _server.Files.Find("/data/left.txt", false)!.Mode);
        Assert.False(session.IsModified(CompareSide.Left));
        Assert.False(session.IsChangedOnDisk(CompareSide.Left));

        // Someone else changes the file.
        _server.Files.Write("/data/left.txt", "other", 5);
        Assert.True(session.IsChangedOnDisk(CompareSide.Left));
        await session.UndoAsync();
        await Assert.ThrowsAsync<SourceChangedException>(() => session.SaveAsync(CompareSide.Left));
        Assert.Equal("other", Data["left.txt"].Text);
        await session.SaveAsync(CompareSide.Left, overwriteExternalChanges: true);
        Assert.Equal("a\r\nb\r\nc\r\n", Data["left.txt"].Text);
    }

    [Fact]
    public async Task If_saving_fails_the_old_file_is_still_there()
    {
        _server.Files.Write("/data/a.txt", "a\n");
        using var session = await Open(Path("/data/a.txt"), Write("right.txt", "b\n"));
        session.CopyHunk(0, CompareSide.Left);
        _server.Intercept = (request, _) => request == Request.Write ? 4u : 0;
        await Assert.ThrowsAsync<IOException>(() => session.SaveAsync(CompareSide.Left));
        Assert.True(session.IsModified(CompareSide.Left));
        Assert.Equal("a\n", Assert.Single(Data).Value.Text);
    }

    [Fact]
    public async Task Two_versions_of_the_same_second_are_not_mixed_up()
    {
        _server.Files.Write("/data/a.txt", "1\n");
        string right = Write("right.txt", "2\n");
        using (var session = await Open(Path("/data/a.txt"), right))
        {
            session.CopyHunk(0, CompareSide.Left);
            await session.SaveAsync(CompareSide.Left);
        }

        // The size is the same too, so the server gives no sign that this is another version.
        _server.Files.Find("/data/a.txt", false)!.Modified = TestTree.ToSeconds(TestTree.BaseTime);
        using var second = await Open(Path("/data/a.txt"), right);
        Assert.True(second.Diff.Hunks.IsEmpty);
    }

    [Fact]
    public async Task A_file_is_downloaded_only_once_until_it_changes()
    {
        _server.Files.Write("/data/a.txt", "1\n");
        int downloads = 0;
        _server.Intercept = (request, _) =>
        {
            if (request == Request.Open) downloads++;
            return 0;
        };
        string path = Path("/data/a.txt"), right = Write("right.txt", "2\n");
        Assert.True(AnyPath.IsFile(path));
        Assert.False(AnyPath.IsArchive(path));
        Assert.Equal(FileKind.Text, FileKinds.Detect(path, right));
        (await Open(path, right)).Dispose();
        Assert.Equal(1, downloads);
        _server.Files.Write("/data/a.txt", "3\n", 1);
        using var session = await Open(path, right);
        Assert.Equal("3", session.Left.GetLineText(0));
        Assert.Equal(2, downloads);
    }

    [Fact]
    public async Task A_merge_is_saved_to_a_server()
    {
        _server.Files.Write("/data/base", "1\n2\n3\n4\n5\n");
        _server.Files.Write("/data/left", "1!\n2\n3\n4\n5\n");
        _server.Files.Write("/data/right", "1\n2\n3\n4\n5!\n");
        using var session = await MergeSession.OpenAsync(Path("/data/left"), Path("/data/base"), Path("/data/right"), Path("/data/result"));
        await session.SaveAsync();
        Assert.Equal("1!\n2\n3\n4\n5!\n", Data["result"].Text);
        Assert.False(session.IsChangedOnDisk);
        Assert.False(session.AreInputsChangedOnDisk);
        await session.SaveAsync(Path("/data/base"));
        Assert.Equal("1!\n2\n3\n4\n5!\n", Data["base"].Text);
        Assert.False(session.AreInputsChangedOnDisk);
        Assert.Equal(4, Data.Count);
    }

    [Fact]
    public async Task Bytes_and_tables_on_a_server_are_compared()
    {
        byte[] large = new byte[20_000_000];
        new Random(1).NextBytes(large);
        _server.Files.Write("/data/large", large);
        large[^1]++;
        string right = System.IO.Path.Combine(_folder, "large");
        File.WriteAllBytes(right, large);
        using (var session = await BinaryCompareSession.OpenAsync(Path("/data/large"), right))
        {
            Assert.False(session.IsChangedOnDisk(CompareSide.Left));
            _server.Files.Write("/data/large", "short");
            Assert.True(session.IsChangedOnDisk(CompareSide.Left));
        }

        _server.Files.Write("/data/a.csv", "Name,Age\nAnn,30\n");
        using var table = await TableCompareSession.OpenAsync(Path("/data/a.csv"), Write("b.csv", "Name,Age\nAnn,31\n"));
        Assert.False(table.IsChangedOnDisk(CompareSide.Left));
    }

    [Fact]
    public async Task Archives_on_a_server_are_opened_like_folders()
    {
        var inner = new MemoryStream();
        using (var zip = new ZipArchive(inner, ZipArchiveMode.Create, true)) Add(zip, "deep/file.txt", "deep"u8.ToArray());
        var outer = new MemoryStream();
        using (var zip = new ZipArchive(outer, ZipArchiveMode.Create, true))
        {
            Add(zip, "sub/a.txt", "1\n"u8.ToArray());
            Add(zip, "inner.zip", inner.ToArray());
        }

        _server.Files.Write("/data/pack.zip", outer.ToArray());
        string archive = Path("/data/pack.zip");
        Assert.True(AnyPath.IsArchive(archive));
        Assert.False(AnyPath.IsInArchive(archive));
        Assert.True(AnyPath.IsInArchive(archive + "/sub/a.txt"));
        Assert.True(AnyPath.IsFolder(archive + "/sub"));
        Assert.True(AnyPath.IsFile(archive + "/inner.zip/deep/file.txt"));
        Assert.False(AnyPath.IsFile(archive + "/none"));
        Assert.Equal(archive, AnyPath.GetOuterPath(archive + "/inner.zip/deep/file.txt"));
        using (var session = await Open(archive + "/inner.zip/deep/file.txt", Write("right.txt", "deep")))
        {
            Assert.True(session.Diff.Hunks.IsEmpty);
            Assert.Equal("Files in archives cannot be changed.", session.GetObstacle(CompareSide.Left));
            Assert.False(session.IsChangedOnDisk(CompareSide.Left));
        }

        // Unpack it into the folder that it is in, and keep it safe there.
        var folders = await FolderCompareSession.OpenAsync(archive, Path("/data"), FolderCompareOptions.Default);
        Assert.Equal("ZIP archive", folders.GetDescription(CompareSide.Left));
        using var bin = new Folders.TestFolders();
        var result = await folders.RunAsync(FolderPlan.Synchronize(folders.Root, SyncMode.MirrorToRight), bin);
        Assert.Equal("This is the archive that is being compared, so it was left alone.", Assert.Single(result.Problems).Message);
        Assert.Equal(["inner.zip", "pack.zip", "sub/", "sub/a.txt"], Data.Keys);
        Assert.Equal("1\n", Data["sub/a.txt"].Text);

        // A new version of the archive is noticed.
        _server.Files.Write("/data/pack.zip", inner.ToArray(), 1);
        Assert.True(AnyPath.IsFile(archive + "/deep/file.txt"));

        static void Add(ZipArchive zip, string name, byte[] contents)
        {
            using var stream = zip.CreateEntry(name).Open();
            stream.Write(contents);
        }
    }

    [Fact]
    public void Looking_for_changes_never_asks_to_sign_in()
    {
        _server.Files.Write("/data/a.txt", "1");
        Assert.ThrowsAny<IOException>(() => FileStamp.Read(Path("/data/a.txt")));
        Assert.Empty(_user.Requests);
        Assert.True(AnyPath.IsFile(Path("/data/a.txt")));
        Assert.Equal(new FileStamp(1, TestTree.BaseTime), FileStamp.Read(Path("/data/a.txt")));
        Assert.Null(FileStamp.Read(Path("/data")));
        Assert.Null(FileStamp.Read(Path("/data/none")));
    }

    [Fact]
    public void Problems_are_reported_and_giving_up_is_not_one()
    {
        _user.Login = _ => null;
        Assert.ThrowsAny<OperationCanceledException>(() => AnyPath.IsFolder(Path("/data")));
        _user.Login = _ => new ServerLogin(TestServer.User, TestServer.Password);
        Assert.Contains("does not exist", Assert.Throws<FileNotFoundException>(() => AnyPath.OpenFile(Path("/data/none"))).Message);
        _server.Files.CreateFolder("/data");
        Assert.Contains("is a folder", Assert.ThrowsAny<IOException>(() => AnyPath.OpenFile(Path("/data"))).Message);
        Assert.Contains("password", Assert.ThrowsAny<IOException>(() => AnyPath.IsFolder("sftp://me:secret@host/")).Message);
    }

    [Fact]
    public async Task The_progress_of_a_download_is_shown()
    {
        _server.Files.Write("/data/large", new byte[30 * 1024 * 1024]);
        Assert.True(AnyPath.IsFile(Path("/data/large")));
        _server.Delay = TimeSpan.FromMilliseconds(100);
        var download = Task.Run(() => AnyPath.OpenFile(Path("/data/large")).Dispose());
        var seen = new List<(string Text, double Fraction)>();
        while (!download.IsCompleted)
        {
            if (Transfer.Current is { } current) seen.Add(current);
            await Task.Delay(5);
        }

        await download;
        Assert.Null(Transfer.Current);
        Assert.Matches(@"^Downloading large, \d+.\d MB of 30.0 MB…$", seen[0].Text);
        Assert.True(seen.Select(progress => progress.Fraction).Distinct().Count() > 2);
    }

    private string Path(string path) => _server.Address + path;

    private string Write(string name, string text)
    {
        string path = System.IO.Path.Combine(_folder, name);
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    private static Task<TextCompareSession> Open(string left, string right) => TextCompareSession.OpenAsync(left, right, new CompareOptions { IgnoreLineEndings = true });
}
