using System.Buffers.Binary;
using System.Text;
using ICompare.Core.Folders;
using static ICompare.Core.Tests.Folders.TestFolders;

namespace ICompare.Core.Tests.Folders;

public sealed class UndoTests : IDisposable
{
    private static readonly FolderCompareOptions Contents = new() { Mode = FolderCompareMode.Contents };

    private readonly TestFolders _folders = new();
    private readonly FakeClock _clock = new();
    private readonly UndoStore _store;

    public UndoTests() => _store = CreateStore(_folders, false);

    public void Dispose() => _folders.Dispose();

    /// <param name="alwaysCopies">True to behave as if the folders were on another drive than the old versions.</param>
    private UndoStore CreateStore(TestFolders folders, bool alwaysCopies) => new(Path.Combine(folders.Outside, "undo"), _clock) { AlwaysCopies = alwaysCopies };

    private string[] Names(CompareSide side) => [.. _folders.Read(side).Keys];

    /// <summary>Does something that can be undone.</summary>
    private async Task<UndoEntry> Do(string title, Func<UndoRecorder, Task> action)
    {
        using (var undo = _store.Begin(title, _folders.Left, _folders.Right)) await action(undo);
        return _store.Read()[0];
    }

    private Task<UndoEntry> Run(FolderCompareSession session, FolderPlan plan) => Do("Test", async undo => Assert.Empty((await session.RunAsync(plan, _folders, undo: undo)).Problems));

    private static string Problems(UndoResult result) => string.Join("; ", result.Problems.Select(problem => $"{Path.GetFileName(problem.Path)}: {problem.Message}"));

    public enum Drive
    {
        /// <summary>Old versions are moved, and deleted files go to the Recycle Bin.</summary>
        Same,
        Other,
        SameWithoutBin,
        OtherWithoutBin,
    }

    [Theory]
    [InlineData(Drive.Same)]
    [InlineData(Drive.Other)]
    [InlineData(Drive.SameWithoutBin)]
    [InlineData(Drive.OtherWithoutBin)]
    public async Task PutsRandomTreesBack(Drive drive)
    {
        for (int seed = 0; seed < 30; seed++)
        {
            using var folders = new TestFolders { HasRecycleBin = drive is Drive.Same or Drive.Other };
            var store = CreateStore(folders, drive is Drive.Other or Drive.OtherWithoutBin);
            var random = new Random(seed);
            FolderPlanTests.CreateRandomTrees(folders, random);
            var (left, right) = (folders.Read(CompareSide.Left), folders.Read(CompareSide.Right));
            var session = await folders.Open(Contents);
            var (side, mode) = ((CompareSide)random.Next(2), (SyncMode)random.Next(5));
            var items = session.Root.Children.Where(item => item.Exists(side)).ToList();
            var target = side == CompareSide.Left ? CompareSide.Right : CompareSide.Left;
            var plan = (seed % 4) switch
            {
                0 => FolderPlan.Copy(items, target),
                1 => FolderPlan.Move(items, target),
                2 => FolderPlan.Delete(items, side),
                _ => FolderPlan.Synchronize(session.Root, mode),
            };
            using (var undo = store.Begin("Test", folders.Left, folders.Right)) Assert.Empty((await session.RunAsync(plan, folders, undo: undo)).Problems);
            var (leftDone, rightDone) = (folders.Read(CompareSide.Left), folders.Read(CompareSide.Right));
            if (plan.Actions.Count == 0)
            {
                Assert.Empty(store.Read());
                continue;
            }

            var entry = Assert.Single(store.Read());
            Assert.Equal(plan.CopyCount + plan.DeleteCount, entry.Files);
            string lines = Lines();
            for (int round = 0; round < 3; round++)
            {
                var result = await store.UndoAsync(entry, folders);
                Assert.Equal("", Problems(result));
                Assert.Equal(left, folders.Read(CompareSide.Left));
                Assert.Equal(right, folders.Read(CompareSide.Right));

                // The list shows it as undone, and the old versions do not take any space.
                Assert.Equal((true, true), (Assert.Single(store.Read()).IsUndone, store.Read()[0].CanRedo));
                Assert.Null(store.FindLast(folders.Left, folders.Right));
                Assert.Equal(entry.Id, store.FindRedo(folders.Right, folders.Left)!.Id);
                Assert.Equal(["action.json", "redo.jsonl", "steps.jsonl"], Directory.GetFiles(store.Folder, "*", SearchOption.AllDirectories).Select(Path.GetFileName).Order());
                Assert.Equal(lines, Lines());

                // Looking only at the paths that were touched is as good as comparing everything again.
                await session.RescanPathsAsync(result.Paths);
                Assert.Equal(Describe(await folders.Open(Contents)), Describe(session));

                // And the same in the other direction.
                result = await store.RedoAsync(entry, folders);
                Assert.Equal("", Problems(result));
                Assert.Equal(leftDone, folders.Read(CompareSide.Left));
                Assert.Equal(rightDone, folders.Read(CompareSide.Right));
                Assert.Equal((false, false, entry.Files), (store.Read()[0].IsUndone, store.Read()[0].CanRedo, store.Read()[0].Files));
                Assert.Equal(entry.Id, store.FindLast(folders.Left, folders.Right)!.Id);
                Assert.Null(store.FindRedo(folders.Left, folders.Right));
                Assert.Equal(lines, Lines());
                await session.RescanPathsAsync(result.Paths);
                Assert.Equal(Describe(await folders.Open(Contents)), Describe(session));
            }

            string Lines() => string.Join('\n', store.ReadLines(entry).Select(line => $"{line}").Order(StringComparer.Ordinal));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeavesFilesAloneThatWereChangedSinceThen(bool alwaysCopies)
    {
        foreach (string name in new[] { "changed.txt", "fine.txt", "gone.txt", "new.txt", "new and changed.txt" }) _folders.Write(CompareSide.Left, name, "left", 5);
        foreach (string name in new[] { "changed.txt", "fine.txt", "gone.txt" }) _folders.Write(CompareSide.Right, name, "right");
        _folders.Write(CompareSide.Right, "deleted.txt", "deleted");
        _folders.Write(CompareSide.Right, "deleted/and new.txt", "deleted");
        var store = CreateStore(_folders, alwaysCopies);
        var session = await _folders.Open();
        using (var undo = store.Begin("Test", _folders.Left, _folders.Right)) await session.RunAsync(FolderPlan.Synchronize(session.Root, SyncMode.MirrorToRight), _folders, undo: undo);
        _folders.Write(CompareSide.Right, "changed.txt", "my work", 9);
        _folders.Write(CompareSide.Right, "new and changed.txt", "my work", 9);
        _folders.Write(CompareSide.Right, "deleted.txt", "my work", 9);
        File.Delete(Path.Combine(_folders.Right, "gone.txt"));

        var result = await store.UndoAsync(store.Read()[0], _folders);
        Assert.Equal(
            ["changed.txt", "deleted.txt", "gone.txt", "new and changed.txt"],
            result.Problems.Select(problem => Path.GetFileName(problem.Path)));
        Assert.Equal((3, false), (result.Done, result.WasCancelled));
        var right = _folders.Read(CompareSide.Right);
        Assert.Equal(["changed.txt", "deleted", "deleted.txt", "deleted/and new.txt", "fine.txt", "new and changed.txt"], right.Keys);
        Assert.Equal(("my work", "my work", "my work", "right"), (right["changed.txt"].Text, right["deleted.txt"].Text, right["new and changed.txt"].Text, right["fine.txt"].Text));

        // Ctrl+Z goes on to the action before, but the rest can still be undone from the list.
        var entry = Assert.Single(store.Read());
        Assert.Equal((false, true), (entry.IsUndone, entry.IsPartlyUndone));
        Assert.Null(store.FindLast(_folders.Left, _folders.Right));
        Assert.Equal(7, store.ReadLines(entry).Count);
        File.Delete(Path.Combine(_folders.Right, "deleted.txt"));
        result = await store.UndoAsync(entry, _folders);
        Assert.Equal((1, 3), (result.Done, result.Problems.Count));
        Assert.Equal("deleted", _folders.Read(CompareSide.Right)["deleted.txt"].Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BringsMovedFilesBackWithTheirAttributes(bool alwaysCopies)
    {
        string origin = _folders.Write(CompareSide.Left, "sub/a.txt", "left", 5), target = _folders.Write(CompareSide.Right, "sub/a.txt", "right");
        File.SetAttributes(origin, FileAttributes.ReadOnly);
        var store = CreateStore(_folders, alwaysCopies);
        var session = await _folders.Open();
        using (var undo = store.Begin("Move", _folders.Left, _folders.Right)) await session.RunAsync(FolderPlan.Move(session.Root.Children, CompareSide.Right), _folders, undo: undo);
        Assert.Empty(Names(CompareSide.Left));
        var entry = store.Read()[0];
        Assert.Equal((1, 1), (entry.Files, entry.Folders));
        Assert.Contains(new UndoLine(UndoKind.File, Path.GetFullPath(target), true, false, Path.GetFullPath(origin)), store.ReadLines(entry));

        // Something new in the old place is not overwritten, and nothing gets lost.
        _folders.Write(CompareSide.Left, "sub/a.txt", "in the way");
        Assert.Contains("old place", Problems(await store.UndoAsync(entry, _folders)));
        Assert.Equal(("in the way", "left"), (File.ReadAllText(origin), File.ReadAllText(target)));
        File.Delete(origin);

        // Without the old version, at least the moved file comes back.
        string kept = Assert.Single(Directory.GetFiles(store.Folder, "1", SearchOption.AllDirectories));
        string away = Path.Combine(_folders.Outside, "away");
        File.Move(kept, away);
        Assert.Contains("old version is missing", Problems(await store.UndoAsync(store.Read()[0], _folders)));
        Assert.Equal((true, false), (File.Exists(origin), File.Exists(target)));
        File.Move(away, kept);
        Assert.Equal("", Problems(await store.UndoAsync(store.Read()[0], _folders)));
        Assert.Equal(("left", "right"), (File.ReadAllText(origin), File.ReadAllText(target)));
        Assert.Equal((true, false), (File.GetAttributes(origin).HasFlag(FileAttributes.ReadOnly), File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly)));
        Assert.True(store.Read()[0].IsUndone);

        // There and back again.
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal("", Problems(await store.RedoAsync(entry, _folders)));
            Assert.Equal((false, "left", true), (File.Exists(origin), File.ReadAllText(target), File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly)));
            Assert.Equal("", Problems(await store.UndoAsync(entry, _folders)));
            Assert.Equal(("left", "right"), (File.ReadAllText(origin), File.ReadAllText(target)));
            Assert.Equal((true, false), (File.GetAttributes(origin).HasFlag(FileAttributes.ReadOnly), File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RedoLeavesFilesAloneThatWereChangedSinceThen(bool alwaysCopies)
    {
        foreach (string name in new[] { "changed.txt", "fine.txt", "new.txt", "other source.txt", "no source.txt", "in the way.txt" }) _folders.Write(CompareSide.Left, name, "left", 5);
        foreach (string name in new[] { "changed.txt", "fine.txt", "deleted.txt", "deleted and changed.txt", "folder/a.txt", "changed folder/a.txt" }) _folders.Write(CompareSide.Right, name, "right");
        var store = CreateStore(_folders, alwaysCopies);
        var session = await _folders.Open();
        using (var undo = store.Begin("Test", _folders.Left, _folders.Right)) await session.RunAsync(FolderPlan.Synchronize(session.Root, SyncMode.MirrorToRight), _folders, undo: undo);
        var entry = store.Read()[0];

        // The copy is all that is left of one of the files, so it is kept.
        File.Delete(Path.Combine(_folders.Left, "no source.txt"));
        Assert.Equal("", Problems(await store.UndoAsync(entry, _folders)));
        Assert.Single(Directory.GetFiles(store.GetFilesFolder(entry)));

        _folders.Write(CompareSide.Right, "changed.txt", "my work", 9);
        _folders.Write(CompareSide.Right, "in the way.txt", "my work", 9);
        _folders.Write(CompareSide.Right, "deleted and changed.txt", "my work", 9);
        _folders.Write(CompareSide.Right, "changed folder/b.txt", "my work", 9);
        _folders.Write(CompareSide.Left, "other source.txt", "newer", 9);
        var result = await store.RedoAsync(entry, _folders);
        Assert.Equal(
            ["changed folder", "changed.txt", "deleted and changed.txt", "in the way.txt", "other source.txt"],
            result.Problems.Select(problem => Path.GetFileName(problem.Path)));
        Assert.Contains("copied from is not there any more, or it was changed", Problems(result));
        Assert.Equal((5, false), (result.Done, result.WasCancelled));
        var right = _folders.Read(CompareSide.Right);
        Assert.Equal(["changed folder", "changed folder/a.txt", "changed folder/b.txt", "changed.txt", "deleted and changed.txt", "fine.txt", "in the way.txt", "new.txt", "no source.txt"], right.Keys);
        Assert.Equal(("my work", "left", "left", "left"), (right["changed.txt"].Text, right["fine.txt"].Text, right["new.txt"].Text, right["no source.txt"].Text));

        // Ctrl+Y does not try the rest again, and Ctrl+Z takes back what was done.
        Assert.Null(store.FindRedo(_folders.Left, _folders.Right));
        entry = store.FindLast(_folders.Left, _folders.Right)!;
        Assert.Equal((false, false, true, true), (entry.IsUndone, entry.IsPartlyUndone, entry.CanRedo, entry.IsPartlyRedone));
        Assert.Equal(10, store.ReadLines(entry).Count);
        result = await store.UndoAsync(entry, _folders);
        Assert.Equal(("", 5), (Problems(result), result.Done));
        Assert.Equal("right", _folders.Read(CompareSide.Right)["folder/a.txt"].Text);
        Assert.Equal(["changed folder", "changed folder/a.txt", "changed folder/b.txt", "changed.txt", "deleted and changed.txt", "deleted.txt", "fine.txt", "folder", "folder/a.txt", "in the way.txt"], Names(CompareSide.Right));
    }

    [Fact]
    public async Task RedoGoesForwardStepByStepUntilSomethingNewIsDone()
    {
        string file = _folders.Write(CompareSide.Left, "sub/a.txt", "1");
        _folders.Write(CompareSide.Right, "sub/a.txt", "1", 30);
        var session = await _folders.Open();
        await Do("Date", undo => session.SetDatesAsync([Find(session, "sub/a.txt")], CompareSide.Left, null, undo: undo));
        await Do("Attributes", undo => session.SetAttributesAsync([Find(session, "sub/a.txt")], CompareSide.Left, FileAttributes.ReadOnly, 0, undo: undo));
        await Do("New folder", undo => session.CreateFolderAsync((FolderNode)Find(session, "sub"), CompareSide.Left, "new", undo: undo));
        await Do("Rename file", undo => session.RenameAsync(Find(session, "sub/a.txt"), CompareSide.Left, "b.txt", undo: undo));
        await Do("Rename folder", undo => session.RenameAsync(Find(session, "sub"), CompareSide.Left, "other", undo: undo));
        string[] titles = ["Date", "Attributes", "New folder", "Rename file", "Rename folder"];
        for (int round = 0; round < 2; round++)
        {
            Assert.Null(_store.FindRedo(_folders.Left, _folders.Right));
            foreach (string title in titles.Reverse())
            {
                var last = _store.FindLast(_folders.Left, _folders.Right)!;
                Assert.Equal(title, last.Title);
                Assert.Equal("", Problems(await _store.UndoAsync(last, _folders)));
                Assert.Equal(title, _store.FindRedo(_folders.Left, _folders.Right)!.Title);
            }

            Assert.Null(_store.FindLast(_folders.Left, _folders.Right));
            Assert.Equal(["sub", "sub/a.txt"], Names(CompareSide.Left));
            Assert.Equal((Noon, false), (File.GetLastWriteTimeUtc(file), File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly)));
            foreach (string title in titles)
            {
                var next = _store.FindRedo(_folders.Left, _folders.Right)!;
                Assert.Equal(title, next.Title);
                Assert.Equal("", Problems(await _store.RedoAsync(next, _folders)));
                Assert.Equal(title, _store.FindLast(_folders.Left, _folders.Right)!.Title);
            }

            Assert.Equal(["other", "other/b.txt", "other/new"], Names(CompareSide.Left));
            string renamed = Path.Combine(_folders.Left, "other", "b.txt");
            Assert.Equal((Noon.AddMinutes(30), true), (File.GetLastWriteTimeUtc(renamed), File.GetAttributes(renamed).HasFlag(FileAttributes.ReadOnly)));
        }

        // The list still offers it, but Ctrl+Y would do something that nobody expects now.
        var entry = _store.FindLast(_folders.Left, _folders.Right)!;
        await _store.UndoAsync(entry, _folders);
        session = await _folders.Open();
        await Do("Something new", undo => session.CreateFolderAsync(session.Root, CompareSide.Left, "new", undo: undo));
        Assert.Null(_store.FindRedo(_folders.Left, _folders.Right));
        Assert.Equal("", Problems(await _store.RedoAsync(entry, _folders)));
        Assert.Equal("Rename folder", _store.FindLast(_folders.Left, _folders.Right)!.Title);
    }

    [Fact]
    public async Task UndoWorksEvenIfItCannotBeRedone()
    {
        _folders.Write(CompareSide.Left, "a.txt", "left", 5);
        _folders.Write(CompareSide.Right, "a.txt", "right");
        var session = await _folders.Open();
        var entry = await Run(session, FolderPlan.Copy(session.Root.Children, CompareSide.Right));
        string redo = Path.Combine(_store.Folder, entry.Id, "redo.jsonl");
        Directory.CreateDirectory(redo);
        Assert.Equal("", Problems(await _store.UndoAsync(entry, _folders)));
        Assert.Equal("right", _folders.Read(CompareSide.Right)["a.txt"].Text);
        entry = _store.Read()[0];
        Assert.Equal((true, false), (entry.IsUndone, entry.CanRedo));
        Assert.Null(_store.FindRedo(_folders.Left, _folders.Right));
        Assert.Contains("cannot be done again", (await Assert.ThrowsAsync<IOException>(() => _store.RedoAsync(entry, _folders))).Message);
        Assert.Empty(Directory.GetFiles(_store.GetFilesFolder(entry)));
    }

    [Fact]
    public async Task ReplacedFilesGetTheirAttributesBack()
    {
        _folders.Write(CompareSide.Left, "a.txt", "left", 5);
        string target = _folders.Write(CompareSide.Right, "a.txt", "right");
        File.SetAttributes(target, FileAttributes.ReadOnly);
        var session = await _folders.Open();
        var entry = await Run(session, FolderPlan.Copy(session.Root.Children, CompareSide.Right));
        Assert.Equal("", Problems(await _store.UndoAsync(entry, _folders)));
        Assert.Equal(("right", Noon, true), (File.ReadAllText(target), File.GetLastWriteTimeUtc(target), File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly)));
    }

    [Fact]
    public async Task UndoesSmallChanges()
    {
        string file = _folders.Write(CompareSide.Left, "sub/a.txt", "1");
        _folders.Write(CompareSide.Right, "sub/a.txt", "1", 30);
        var session = await _folders.Open();
        var sub = (FolderNode)Find(session, "sub");
        var entries = new List<UndoEntry>
        {
            await Do("Date", undo => session.SetDatesAsync([Find(session, "sub/a.txt")], CompareSide.Left, null, undo: undo)),
            await Do("Attributes", undo => session.SetAttributesAsync([Find(session, "sub/a.txt")], CompareSide.Left, FileAttributes.ReadOnly, 0, undo: undo)),
            await Do("New folder", undo => session.CreateFolderAsync(sub, CompareSide.Left, "new", undo: undo)),
            await Do("Rename file", undo => session.RenameAsync(Find(session, "sub/a.txt"), CompareSide.Left, "b.txt", undo: undo)),
            await Do("Rename folder", undo => session.RenameAsync(Find(session, "sub"), CompareSide.Left, "other", undo: undo)),
        };
        Assert.Equal(["other", "other/b.txt", "other/new"], Names(CompareSide.Left));
        Assert.Equal([(1, 0), (1, 0), (0, 1), (1, 0), (0, 1)], entries.Select(entry => (entry.Files, entry.Folders)));
        Assert.Equal(["Rename folder", "Rename file", "New folder", "Attributes", "Date"], _store.Read().Select(entry => entry.Title));

        // What was done later is in the way, until it is undone too.
        Assert.Contains("not exist", Problems(await _store.UndoAsync(entries[3], _folders)));
        Assert.Equal("Rename folder", _store.FindLast(_folders.Right, _folders.Left)!.Title);
        Assert.Equal("", Problems(await _store.UndoAsync(entries[4], _folders)));
        Assert.Equal("", Problems(await _store.UndoAsync(entries[3], _folders)));
        Assert.Equal(["sub", "sub/a.txt", "sub/new"], Names(CompareSide.Left));

        _folders.Write(CompareSide.Left, "sub/new/mine.txt", "1");
        Assert.Contains("other items", Problems(await _store.UndoAsync(entries[2], _folders)));
        File.Delete(Path.Combine(_folders.Left, "sub", "new", "mine.txt"));
        Assert.Equal("", Problems(await _store.UndoAsync(entries[2], _folders)));
        Assert.True(File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly));
        Assert.Equal("", Problems(await _store.UndoAsync(entries[1], _folders)));
        Assert.False(File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly));
        Assert.Equal(Noon.AddMinutes(30), File.GetLastWriteTimeUtc(file));
        var result = await _store.UndoAsync(entries[0], _folders);
        Assert.Equal((1, 0), (result.Done, result.Problems.Count));
        Assert.Equal(Noon, File.GetLastWriteTimeUtc(file));
        Assert.Null(_store.FindLast(_folders.Left, _folders.Right));
    }

    [Fact]
    public async Task UndoesTransfersToOtherFolders()
    {
        _folders.Write(CompareSide.Left, "a/1.txt", "new", 5);
        string target = Directory.CreateDirectory(Path.Combine(_folders.Outside, "target")).FullName;
        Directory.CreateDirectory(Path.Combine(target, "a"));
        File.WriteAllText(Path.Combine(target, "a", "1.txt"), "old one");
        var session = await _folders.Open();
        var transfer = await session.PrepareTransferAsync([Find(session, "a")], CompareSide.Left, target, isMove: true);
        using (var undo = _store.Begin("Move", _folders.Left, _folders.Right, target)) Assert.Empty((await session.RunAsync(transfer, _folders, undo: undo)).Problems);
        Assert.Empty(Names(CompareSide.Left));

        // As long as the other drive is not connected, nothing happens.
        Directory.Move(target, target + "2");
        Assert.Contains("not there", (await Assert.ThrowsAsync<DirectoryNotFoundException>(() => _store.UndoAsync(_store.Read()[0], _folders))).Message);
        Directory.Move(target + "2", target);
        Assert.Equal("", Problems(await _store.UndoAsync(_store.Read()[0], _folders)));
        Assert.Equal(("new", "old one"), (_folders.Read(CompareSide.Left)["a/1.txt"].Text, File.ReadAllText(Path.Combine(target, "a", "1.txt"))));
    }

    [Fact]
    public async Task CanBeStoppedAndContinued()
    {
        for (int i = 0; i < 60; i++) _folders.Write(CompareSide.Left, $"{i % 5}/{i}.txt", $"{i}");
        var before = _folders.Read(CompareSide.Left);
        var session = await _folders.Open();
        var entry = await Run(session, FolderPlan.Move(session.Root.Children, CompareSide.Right));
        using var cancellation = new CancellationTokenSource();
        int reports = 0;
        var result = await _store.UndoAsync(entry, _folders, new SynchronousProgress(_ =>
        {
            if (Interlocked.Increment(ref reports) == 20) cancellation.Cancel();
        }), cancellation.Token);
        Assert.True(result.WasCancelled);
        Assert.Empty(result.Problems);
        Assert.NotEmpty(_folders.Read(CompareSide.Right));
        Assert.Equal(60, Count(CompareSide.Left) + Count(CompareSide.Right));
        entry = _store.Read()[0];
        Assert.Equal((false, true), (entry.IsUndone, entry.IsPartlyUndone));
        Assert.Equal("", Problems(await _store.UndoAsync(entry, _folders)));
        Assert.Equal(before, _folders.Read(CompareSide.Left));
        Assert.Empty(_folders.Read(CompareSide.Right));

        // Redo as well, and from the middle it is possible to go in both directions.
        using var second = new CancellationTokenSource();
        reports = 0;
        result = await _store.RedoAsync(entry, _folders, new SynchronousProgress(_ =>
        {
            if (Interlocked.Increment(ref reports) == 20) second.Cancel();
        }), second.Token);
        Assert.True(result.WasCancelled);
        entry = _store.Read()[0];
        Assert.Equal((false, true, true), (entry.IsUndone, entry.CanRedo, entry.IsPartlyRedone));
        Assert.Equal("", Problems(await _store.RedoAsync(entry, _folders)));
        Assert.Equal((60, 0), (Count(CompareSide.Right), _folders.Read(CompareSide.Left).Count));
        Assert.Equal("", Problems(await _store.UndoAsync(entry, _folders)));
        Assert.Equal(before, _folders.Read(CompareSide.Left));
        Assert.Empty(_folders.Read(CompareSide.Right));

        int Count(CompareSide side) => _folders.Read(side).Values.Count(file => file.Text is not null);
    }

    [Fact]
    public async Task KeepsActionsForSevenDays()
    {
        _folders.Write(CompareSide.Left, "a.txt", "left", 5);
        string target = _folders.Write(CompareSide.Right, "a.txt", "right");
        File.SetAttributes(target, FileAttributes.ReadOnly);
        var session = await _folders.Open();
        var entry = await Run(session, FolderPlan.Copy(session.Root.Children, CompareSide.Right));
        Assert.InRange(_store.GetSize(), 5, 5000);
        _clock.Now = _clock.Now.AddDays(6.9);
        _store.RemoveOld();
        Assert.Equal(entry, Assert.Single(_store.Read()));
        _clock.Now = _clock.Now.AddDays(0.2);
        _store.RemoveOld();
        Assert.Empty(_store.Read());
        Assert.Equal((0, 0), (_store.GetSize(), Directory.GetDirectories(_store.Folder).Length));
        Assert.Contains("removed", (await Assert.ThrowsAsync<IOException>(() => _store.UndoAsync(entry, _folders))).Message);
        Assert.Equal("left", File.ReadAllText(target));
    }

    [Fact]
    public async Task DoesNotLoseWhatIsBeingRecorded()
    {
        _folders.Write(CompareSide.Left, "a.txt", "left", 5);
        _folders.Write(CompareSide.Right, "a.txt", "right");
        var session = await _folders.Open();
        var undo = _store.Begin("Test", _folders.Left, _folders.Right);
        await session.RunAsync(FolderPlan.Copy(session.Root.Children, CompareSide.Right), _folders, undo: undo);
        _store.Clear();
        var entry = Assert.Single(_store.Read());
        await Assert.ThrowsAsync<IOException>(() => _store.UndoAsync(entry, _folders));

        // If the program ends in the middle, everything until then can be undone. The last line can be incomplete.
        undo.Dispose();
        File.AppendAllText(_store.GetStepsPath(entry), "{\"kind\":\"file\",\"pa");
        Assert.Equal("", Problems(await _store.UndoAsync(entry with { Files = 0 }, _folders)));
        Assert.Equal("right", _folders.Read(CompareSide.Right)["a.txt"].Text);
        _store.Clear();
        Assert.Empty(_store.Read());

        // Actions that did nothing are not worth remembering.
        _store.Begin("Nothing", _folders.Left, _folders.Right).Dispose();
        Assert.Empty(_store.Read());
        Assert.Empty(new UndoStore(Path.Combine(_folders.Outside, "none")).Read());
    }

    [Fact]
    public async Task FilesStayIfTheirOldVersionCannotBeKept()
    {
        _folders.Write(CompareSide.Left, "a.txt", "left", 5);
        _folders.Write(CompareSide.Right, "a.txt", "right");
        _folders.HasRecycleBin = false;
        var store = CreateStore(_folders, true);
        var session = await _folders.Open();
        using (var undo = store.Begin("Test", _folders.Left, _folders.Right))
        {
            Directory.Delete(store.GetFilesFolder(store.Read()[0]));
            var copied = await session.RunAsync(FolderPlan.Copy(session.Root.Children, CompareSide.Right), _folders, undo: undo);
            var deleted = await session.RunAsync(FolderPlan.Delete(session.Root.Children, CompareSide.Right), _folders, undo: undo);
            foreach (var result in new[] { copied, deleted }) Assert.Contains("could not be kept, so the file was left alone", Assert.Single(result.Problems).Message);
        }

        Assert.Equal(("left", "right"), (_folders.Read(CompareSide.Left)["a.txt"].Text, _folders.Read(CompareSide.Right)["a.txt"].Text));
        Assert.Empty(store.Read());
    }

    [Fact]
    public async Task LinksAreReported()
    {
        if (OperatingSystem.IsWindows()) return; // Only administrators can create them there.
        _folders.Write(CompareSide.Right, "a/file.txt", "1");
        File.CreateSymbolicLink(Path.Combine(_folders.Right, "a", "link"), "file.txt");
        var session = await _folders.Open();
        var entry = await Run(session, FolderPlan.Delete(session.Root.Children, CompareSide.Right));
        Assert.Contains("Links cannot be restored", Problems(await _store.UndoAsync(entry, _folders)));
        Assert.Equal(["a", "a/file.txt"], Names(CompareSide.Right));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void FindsItemsInTheRecycleBinOfWindows(int version)
    {
        string bin = Directory.CreateDirectory(Path.Combine(_folders.Outside, "bin")).FullName;
        string file = Path.Combine(_folders.Left, "file.txt"), folder = Path.Combine(_folders.Left, "folder");
        Put("AAAAAA.txt", file, Noon.AddHours(-1), "older");
        Put("BBBBBB.txt", file, Noon.AddSeconds(1), "right one");
        Put("CCCCCC.txt", file, Noon.AddHours(1), "newer");
        Put("DDDDDD", folder, Noon, null);
        File.WriteAllBytes(Path.Combine(bin, "$IEEEEEE"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(bin, "$IFFFFFF"), new byte[100]);

        var problems = RecycledFiles.Restore(bin, [new RecycledItem(file, Noon), new RecycledItem(folder, Noon), new RecycledItem(Path.Combine(_folders.Left, "other"), Noon)]);
        Assert.Equal("other", Path.GetFileName(Assert.Single(problems).Path));
        Assert.Equal(["file.txt", "folder", "folder/inside.txt"], Names(CompareSide.Left));
        Assert.Equal("right one", File.ReadAllText(file));
        Assert.Equal(["$IAAAAAA.txt", "$ICCCCCC.txt", "$IEEEEEE", "$IFFFFFF", "$RAAAAAA.txt", "$RCCCCCC.txt"], new DirectoryInfo(bin).GetFileSystemInfos().Select(info => info.Name).Order(StringComparer.Ordinal));

        // Nothing is overwritten.
        Assert.Single(RecycledFiles.Restore(bin, [new RecycledItem(file, Noon.AddMinutes(30))]));
        Assert.Equal("right one", File.ReadAllText(file));
        Assert.Single(RecycledFiles.Restore(Path.Combine(bin, "none"), [new RecycledItem(file, Noon)]));

        void Put(string name, string path, DateTime time, string? text)
        {
            byte[] info = new byte[version == 1 ? 24 + 520 : 28 + 2 * (path.Length + 1)];
            BinaryPrimitives.WriteInt64LittleEndian(info, version);
            BinaryPrimitives.WriteInt64LittleEndian(info.AsSpan(16), time.ToFileTimeUtc());
            if (version == 2) BinaryPrimitives.WriteInt32LittleEndian(info.AsSpan(24), path.Length + 1);
            Encoding.Unicode.GetBytes(path, info.AsSpan(version == 1 ? 24 : 28));
            File.WriteAllBytes(Path.Combine(bin, "$I" + name), info);
            string contents = Path.Combine(bin, "$R" + name);
            if (text is not null) File.WriteAllText(contents, text);
            else File.WriteAllText(Path.Combine(Directory.CreateDirectory(contents).FullName, "inside.txt"), "1");
        }
    }

    private sealed class FakeClock : TimeProvider
    {
        private int _reads;

        public DateTimeOffset Now { get; set; } = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

        // Always a little later, so that the order is clear.
        public override DateTimeOffset GetUtcNow() => Now.AddMilliseconds(_reads++);
    }

    private sealed class SynchronousProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
