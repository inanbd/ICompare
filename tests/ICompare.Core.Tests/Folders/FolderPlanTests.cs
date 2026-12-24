using ICompare.Core.Folders;

namespace ICompare.Core.Tests.Folders;

public sealed class FolderPlanTests : IDisposable
{
    private static readonly FolderCompareOptions Contents = new() { Mode = FolderCompareMode.Contents };

    private readonly TestFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    [Theory]
    [InlineData(SyncMode.UpdateLeft)]
    [InlineData(SyncMode.UpdateRight)]
    [InlineData(SyncMode.UpdateBoth)]
    [InlineData(SyncMode.MirrorToLeft)]
    [InlineData(SyncMode.MirrorToRight)]
    public async Task SynchronizesRandomFoldersLikeAModel(SyncMode mode)
    {
        for (int round = 0; round < 12; round++)
        {
            using var folders = new TestFolders();
            CreateRandomTrees(folders, new Random(100 * (int)mode + round));
            var (left, right) = (folders.Read(CompareSide.Left), folders.Read(CompareSide.Right));
            var (expectedLeft, expectedRight) = (Copy(left), Copy(right));
            foreach (string path in left.Keys.Union(right.Keys))
            {
                bool onLeft = left.TryGetValue(path, out var l), onRight = right.TryGetValue(path, out var r);
                if (l.Text == r.Text && onLeft == onRight) continue;
                bool toRight = mode is SyncMode.MirrorToRight || (mode is SyncMode.UpdateRight or SyncMode.UpdateBoth && onLeft && (!onRight || l.Modified > r.Modified));
                bool toLeft = mode is SyncMode.MirrorToLeft || (mode is SyncMode.UpdateLeft or SyncMode.UpdateBoth && onRight && (!onLeft || r.Modified > l.Modified));
                if (toRight) Assign(expectedRight, path, onLeft, l);
                if (toLeft) Assign(expectedLeft, path, onRight, r);
            }

            var session = await folders.Open(Contents);
            var plan = FolderPlan.Synchronize(session.Root, mode);
            var result = await session.RunAsync(plan, folders);
            Assert.Empty(result.Problems);
            Assert.Equal((plan.CopyCount, plan.DeleteCount, false), (result.Copied, result.Deleted, result.WasCancelled));
            Assert.Equal(expectedLeft, folders.Read(CompareSide.Left));
            Assert.Equal(expectedRight, folders.Read(CompareSide.Right));

            // The tree in memory must look as if the folders had been compared again.
            Assert.Equal(TestFolders.Describe(await folders.Open(Contents)), TestFolders.Describe(session));
            Assert.Empty(FolderPlan.Synchronize(session.Root, mode).Actions);
        }

        static SortedDictionary<string, (string?, DateTime)> Copy(SortedDictionary<string, (string?, DateTime)> tree) => new(tree, StringComparer.Ordinal);

        static void Assign(SortedDictionary<string, (string?, DateTime)> tree, string path, bool exists, (string?, DateTime) entry)
        {
            if (exists) tree[path] = entry;
            else tree.Remove(path);
        }
    }

    internal static void CreateRandomTrees(TestFolders folders, Random random)
    {
        Fill("", 0);

        void Fill(string prefix, int depth)
        {
            for (int i = 0; i < random.Next(1, 6); i++)
            {
                foreach (var side in Enum.GetValues<CompareSide>())
                {
                    if (random.Next(4) == 0) continue;
                    folders.Write(side, $"{prefix}f{i}", random.Next(3) switch { 0 => "abc", 1 => "xyz", _ => "longer" }, 5 * random.Next(3));
                }
            }

            for (int i = 0; i < random.Next(4) && depth < 4; i++)
            {
                if (random.Next(3) == 0) Directory.CreateDirectory(Path.Combine(folders.GetRoot((CompareSide)random.Next(2)), $"{prefix}e{i}"));
                Fill($"{prefix}d{i}/", depth + 1);
            }
        }
    }

    [Fact]
    public async Task CopiesOnlyWhatIsSelected()
    {
        _folders.Write(CompareSide.Left, "a/b/new.txt", "new");
        _folders.Write(CompareSide.Left, "a/b/other.txt", "other");
        _folders.Write(CompareSide.Left, "c.txt", "left", -5);
        _folders.Write(CompareSide.Right, "c.txt", "right!");
        _folders.Write(CompareSide.Right, "d.txt", "right");
        var session = await _folders.Open();

        var plan = FolderPlan.Copy([TestFolders.Find(session, "a/b/new.txt"), TestFolders.Find(session, "c.txt"), TestFolders.Find(session, "d.txt")], CompareSide.Right);
        Assert.Equal((2, 7L, 1, 1, 0), (plan.CopyCount, plan.CopySize, plan.ReplaceCount, plan.ReplaceNewerCount, plan.DeleteCount));
        Assert.Equal(2, plan.Actions.Count(action => action.Kind == FileActionKind.CreateFolder));
        await session.RunAsync(plan, _folders);

        Assert.Equal(["a", "a/b", "a/b/new.txt", "c.txt", "d.txt"], _folders.Read(CompareSide.Right).Keys);
        Assert.Equal(("left", TestFolders.Noon.AddMinutes(-5)), _folders.Read(CompareSide.Right)["c.txt"]);
        Assert.Equal(ItemStatus.LeftOnly, TestFolders.Find(session, "a/b/other.txt").Status);
        Assert.Equal(ItemStatus.Same, TestFolders.Find(session, "c.txt").Status);
        Assert.Empty(_folders.Recycled);
    }

    [Fact]
    public async Task DeletesToTheRecycleBin()
    {
        _folders.WriteBoth("a/1.txt", "1");
        _folders.Write(CompareSide.Right, "a/2.txt", "2");
        _folders.WriteBoth("b.txt", "1");
        var session = await _folders.Open();
        var plan = FolderPlan.Delete([TestFolders.Find(session, "a"), TestFolders.Find(session, "b.txt")], CompareSide.Right);
        Assert.Equal(3, plan.DeleteCount);
        var result = await session.RunAsync(plan, _folders);
        Assert.Equal(3, result.Deleted);
        Assert.Equal(["right/a", "right/b.txt"], _folders.Recycled);
        Assert.Equal(["a", "a/1.txt", "b.txt"], _folders.Read(CompareSide.Left).Keys);
        Assert.Equal(["a", "1.txt", "b.txt"], FolderCompareSession.EnumerateItems(session.Root).Select(item => item.Name));
        Assert.Equal(3, session.Root.GetCount(ItemStatus.LeftOnly));
    }

    [Fact]
    public async Task LeavesFilesAloneThatChangedAfterTheComparison()
    {
        _folders.Write(CompareSide.Left, "source.txt", "1");
        _folders.Write(CompareSide.Left, "target.txt", "1");
        _folders.Write(CompareSide.Right, "target.txt", "22", -5);
        _folders.Write(CompareSide.Left, "appeared.txt", "1");
        _folders.Write(CompareSide.Left, "vanished.txt", "1");
        _folders.Write(CompareSide.Right, "deleted.txt", "1");
        _folders.Write(CompareSide.Left, "fine.txt", "1");
        var session = await _folders.Open();
        var plan = FolderPlan.Synchronize(session.Root, SyncMode.MirrorToRight);
        Assert.Equal((5, 1), (plan.CopyCount, plan.DeleteCount));

        _folders.Write(CompareSide.Left, "source.txt", "edited");
        _folders.Write(CompareSide.Right, "target.txt", "my work", 1);
        _folders.Write(CompareSide.Right, "appeared.txt", "my work");
        File.Delete(Path.Combine(_folders.Left, "vanished.txt"));
        _folders.Write(CompareSide.Right, "deleted.txt", "2", 1);

        var result = await session.RunAsync(plan, _folders);
        Assert.Equal(["appeared.txt", "deleted.txt", "source.txt", "target.txt", "vanished.txt"], result.Problems.Select(problem => Path.GetFileName(problem.Path)));
        Assert.Equal("Another file with the same name is in the way.", result.Problems[0].Message);
        Assert.All(result.Problems.Skip(1), problem => Assert.Contains("changed after the comparison", problem.Message));
        Assert.Equal((1, 0), (result.Copied, result.Deleted));
        var right = _folders.Read(CompareSide.Right);
        Assert.Equal(["appeared.txt", "deleted.txt", "fine.txt", "target.txt"], right.Keys);
        Assert.Equal(("my work", "my work", "2"), (right["target.txt"].Text, right["appeared.txt"].Text, right["deleted.txt"].Text));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KeepsFilesTheUserHasNotSeen(bool filtered)
    {
        _folders.Write(CompareSide.Right, "old/a.txt", "1");
        _folders.Write(CompareSide.Right, "old/sub/b.txt", "1");
        _folders.Write(CompareSide.Right, "old/gone/c.txt", "1");
        if (filtered) _folders.Write(CompareSide.Right, "old/sub/notes.tmp", "keep");
        var session = await _folders.Open(new FolderCompareOptions { Filter = "-*.tmp" });
        if (!filtered) _folders.Write(CompareSide.Right, "old/sub/notes.tmp", "keep");

        var result = await session.RunAsync(FolderPlan.Synchronize(session.Root, SyncMode.MirrorToRight), _folders);
        Assert.Equal(["old", "old/sub", "old/sub/notes.tmp"], _folders.Read(CompareSide.Right).Keys);
        Assert.Equal(3, result.Deleted);
        Assert.Equal(2, result.Problems.Count);
        Assert.All(result.Problems, problem => Assert.Contains("kept", problem.Message));
        Assert.Equal(["old/a.txt", "old/gone", "old/sub/b.txt"], _folders.Recycled.Select(path => path["right/".Length..]).Order(StringComparer.Ordinal));
        Assert.Equal(["old", "sub"], FolderCompareSession.EnumerateItems(session.Root).Select(item => item.Name));
    }

    [Fact]
    public async Task CopyingNeverGoesThroughALink()
    {
        _folders.Write(CompareSide.Left, "docs/sub/a.txt", "a");
        Directory.CreateSymbolicLink(Path.Combine(_folders.Right, "docs"), _folders.Outside);
        var session = await _folders.Open();

        var result = await session.RunAsync(FolderPlan.Copy(session.Root.Children, CompareSide.Right), _folders);

        Assert.Equal(0, result.Copied);
        Assert.Contains(result.Problems, problem => problem.Message == "A link with the same name is in the way.");
        Assert.Empty(Directory.GetFileSystemEntries(_folders.Outside));
    }

    [Fact]
    public async Task DeletingALinkKeepsWhatItPointsTo()
    {
        string precious = Path.Combine(_folders.Outside, "precious.txt");
        File.WriteAllText(precious, "1");
        _folders.Write(CompareSide.Right, "old/file.txt", "1");
        Directory.CreateSymbolicLink(Path.Combine(_folders.Right, "old", "folder"), _folders.Outside);
        File.CreateSymbolicLink(Path.Combine(_folders.Right, "old", "file"), precious);
        Directory.CreateSymbolicLink(Path.Combine(_folders.Right, "direct"), _folders.Outside);

        var session = await _folders.Open();
        var result = await session.RunAsync(FolderPlan.Synchronize(session.Root, SyncMode.MirrorToRight), _folders);
        Assert.Empty(result.Problems);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_folders.Right));
        Assert.Equal("1", File.ReadAllText(precious));
        Assert.Equal(["right/old/file.txt"], _folders.Recycled);
    }

    [Fact]
    public async Task RefusesFoldersInsideEachOther()
    {
        _folders.Write(CompareSide.Left, "inner/a.txt", "1");
        string inner = Path.Combine(_folders.Left, "inner");
        foreach (var (left, right) in new[] { (_folders.Left, inner), (inner, _folders.Left), (inner, inner + Path.DirectorySeparatorChar) })
        {
            var session = await FolderCompareSession.OpenAsync(left, right, FolderCompareOptions.Default);
            Assert.True(session.IsOverlapping);
            var plan = FolderPlan.Synchronize(session.Root, SyncMode.MirrorToRight);
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync(plan, _folders));
        }

        // A common beginning of the name is not the same as being inside.
        Directory.CreateDirectory(_folders.Left + " copy");
        Assert.False((await FolderCompareSession.OpenAsync(_folders.Left, _folders.Left + " copy", FolderCompareOptions.Default)).IsOverlapping);
        Assert.Equal(["inner", "inner/a.txt"], _folders.Read(CompareSide.Left).Keys);
    }

    /// <summary>Whole drives are no normal folders for Windows.</summary>
    [Fact]
    public async Task CopiesToAWholeDrive()
    {
        if (!OperatingSystem.IsWindows()) return;
        _folders.Write(CompareSide.Left, "sub/a.txt", "1");
        var used = DriveInfo.GetDrives().Select(drive => drive.Name[0]).ToHashSet();
        char letter = "ZYXWVUTSR".First(letter => !used.Contains(letter));
        Run($"{letter}:", _folders.Right);
        try
        {
            var session = await FolderCompareSession.OpenAsync(_folders.Left, $@"{letter}:\", FolderCompareOptions.Default);
            Assert.False(session.IsOverlapping);
            var result = await session.RunAsync(FolderPlan.Synchronize(session.Root, SyncMode.MirrorToRight), _folders);
            Assert.Empty(result.Problems);
            Assert.Equal(["sub", "sub/a.txt"], _folders.Read(CompareSide.Right).Keys);
        }
        finally
        {
            Run($"{letter}:", "/d");
        }

        static void Run(params string[] arguments)
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("subst", arguments) { RedirectStandardInput = true })!;
            process.StandardInput.Close();
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }
    }

    [Fact]
    public async Task ReplacesReadOnlyFilesAndFoldersWithTheNameOfAFile()
    {
        _folders.Write(CompareSide.Left, "readonly.txt", "new", 5);
        File.SetAttributes(_folders.Write(CompareSide.Right, "readonly.txt", "old"), FileAttributes.ReadOnly);
        foreach (string name in new[] { "source.txt", "new.txt" }) File.SetAttributes(_folders.Write(CompareSide.Left, name, "newer", 5), FileAttributes.ReadOnly);
        _folders.Write(CompareSide.Right, "source.txt", "old");
        _folders.Write(CompareSide.Left, "x", "a file");
        _folders.Write(CompareSide.Right, "x/y.txt", "in a folder");
        var session = await _folders.Open();

        // Without deleting the folder first, the file cannot be copied.
        var file = session.Root.Children.Single(item => item is { Name: "x", LeftName: not null });
        var refused = await session.RunAsync(FolderPlan.Copy([file], CompareSide.Right), _folders);
        Assert.Single(refused.Problems);

        var result = await session.RunAsync(FolderPlan.Synchronize(session.Root, SyncMode.MirrorToRight), _folders);
        Assert.Empty(result.Problems);
        var right = _folders.Read(CompareSide.Right);
        Assert.Equal(["new.txt", "readonly.txt", "source.txt", "x"], right.Keys);
        Assert.Equal(("new", "newer", "newer", "a file"), (right["readonly.txt"].Text, right["source.txt"].Text, right["new.txt"].Text, right["x"].Text));
        Assert.Equal(ItemStatus.Same, session.Root.Status);
    }

    [Fact]
    public async Task KeepsItemsTheRecycleBinRefuses()
    {
        _folders.Locked.Add(_folders.Write(CompareSide.Right, "locked.txt", "1"));
        _folders.Write(CompareSide.Right, "free.txt", "1");
        var session = await _folders.Open();
        var result = await session.RunAsync(FolderPlan.Synchronize(session.Root, SyncMode.MirrorToRight), _folders);
        Assert.Contains("Recycle Bin", Assert.Single(result.Problems).Message);
        Assert.Equal(["locked.txt"], session.Root.Children.Select(item => item.Name));
    }

    [Fact]
    public async Task CancellingKeepsFinishedCopiesAndLeavesNoHalfFiles()
    {
        for (int i = 0; i < 5; i++) File.WriteAllBytes(_folders.Write(CompareSide.Left, $"{i}.bin", ""), new byte[3_000_000]);
        var session = await _folders.Open();
        using var cancellation = new CancellationTokenSource();
        var progress = new CancelAt(0.5, cancellation);
        var result = await session.RunAsync(FolderPlan.Synchronize(session.Root, SyncMode.UpdateRight), _folders, progress, cancellation.Token);
        Assert.True(result.WasCancelled);
        Assert.InRange(result.Copied, 1, 4);
        Assert.Equal(result.Copied, Directory.GetFileSystemEntries(_folders.Right).Length);
        Assert.All(Directory.GetFiles(_folders.Right), path => Assert.Equal(3_000_000, new FileInfo(path).Length));
        Assert.Equal((result.Copied, 5 - result.Copied), (session.Root.GetCount(ItemStatus.Same), session.Root.GetCount(ItemStatus.LeftOnly)));
    }

    [Fact]
    public async Task CopiesToVeryLongPaths()
    {
        string path = string.Join('/', Enumerable.Repeat(new string('d', 60), 6)) + "/file.txt";
        _folders.Write(CompareSide.Left, path, "deep");
        var session = await _folders.Open();
        var result = await session.RunAsync(FolderPlan.Synchronize(session.Root, SyncMode.MirrorToRight), _folders);
        Assert.Empty(result.Problems);
        Assert.Equal("deep", _folders.Read(CompareSide.Right)[path].Text);
        await session.RunAsync(FolderPlan.Copy([TestFolders.Find(session, path)], CompareSide.Right), _folders);
    }

    [Fact]
    public async Task FoldersThatCouldNotBeReadAreNotDeletedOrCopied()
    {
        _folders.Write(CompareSide.Right, "a/b/c.txt", "1");
        _folders.Write(CompareSide.Left, "d/e.txt", "1");
        var session = await _folders.Open();
        foreach (string path in new[] { "a/b", "d" })
        {
            var folder = (FolderNode)TestFolders.Find(session, path);
            (folder.Problem, folder.Children) = ("Access denied", []);
        }

        var plan = FolderPlan.Synchronize(session.Root, SyncMode.MirrorToRight);
        Assert.Empty(plan.Actions);
        Assert.Equal(["a", "d"], plan.Skipped.Select(skipped => skipped.Item.Name));
        Assert.Empty(FolderPlan.Delete([TestFolders.Find(session, "a")], CompareSide.Right).Actions);
    }

    private sealed class CancelAt(double limit, CancellationTokenSource cancellation) : IProgress<double>
    {
        public void Report(double value)
        {
            if (value >= limit) cancellation.Cancel();
        }
    }
}
