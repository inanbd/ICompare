using ICompare.Core.Automation;
using ICompare.Core.Folders;
using ICompare.Core.Settings;

namespace ICompare.Core.Tests.Automation;

public sealed class SyncJobsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-jobs").FullName;
    private readonly FakeTasks _tasks = new();
    private readonly SavedComparisons _saved;
    private readonly SyncJobs _jobs;

    public SyncJobsTests()
    {
        _saved = new SavedComparisons(Path.Combine(_folder, "saved.json"));
        _jobs = new SyncJobs(_saved, _tasks, new SyncLogs(Path.Combine(_folder, "logs")));
    }

    public void Dispose() => Directory.Delete(_folder, true);

    private static SavedComparison Create(string name, string right = "/b", SyncSchedule? schedule = null) =>
        new(name, new HistoryEntry("Folders", "/a", right)) { Sync = schedule is null ? null : new SyncJob(Guid.NewGuid(), SyncMode.UpdateRight) { Schedule = schedule } };

    [Fact]
    public void Windows_knows_every_change()
    {
        var saved = Create("Photos", schedule: new SyncSchedule());
        _jobs.Save(saved);
        Assert.Equal(["Photos"], _tasks.Names);

        _jobs.Rename("Photos", "Pictures");
        Assert.Equal(["Pictures"], _tasks.Names);

        // Other options, but the same folders.
        _jobs.Save(Create("Pictures") with { ShowsOnlyDifferences = true });
        Assert.Equal(["Pictures"], _tasks.Names);
        Assert.Equal(saved.Sync, _jobs.Read().Single().Sync);

        // Only with a click from now on.
        _jobs.SetJob(_jobs.Read().Single(), saved.Sync! with { Schedule = null });
        Assert.Empty(_tasks.Names);
        _jobs.SetJob(_jobs.Read().Single(), saved.Sync);
        Assert.Equal(["Pictures"], _tasks.Names);

        _jobs.Remove("Pictures");
        Assert.Empty(_tasks.Names);
        Assert.Empty(_jobs.Read());
    }

    [Fact]
    public void Other_folders_with_the_same_name_are_left_alone()
    {
        _jobs.Save(Create("Photos", schedule: new SyncSchedule()));
        _jobs.Save(Create("Photos", "/other"));
        Assert.Null(_jobs.Read().Single().Sync);
        Assert.Empty(_tasks.Names);
    }

    [Fact]
    public void Nothing_is_saved_if_Windows_refuses()
    {
        _tasks.IsBroken = true;
        Assert.Throws<IOException>(() => _jobs.Save(Create("Photos", schedule: new SyncSchedule())));
        Assert.Empty(_jobs.Read());
    }

    [Fact]
    public void Scripts_can_start_a_job() => Assert.Equal("""
        "C:\Tools\ICompare.exe" --sync "My \"best\" photos"
        """, _jobs.GetCommandLine("My \"best\" photos"));

    [Fact]
    public void Tasks_that_are_gone_come_back()
    {
        _jobs.Save(Create("Photos", schedule: new SyncSchedule()));
        _jobs.Save(Create("Music"));
        _tasks.Clear();
        _jobs.Repair();
        Assert.Equal(["Photos"], _tasks.Names);
        _tasks.IsBroken = true;
        _jobs.Repair();
    }

    private sealed class FakeTasks : ISyncTasks
    {
        private readonly Dictionary<Guid, string> _names = [];

        public string Program => @"C:\Tools\ICompare.exe";

        public bool IsBroken { get; set; }

        public IEnumerable<string> Names => _names.Values;

        public void Clear() => _names.Clear();

        public void Set(SavedComparison saved)
        {
            if (IsBroken) throw new IOException("No.");
            _names[saved.Sync!.Id] = saved.Name;
        }

        public void Remove(Guid job) => _names.Remove(job);

        public bool IsReady(Guid job) => !IsBroken && _names.ContainsKey(job);

        public Task RunAsync(Guid job) => Task.CompletedTask;
    }
}
