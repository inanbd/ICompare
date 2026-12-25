using ICompare.Core.Automation;
using ICompare.Core.Folders;
using ICompare.Core.Settings;
using ICompare.Core.Tests.Folders;
using static ICompare.Core.CompareSide;

namespace ICompare.Core.Tests.Automation;

public sealed class AutomaticSyncTests : IDisposable
{
    private readonly TestFolders _folders = new();
    private readonly UndoStore _undo;
    private readonly SyncLogs _logs;

    public AutomaticSyncTests()
    {
        _undo = new UndoStore(Path.Combine(_folders.Outside, "undo"));
        _logs = new SyncLogs(Path.Combine(_folders.Outside, "logs"));
    }

    public void Dispose() => _folders.Dispose();

    private SavedComparison Create(SyncMode mode, SavedFolderOptions? options = null, int maxLost = SyncJob.DefaultMaxLost, bool keepsOldVersions = true) =>
        new("Night / backup", new HistoryEntry("Folders", _folders.Left, _folders.Right))
        {
            Folders = options,
            Sync = new SyncJob(Guid.NewGuid(), mode) { MaxLost = maxLost, KeepsOldVersions = keepsOldVersions },
        };

    private async Task<(SyncRun Run, string Log)> RunAsync(SavedComparison saved, bool isPreview = false)
    {
        var echo = new List<string>();
        var run = await new AutomaticSync(_folders, _undo, _logs).RunAsync(saved, isPreview, echo.Add);
        Assert.Equal(run, _logs.Read()[0]);
        string log = _logs.ReadText(run);
        Assert.Equal(log.ReplaceLineEndings("\n").TrimEnd('\n'), string.Join('\n', echo));
        Assert.EndsWith(run.Summary, log.TrimEnd());
        return (run, log.Replace(_folders.Left, "L").Replace(_folders.Right, "R").Replace('\\', '/'));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Makes_one_side_like_the_other_and_can_be_undone(bool hasRecycleBin)
    {
        _folders.HasRecycleBin = hasRecycleBin;
        _folders.Write(Left, "docs/new/letter.txt", "Hello");
        _folders.Write(Left, "docs/changed.txt", "New text", 5);
        _folders.Write(Right, "docs/changed.txt", "Old");
        _folders.WriteBoth("docs/same.txt", "Same");
        _folders.Write(Right, "old/deep/one.txt", "1");
        _folders.Write(Right, "old/two.txt", "2");
        var before = _folders.Read(Right);

        var (run, log) = await RunAsync(Create(SyncMode.MirrorToRight));

        Assert.Equal((SyncOutcome.Done, "2 files copied, 2 files deleted"), (run.Outcome, run.Summary));
        Assert.Equal(_folders.Read(Left), _folders.Read(Right));
        Assert.Contains("What:     Make the right side like the left side", log);
        Assert.Contains("5 files compared, 2 to copy (13 bytes), 2 to delete", log);
        foreach (string line in new[] { "New folder R/docs/new\n", "Copied     R/docs/new/letter.txt (5 bytes)", "Replaced   R/docs/changed.txt (8 bytes)", "Deleted    R/old/deep/one.txt", "Deleted    R/old/two.txt", "Deleted    R/old\n" })
            Assert.Contains(line, log.ReplaceLineEndings("\n"));
        Assert.DoesNotContain("same.txt", log);

        var entry = _undo.FindLast(_folders.Left, _folders.Right)!;
        Assert.Equal("Night / backup: Make the right side like the left side", entry.Title);
        Assert.Empty((await _undo.UndoAsync(entry, _folders)).Problems);
        Assert.Equal(before, _folders.Read(Right));
    }

    [Fact]
    public async Task Does_nothing_if_there_is_nothing_to_do()
    {
        _folders.WriteBoth("same.txt", "Same");
        var (run, _) = await RunAsync(Create(SyncMode.UpdateBoth));
        Assert.Equal((SyncOutcome.Done, "There was nothing to do", false), (run.Outcome, run.Summary, run.HasProblem));
        Assert.Empty(_undo.Read());
    }

    [Fact]
    public async Task Uses_the_options_of_the_comparison()
    {
        _folders.Write(Left, "a.txt", "1");
        _folders.Write(Left, "b.bak", "1");
        _folders.Write(Left, "c.txt", "1");
        _folders.Write(Left, "d.txt", "new"); // The same size and date, so only the contents tell.
        _folders.Write(Right, "d.txt", "old");
        var options = new SavedFolderOptions { Mode = FolderCompareMode.Contents, Filter = "*.txt", Ignored = ["c.txt"] };
        var (run, _) = await RunAsync(Create(SyncMode.MirrorToRight, options));
        Assert.Equal("2 files copied", run.Summary);
        Assert.Equal(["a.txt", "d.txt"], _folders.Read(Right).Keys);
        Assert.Equal("new", _folders.Read(Right)["d.txt"].Text);
    }

    [Fact]
    public async Task A_preview_changes_nothing()
    {
        _folders.Write(Left, "a.txt", "1");
        _folders.Write(Right, "old/b.txt", "1");
        var (run, log) = await RunAsync(Create(SyncMode.MirrorToRight), isPreview: true);
        Assert.Equal((SyncOutcome.Stopped, false), (run.Outcome, run.HasProblem));
        Assert.Contains("Would copy    R/a.txt", log);
        Assert.Contains("Would delete  R/old/b.txt", log);
        Assert.Equal(["old", "old/b.txt"], _folders.Read(Right).Keys);
    }

    [Fact]
    public async Task Stops_if_too_many_files_would_be_lost()
    {
        _folders.Write(Left, "kept.txt", "1");
        for (int i = 0; i < 3; i++) _folders.Write(Right, $"old/{i}.txt", "1");
        _folders.Write(Left, "changed.txt", "old");
        _folders.Write(Right, "changed.txt", "newer", 60);
        var before = _folders.Read(Right);

        var (run, _) = await RunAsync(Create(SyncMode.MirrorToRight, maxLost: 3));
        Assert.Equal((SyncOutcome.NotDone, true), (run.Outcome, run.HasProblem));
        Assert.StartsWith("Nothing was done, because 4 files would have been deleted or replaced by older ones. The limit is 3.", run.Summary);
        Assert.Equal(before, _folders.Read(Right));
        Assert.Empty(_undo.Read());

        (run, _) = await RunAsync(Create(SyncMode.MirrorToRight, maxLost: 4));
        Assert.Equal((SyncOutcome.Done, "2 files copied, 3 files deleted"), (run.Outcome, run.Summary));
    }

    [Fact]
    public async Task Stops_if_the_other_side_is_empty_or_missing()
    {
        _folders.Write(Right, "a.txt", "1");
        Directory.CreateDirectory(Path.Combine(_folders.Left, "empty"));
        var (run, _) = await RunAsync(Create(SyncMode.MirrorToRight));
        Assert.Equal(SyncOutcome.NotDone, run.Outcome);
        Assert.StartsWith("Nothing was done, because there are no files on the left side.", run.Summary);

        Directory.Delete(_folders.Left, true);
        (run, _) = await RunAsync(Create(SyncMode.MirrorToRight));
        Assert.Equal(SyncOutcome.NotDone, run.Outcome);
        Assert.Contains("does not exist", run.Summary);
        Assert.Equal(["a.txt"], _folders.Read(Right).Keys);
        Directory.CreateDirectory(_folders.Left);
    }

    [Fact]
    public async Task Stops_if_a_folder_is_inside_the_other_one()
    {
        _folders.Write(Left, "a.txt", "1");
        var saved = Create(SyncMode.UpdateRight);
        var (run, _) = await RunAsync(saved with { Comparison = saved.Comparison with { Right = _folders.Left } });
        Assert.Contains("inside the other one", run.Summary);
    }

    [Fact]
    public async Task Tells_what_could_not_be_done()
    {
        _folders.Write(Left, "a.txt", "1");
        _folders.Locked.Add(_folders.Write(Right, "locked.txt", "1"));
        _folders.Write(Right, "gone.txt", "1");
        var (run, log) = await RunAsync(Create(SyncMode.MirrorToRight));
        Assert.Equal((SyncOutcome.Incomplete, "1 file copied, 1 file deleted, 1 problem", true), (run.Outcome, run.Summary, run.HasProblem));
        Assert.Contains("Problem    R/locked.txt: The item could not be moved to the Recycle Bin.", log);
        Assert.DoesNotContain("Deleted    R/locked.txt", log);
    }

    [Fact]
    public async Task Tells_what_was_left_out()
    {
        _folders.Write(Left, "a.txt", "one");
        _folders.Write(Right, "a.txt", "other");
        var (run, log) = await RunAsync(Create(SyncMode.UpdateBoth));
        Assert.Equal((SyncOutcome.Done, "There was nothing to do, 1 item left out"), (run.Outcome, run.Summary));
        Assert.Contains("Left out   L/a.txt: Both files have the same date", log);
    }

    [Fact]
    public async Task Does_not_keep_old_versions_if_nobody_wants_them()
    {
        _folders.Write(Left, "a.txt", "one", 5);
        _folders.Write(Right, "a.txt", "other");
        await RunAsync(Create(SyncMode.UpdateRight, keepsOldVersions: false));
        Assert.Equal("one", _folders.Read(Right)["a.txt"].Text);
        Assert.Empty(_undo.Read());
    }

    [Fact]
    public async Task Never_runs_twice_at_the_same_time()
    {
        _folders.Write(Left, "a.txt", "1");
        var saved = Create(SyncMode.UpdateRight);
        using (_logs.Begin(saved.Sync!.Id, saved.Name))
        {
            var run = await new AutomaticSync(_folders, _undo, _logs).RunAsync(saved);
            Assert.Equal((SyncOutcome.NotDone, "Nothing was done, because the last run is not finished yet."), (run.Outcome, run.Summary));
        }

        Assert.Empty(_folders.Read(Right));

        // The other one never came to its end.
        Assert.Equal((SyncOutcome.Incomplete, "It was interrupted before the end."), (_logs.Read()[1].Outcome, _logs.Read()[1].Summary));
        Assert.Equal("1 file copied", (await RunAsync(saved)).Run.Summary);
    }

    [Fact]
    public async Task Keeps_only_the_latest_logs_of_each_job()
    {
        var (one, other) = (Guid.NewGuid(), Guid.NewGuid());
        using (var log = _logs.Begin(other, "Other")) log.Finish(SyncOutcome.Done, "Fine");
        for (int i = 0; i < 5; i++)
        {
            using var log = _logs.Begin(one, "A:B*C");
            log.Finish(SyncOutcome.Done, $"{i}");
            await Task.Delay(2);
        }

        _logs.Remove(one, 2);
        Assert.Equal(["4", "3", "Fine"], _logs.Read().Select(run => run.Summary));
        Assert.All(_logs.Read(), run => Assert.True(File.Exists(_logs.GetPath(run))));
        Assert.Equal(6, Directory.GetFiles(_logs.Folder).Length);
        Assert.Contains("A_B_C", _logs.GetPath(_logs.Read()[0]));
        _logs.Remove(one);
        Assert.Single(_logs.Read());
        Assert.Empty(new SyncLogs(Path.Combine(_folders.Outside, "none")).Read());
    }

    [Fact]
    public void Belongs_to_a_saved_comparison()
    {
        var saved = new SavedComparisons(Path.Combine(_folders.Outside, "saved.json"));
        var comparison = Create(SyncMode.MirrorToLeft) with { Sync = null };
        saved.Save(comparison);
        Assert.Null(saved.Find("night / BACKUP")!.Sync);
        var job = new SyncJob(Guid.NewGuid(), SyncMode.MirrorToLeft) { MaxLost = 7, Schedule = new SyncSchedule { Time = new TimeOnly(22, 30), Days = SyncDays.Monday | SyncDays.Friday } };
        saved.SetSync("Night / backup", job);
        Assert.Equal(job, saved.Find("Night / backup")!.Sync);
        Assert.Equal("Night / backup", saved.Find(job.Id.ToString())!.Name);
        Assert.Null(saved.Find("other"));
        Assert.Contains("\"days\": \"monday, friday\"", File.ReadAllText(Path.Combine(_folders.Outside, "saved.json")));

        // New options for the same folders change nothing about when they are synchronised.
        saved.Save(comparison with { Folders = new SavedFolderOptions { Filter = "*.txt" } });
        Assert.Equal((job, "*.txt"), (saved.Find(job.Id.ToString())!.Sync, saved.Find(job.Id.ToString())!.Folders!.Filter));
        Assert.True(saved.Find("Night / backup")!.IsSame(comparison with { Folders = new SavedFolderOptions { Filter = "*.txt" } }));
        saved.Rename("Night / backup", "Day");
        Assert.Equal(job, saved.Find("Day")!.Sync);

        // But other folders with the same name must not be touched.
        saved.Save(comparison with { Name = "Day", Comparison = comparison.Comparison with { Right = _folders.Outside } });
        Assert.Null(saved.Find("Day")!.Sync);
    }
}
