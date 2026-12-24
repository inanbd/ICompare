using System.Diagnostics;
using ICompare.Core.Archives;
using ICompare.Core.Folders;
using ICompare.Core.Servers;
using ICompare.Core.Tests.Archives;
using ICompare.Core.Tests.Folders;
using Request = ICompare.Core.Tests.Servers.TestServer.Request;

namespace ICompare.Core.Tests.Servers;

[Collection("Servers")]
public sealed class ServerFolderTests : IDisposable
{
    private static readonly FolderCompareOptions Contents = new() { Mode = FolderCompareMode.Contents };

    private readonly TestFolders _folders = new();
    private readonly TestServer _server = new();
    private readonly TestUser _user;

    public ServerFolderTests()
    {
        _user = TestServer.UseSettings(_folders.Outside);
        _server.Files.CreateFolder("/data");
    }

    public void Dispose()
    {
        _server.Dispose();
        ServerPool.SignIn = null;
        _folders.Dispose();
    }

    [Theory]
    [InlineData(SyncMode.UpdateLeft)]
    [InlineData(SyncMode.UpdateRight)]
    [InlineData(SyncMode.UpdateBoth)]
    [InlineData(SyncMode.MirrorToLeft)]
    [InlineData(SyncMode.MirrorToRight)]
    public async Task Servers_are_synchronized_like_folders_on_disk(SyncMode mode)
    {
        for (int round = 0; round < 6; round++)
        {
            using var disk = new TestFolders();
            using var mixed = new TestFolders();
            foreach (var folders in new[] { disk, mixed }) FolderPlanTests.CreateRandomTrees(folders, new Random(100 * (int)mode + round));
            foreach (string name in new[] { "/mixed", "/left", "/right" }) _server.Files.CreateFolder(name);
            Upload(disk, CompareSide.Right, "/mixed");
            Upload(disk, CompareSide.Left, "/left");
            Upload(disk, CompareSide.Right, "/right");

            var expected = await Synchronize(disk.Left, disk.Right);
            Assert.Equal(expected, await Synchronize(mixed.Left, _server.Address + "/mixed"));
            Assert.Equal(expected, await Synchronize(_server.Address + "/left", _server.Address + "/right"));
            Assert.Equal(disk.Read(CompareSide.Left), mixed.Read(CompareSide.Left));
            Assert.Equal(disk.Read(CompareSide.Left), Read("/left"));
            Assert.Equal(disk.Read(CompareSide.Right), Read("/mixed"));
            Assert.Equal(disk.Read(CompareSide.Right), Read("/right"));
        }

        Assert.Single(_user.Requests);

        async Task<(int, int)> Synchronize(string left, string right)
        {
            var session = await Open(left, right, Contents);
            var plan = FolderPlan.Synchronize(session.Root, mode);
            var result = await session.RunAsync(plan, _folders);
            Assert.Empty(result.Problems);
            Assert.Equal((plan.CopyCount, plan.DeleteCount, false), (result.Copied, result.Deleted, result.WasCancelled));

            // The tree in memory must look as if the folders had been compared again.
            Assert.Equal(TestFolders.Describe(await Open(left, right, Contents)), TestFolders.Describe(session));
            return (result.Copied, result.Deleted);
        }
    }

    [Fact]
    public async Task Paths_and_descriptions_show_the_server()
    {
        _server.Files.Write("/home/me/sub/a.txt", "1");
        var session = await Open(_folders.Left, $"sftp://127.0.0.1:{_server.Port}");
        Assert.Equal(_server.Address + "/home/me", session.Root.GetPath(CompareSide.Right));
        Assert.Equal(_server.Address + "/home/me/sub/a.txt", TestFolders.Find(session, "sub/a.txt").GetPath(CompareSide.Right));
        Assert.Equal(Path.Combine(_folders.Left, "sub", "a.txt"), TestFolders.Find(session, "sub/a.txt").GetPath(CompareSide.Left));
        Assert.Equal(("", ""), (session.GetDescription(CompareSide.Left), session.GetDescription(CompareSide.Right)));
        Assert.True(session.CanChange(CompareSide.Right));
        Assert.Equal(_server.Address + "/", (await Open(_folders.Left, _server.Address + "/")).Root.GetPath(CompareSide.Right));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => Open(_folders.Left, _server.Address + "/none"));
    }

    [Fact]
    public async Task Files_that_changed_after_the_comparison_are_left_alone()
    {
        _folders.Write(CompareSide.Left, "source.txt", "1");
        _folders.Write(CompareSide.Left, "target.txt", "1");
        _folders.Write(CompareSide.Left, "appeared.txt", "1");
        _folders.Write(CompareSide.Left, "fine.txt", "1");
        Write("target.txt", "22", -5);
        Write("deleted.txt", "1");
        Write("folder/seen.txt", "1");
        Write("folder/changed.txt", "1");
        Write("folder/sub/seen.txt", "1");
        Write("turned/a.txt", "1");
        var session = await Open();
        var plan = FolderPlan.Synchronize(session.Root, SyncMode.MirrorToRight);
        _folders.Write(CompareSide.Left, "source.txt", "edited");
        Write("target.txt", "my work", 1);
        Write("appeared.txt", "my work");
        Write("deleted.txt", "2", 1);
        Write("folder/changed.txt", "22");
        Write("folder/new.txt", "my work");
        _server.Files.Write("/elsewhere/a.txt", "1");
        _server.Files.Link("/data/turned", "/elsewhere");

        var result = await session.RunAsync(plan, _folders);
        Assert.Equal((1, 2), (result.Copied, result.Deleted));
        Assert.Equal(
            ["appeared.txt", "deleted.txt", "folder", "folder/changed.txt", "source.txt", "target.txt", "turned"],
            result.Problems.Select(problem => problem.Path[(_server.Address.Length + 6)..]));
        Assert.Contains("The folder was kept", result.Problems[2].Message);
        Assert.Equal(["appeared.txt", "deleted.txt", "fine.txt", "folder/", "folder/changed.txt", "folder/new.txt", "target.txt", "turned"], _server.Files.Read("/data").Keys);
        Assert.Equal("my work", _server.Files.Read("/data")["target.txt"].Text);
        Assert.Equal("1", _server.Files.Read("/elsewhere")["a.txt"].Text);
    }

    [Fact]
    public async Task Links_and_unreadable_folders_are_never_followed_or_emptied()
    {
        _server.Files.Write("/elsewhere/precious.txt", "1");
        _server.Files.Link("/data/folder", "/elsewhere");
        _server.Files.Link("/data/file", "/elsewhere/precious.txt");
        _server.Files.Link("/data/circle", ".");
        _server.Files.Write("/data/secret/precious.txt", "1");
        _server.Files.Find("/data/secret", false)!.Mode = TestTree.FolderKind;
        _server.Files.Add("/data/pipe", new TestTree.Node(TestTree.PipeKind));
        var session = await Open();
        Assert.Equal(["secret", "circle", "file", "folder", "pipe"], session.Root.Children.Select(item => item.Name));
        Assert.Contains("does not allow access", TestFolders.Find(session, "secret").Problem);
        Assert.Equal(ItemStatus.Unreadable, TestFolders.Find(session, "pipe").Status);

        var copy = FolderPlan.Copy(session.Root.Children, CompareSide.Left);
        Assert.Empty(copy.Actions);
        Assert.Equal(5, copy.Skipped.Count);
        var plan = FolderPlan.Synchronize(session.Root, SyncMode.MirrorToRight);
        Assert.Equal((3, 2), (plan.DeleteCount, plan.Skipped.Count));
        Assert.Empty((await session.RunAsync(plan, _folders)).Problems);
        Assert.Equal(["pipe", "secret/", "secret/precious.txt"], _server.Files.Read("/data").Keys);
        Assert.Single(_server.Files.Read("/elsewhere"));
    }

    [Fact]
    public async Task Names_that_only_one_system_allows_are_handled()
    {
        string[] names = ["a:b", "back\\slash", "con", "dot.", "ä ö#%20"];
        foreach (string name in names) Write(name, name);
        Write("README", "1", 5);
        _folders.Write(CompareSide.Left, "readme", "2");
        var session = await Open();
        var plan = FolderPlan.Copy(session.Root.Children, CompareSide.Left);
        Assert.Equal(["a:b", "back\\slash", "con", "dot."], plan.Skipped.Select(item => item.Item.Name));
        Assert.Equal(2, (await session.RunAsync(plan, _folders)).Copied);
        Assert.Equal(["readme", "ä ö#%20"], _folders.Read(CompareSide.Left).Keys);
        Assert.Equal("1", _folders.Read(CompareSide.Left)["readme"].Text);

        // Between servers everything goes.
        _server.Files.CreateFolder("/copy");
        session = await Open(_server.Address + "/data", _server.Address + "/copy");
        var result = await session.RunAsync(FolderPlan.Copy(session.Root.Children, CompareSide.Right), _folders);
        Assert.Empty(result.Problems);
        Assert.Equal(_server.Files.Read("/data"), _server.Files.Read("/copy"));

        // And a name keeps its case on the side that already has the file.
        _folders.Write(CompareSide.Left, "readme", "3", 9);
        session = await Open();
        await session.RunAsync(FolderPlan.Copy([TestFolders.Find(session, "readme")], CompareSide.Right), _folders);
        Assert.Equal("3", _server.Files.Read("/data")["README"].Text);
        Assert.DoesNotContain("readme", _server.Files.Read("/data").Keys);
    }

    [Fact]
    public async Task A_folder_is_not_copied_into_itself()
    {
        Write("a/b.txt", "1");
        _server.Files.Link("/link", "/data/a");
        Assert.True((await Open(_server.Address + "/data", _server.Address + "/link")).IsOverlapping);
        Assert.True((await Open(_server.Address + "/data/a", _server.Address + "/")).IsOverlapping);
        Assert.False((await Open(_server.Address + "/data", _server.Address + "/home")).IsOverlapping);
    }

    [Fact]
    public async Task A_failure_in_the_middle_leaves_the_old_file_and_no_rest()
    {
        byte[] large = new byte[3_000_000];
        File.WriteAllBytes(Path.Combine(_folders.Left, "large"), large);
        _folders.Write(CompareSide.Left, "small", "new");
        Write("large", "old");
        Write("small", "old", -5);
        var session = await Open();
        var plan = FolderPlan.Synchronize(session.Root, SyncMode.MirrorToRight);
        Assert.Equal(2, plan.CopyCount);
        int writes = 0;
        _server.Intercept = (request, _) => request == Request.Write && Interlocked.Increment(ref writes) == 20 ? 4u : 0;
        var result = await session.RunAsync(plan, _folders);
        Assert.Equal(_server.Address + "/data/large", Assert.Single(result.Problems).Path);
        Assert.Equal(1, result.Copied);
        Assert.Equal(["large", "small"], _server.Files.Read("/data").Keys);
        Assert.Equal(("old", "new"), (_server.Files.Read("/data")["large"].Text, _server.Files.Read("/data")["small"].Text));

        // Now the connection breaks instead. It comes back by itself, so that nothing is left behind.
        writes = 0;
        _server.Intercept = (request, _) =>
        {
            if (request == Request.Write && Interlocked.Increment(ref writes) == 20) Task.Run(_server.Drop);
            return 0;
        };
        result = await session.RunAsync(plan, _folders);
        Assert.Contains("was lost", Assert.Single(result.Problems, problem => problem.Path.EndsWith("large", StringComparison.Ordinal)).Message);
        Assert.Equal(["large", "small"], _server.Files.Read("/data").Keys);
        Assert.Equal("old", _server.Files.Read("/data")["large"].Text);

        _server.Intercept = null;
        result = await session.RunAsync(FolderPlan.Synchronize(session.Root, SyncMode.MirrorToRight), _folders);
        Assert.Empty(result.Problems);
        Assert.Equal(large, _server.Files.Find("/data/large", false)!.Contents);
    }

    [Fact]
    public async Task Files_are_moved_to_a_server_and_back()
    {
        _folders.Write(CompareSide.Left, "a/1.txt", "left", 5);
        _folders.Write(CompareSide.Left, "a/deep/2.txt", "2");
        Write("a/1.txt", "right");
        Write("a/3.txt", "3");
        var session = await Open();
        var result = await session.RunAsync(FolderPlan.Move(session.Root.Children, CompareSide.Right), _folders);
        Assert.Empty(result.Problems);
        Assert.Equal((2, 0), (result.Moved, result.Copied));
        Assert.Empty(_folders.Read(CompareSide.Left));
        Assert.Equal(["a/", "a/1.txt", "a/3.txt", "a/deep/", "a/deep/2.txt"], _server.Files.Read("/data").Keys);
        Assert.Equal("left", _server.Files.Read("/data")["a/1.txt"].Text);
        Assert.Equal(TestFolders.Describe(await Open()), TestFolders.Describe(session));

        // Back again, but to any folder.
        var transfer = await session.PrepareTransferAsync([TestFolders.Find(session, "a")], CompareSide.Right, _folders.Outside, isMove: true);
        result = await session.RunAsync(transfer, _folders);
        Assert.Equal((3, 0), (result.Moved, result.Problems.Count));
        Assert.Empty(_server.Files.Read("/data"));
        Assert.Equal("3", File.ReadAllText(Path.Combine(_folders.Outside, "a", "3.txt")));
        Assert.Empty(session.Root.Children);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Everything_on_servers_can_be_undone(bool isBetweenServers)
    {
        var store = new UndoStore(Path.Combine(_folders.Outside, "undo"));
        for (int round = 0; round < 12; round++)
        {
            using var folders = new TestFolders();
            FolderPlanTests.CreateRandomTrees(folders, new Random(round));
            foreach (string name in new[] { "/left", "/right" }) _server.Files.CreateFolder(name);
            Upload(folders, CompareSide.Left, "/left");
            Upload(folders, CompareSide.Right, "/right");
            foreach (string path in _server.Files.Read("/right").Keys) _server.Files.Find("/right/" + path.TrimEnd('/'), true)!.Mode ^= 0x48; // Unusual permissions.
            var (left, right, modes) = (Read("/left"), Read("/right"), Modes());
            var session = await Open(isBetweenServers ? _server.Address + "/left" : folders.Left, _server.Address + "/right", Contents);
            var plan = (round % 4) switch
            {
                0 => FolderPlan.Move(session.Root.Children.Where(item => item.LeftName is not null), CompareSide.Right),
                1 => FolderPlan.Move(session.Root.Children.Where(item => item.RightName is not null), CompareSide.Left),
                2 => FolderPlan.Delete(session.Root.Children.Where(item => item.RightName is not null), CompareSide.Right),
                _ => FolderPlan.Synchronize(session.Root, SyncMode.MirrorToRight),
            };
            using (var undo = store.Begin("Test", session.Root.LeftName!, session.Root.RightName!)) Assert.Empty((await session.RunAsync(plan, _folders, undo: undo)).Problems);
            if (plan.Actions.Count == 0) continue;
            var (leftDone, rightDone, modesDone) = (ReadLeft(), Read("/right"), Modes());
            var entry = store.Read()[0];
            var result = await store.UndoAsync(entry, _folders);
            ThrowIfDifferent(left, right, modes);
            result = await store.RedoAsync(entry, _folders);
            ThrowIfDifferent(leftDone, rightDone, modesDone);
            result = await store.UndoAsync(entry, _folders);
            ThrowIfDifferent(left, right, modes);

            object ReadLeft() => isBetweenServers ? Read("/left") : folders.Read(CompareSide.Left);

            void ThrowIfDifferent(object expectedLeft, object expectedRight, string expectedModes)
            {
                Assert.Equal("", string.Join('\n', result.Problems));
                Assert.Equal(expectedRight, Read("/right"));
                Assert.Equal(expectedModes, Modes());
                Assert.Equal(expectedLeft, ReadLeft());
            }

            await session.RescanPathsAsync(result.Paths);
            Assert.Equal(TestFolders.Describe(await Open(session.Root.LeftName!, session.Root.RightName!, Contents)), TestFolders.Describe(session));
        }

        string Modes() => string.Join(", ", _server.Files.Read("/right").Keys.Select(path => $"{path} {_server.Files.Find("/right/" + path.TrimEnd('/'), true)!.Mode:x}"));
    }

    [Fact]
    public async Task What_could_not_be_moved_stays_on_the_server()
    {
        foreach (string name in new[] { "a/1.txt", "a/2.txt", "b/3.txt" }) Write(name, name);
        var session = await Open();
        _server.Intercept = (request, path) => request == Request.Open && path.EndsWith("2.txt", StringComparison.Ordinal) ? 3u : 0;
        var result = await session.RunAsync(FolderPlan.Move(session.Root.Children, CompareSide.Left), _folders);
        _server.Intercept = null;
        Assert.Equal((2, 1), (result.Moved, result.Problems.Count));
        Assert.Equal(["a/", "a/2.txt"], _server.Files.Read("/data").Keys);
        Assert.Equal(["a", "a/1.txt", "b", "b/3.txt"], _folders.Read(CompareSide.Left).Keys);
    }

    [Fact]
    public async Task Moving_a_file_onto_itself_does_not_lose_it()
    {
        Write("a/1.txt", "precious");
        Write("2.txt", "precious too");
        string sameServer = (_server.Address + "/data").Replace("127.0.0.1", "localhost");
        var session = await Open(_server.Address + "/data", sameServer);
        Assert.Equal((false, 2), (session.IsOverlapping, session.Root.GetCount(ItemStatus.Same)));
        var result = await session.RunAsync(FolderPlan.Move(session.Root.Children, CompareSide.Right), _folders);
        Assert.Equal((0, 2), (result.Moved, result.Problems.Count(problem => problem.Message.Contains("place are the same"))));
        Assert.Contains("The folder was kept", Assert.Single(result.Problems, problem => problem.Path.EndsWith("/a", StringComparison.Ordinal)).Message);
        Assert.Equal(["2.txt", "a/", "a/1.txt"], _server.Files.Read("/data").Keys);
        Assert.Equal("precious", _server.Files.Read("/data")["a/1.txt"].Text);
    }

    [Fact]
    public async Task Items_on_a_server_are_renamed_and_get_other_dates()
    {
        _folders.Write(CompareSide.Left, "sub/new.txt", "1", 5);
        Write("sub/old.txt", "1");
        Write("sub/other.txt", "1");
        var session = await Open();
        var item = await session.RenameAsync(TestFolders.Find(session, "sub/old.txt"), CompareSide.Right, "new.txt");
        Assert.Equal(("new.txt", "new.txt", ItemStatus.Same), (item!.LeftName, item.RightName, item.Status));
        await Assert.ThrowsAsync<IOException>(() => session.RenameAsync(item, CompareSide.Right, "other.txt"));
        Assert.Empty(await session.SetDatesAsync([item, item.Parent!], CompareSide.Right, null));
        Assert.Equal(TestFolders.Noon.AddMinutes(5), _server.Files.Read("/data")["sub/new.txt"].Modified);
        await session.CreateFolderAsync(session.Root, CompareSide.Right, "made");
        Assert.Equal(["made/", "sub/", "sub/new.txt", "sub/other.txt"], _server.Files.Read("/data").Keys);
        Assert.Equal(TestFolders.Describe(await Open()), TestFolders.Describe(session));
        Assert.False(session.HasAttributes(CompareSide.Right));
    }

    [Fact]
    public async Task Without_a_connection_a_plan_ends_soon()
    {
        for (int i = 0; i < 300; i++) _folders.Write(CompareSide.Left, $"{i}", "1");
        var session = await Open();
        _server.Stop();
        var watch = Stopwatch.StartNew();
        var result = await session.RunAsync(FolderPlan.Synchronize(session.Root, SyncMode.UpdateRight), _folders);
        Assert.Equal((0, 300), (result.Copied, result.Problems.Count));
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Cancelling_keeps_what_is_done_and_leaves_nothing_unfinished()
    {
        for (int i = 0; i < 200; i++) _folders.Write(CompareSide.Left, $"{i}", "new");
        File.WriteAllBytes(Path.Combine(_folders.Left, "large"), new byte[30_000_000]);
        var session = await Open();
        using var source = new CancellationTokenSource();
        int writes = 0;
        _server.Intercept = (request, _) =>
        {
            if (request == Request.Write && Interlocked.Increment(ref writes) == 300) source.Cancel();
            return 0;
        };
        var result = await session.RunAsync(FolderPlan.Synchronize(session.Root, SyncMode.UpdateRight), _folders, null, source.Token);
        Assert.True(result.WasCancelled);
        Assert.Empty(result.Problems);
        Assert.Equal(200, result.Copied);
        Assert.Equal(200, _server.Files.Read("/data").Count);
        Assert.Equal(1, session.Root.GetCount(ItemStatus.LeftOnly));
    }

    [Theory]
    [InlineData("solid.7z")]
    [InlineData("Deflate.zip")]
    public async Task Archives_are_compared_with_servers_and_unpacked_there(string name)
    {
        string archive = ArchiveTests.GetFile(name);
        var session = await Open(archive, _server.Address + "/data");
        var result = await session.RunAsync(FolderPlan.Synchronize(session.Root, SyncMode.UpdateRight), _folders);
        Assert.Empty(result.Problems);
        Assert.True(result.Copied > 0);
        session = await Open(archive, _server.Address + "/data", Contents);
        Assert.Equal(result.Copied, FolderCompareSession.EnumerateItems(session.Root).Count(item => item is not FolderNode && item.Status == ItemStatus.Same));

        // The same from an unpacked copy on disk.
        var onDisk = await Open(archive, _folders.Left);
        await onDisk.RunAsync(FolderPlan.Synchronize(onDisk.Root, SyncMode.UpdateRight), _folders);
        Assert.Equal(_folders.Read(CompareSide.Left).Where(entry => entry.Value.Text is not null).Select(entry => (entry.Key, entry.Value.Text)), Read("/data").Where(entry => entry.Value.Text is not null).Select(entry => (entry.Key, entry.Value.Text)));
    }

    [Fact]
    public async Task Many_small_files_do_not_wait_for_each_other()
    {
        for (int i = 0; i < 500; i++) _folders.Write(CompareSide.Left, $"{i / 20}/{i}", $"{i}");
        await Open();
        _server.Delay = TimeSpan.FromMilliseconds(30);
        var watch = Stopwatch.StartNew();
        var session = await Open();
        var result = await session.RunAsync(FolderPlan.Synchronize(session.Root, SyncMode.UpdateRight), _folders);
        Assert.Equal((500, 0), (result.Copied, result.Problems.Count));
        session = await Open(options: Contents);
        Assert.Equal(ItemStatus.Same, session.Root.Status);
        result = await session.RunAsync(FolderPlan.Delete(session.Root.Children.ToList(), CompareSide.Right), _folders);
        Assert.Equal((500, 0), (result.Deleted, result.Problems.Count));
        Assert.Empty(_server.Files.Read("/data"));

        // There are about 6,000 answers of 30 ms, which would take 3 minutes one after the other.
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(30));
    }

    private Task<FolderCompareSession> Open(FolderCompareOptions? options = null) => Open(_folders.Left, _server.Address + "/data", options);

    private static async Task<FolderCompareSession> Open(string left, string right, FolderCompareOptions? options = null)
    {
        var session = await FolderCompareSession.OpenAsync(left, right, options ?? FolderCompareOptions.Default);
        await session.CompareContentsAsync();
        return session;
    }

    /// <summary>With the same dates as <see cref="TestFolders.Write"/>.</summary>
    private void Write(string path, string text, int minutes = 0) =>
        _server.Files.Write("/data/" + path, text).Modified = TestTree.ToSeconds(TestFolders.Noon.AddMinutes(minutes));

    private void Upload(TestFolders folders, CompareSide side, string target)
    {
        foreach (var (path, (text, modified)) in folders.Read(side))
        {
            if (text is null) _server.Files.CreateFolder($"{target}/{path}/x");
            if (text is null) _server.Files.Delete($"{target}/{path}/x");
            else _server.Files.Write($"{target}/{path}", text).Modified = TestTree.ToSeconds(modified);
        }
    }

    /// <summary>In the same form as <see cref="TestFolders.Read"/>.</summary>
    private SortedDictionary<string, (string? Text, DateTime Modified)> Read(string folder)
    {
        var result = new SortedDictionary<string, (string?, DateTime)>(StringComparer.Ordinal);
        foreach (var (path, (text, modified)) in _server.Files.Read(folder)) result[path.TrimEnd('/')] = (path.EndsWith('/') ? null : text, modified);
        return result;
    }
}
