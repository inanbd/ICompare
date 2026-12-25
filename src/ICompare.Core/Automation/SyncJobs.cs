using ICompare.Core.Integration;
using ICompare.Core.Settings;

namespace ICompare.Core.Automation;

/// <summary>Starts jobs at the right time, even if no window is open.</summary>
public interface ISyncTasks
{
    /// <summary>What is started, with its full path.</summary>
    string Program { get; }

    /// <summary>Takes over the schedule of a comparison that has one, in the place of the one that it had before.</summary>
    /// <exception cref="IOException">Windows does not want to.</exception>
    /// <exception cref="UnauthorizedAccessException">Windows does not want to.</exception>
    void Set(SavedComparison saved);

    /// <summary>Forgets a job. It does not matter if it is not known.</summary>
    /// <exception cref="IOException">Windows does not want to.</exception>
    /// <exception cref="UnauthorizedAccessException">Windows does not want to.</exception>
    void Remove(Guid job);

    /// <summary>True if a job will be started at the right time, by a program that is still there.</summary>
    bool IsReady(Guid job);

    /// <summary>Starts a job now, in the same way as at the right time, and waits until it is finished.</summary>
    /// <exception cref="IOException">It could not be started.</exception>
    Task RunAsync(Guid job);
}

/// <summary>Changes saved comparisons, so that what Windows starts always fits to them.</summary>
public sealed class SyncJobs(SavedComparisons saved, ISyncTasks tasks, SyncLogs logs)
{
    public SyncLogs Logs => logs;

    /// <summary>How to start the job of a comparison from a script.</summary>
    public string GetCommandLine(string name) => $"\"{tasks.Program}\" {StartRequest.SyncOption} \"{name.Replace("\"", "\\\"")}\"";

    public IReadOnlyList<SavedComparison> Read() => saved.Read();

    /// <summary>Keeps a comparison, see <see cref="SavedComparisons.Save"/>. A job of its own comes with it.</summary>
    /// <exception cref="IOException">Something cannot be saved.</exception>
    /// <exception cref="UnauthorizedAccessException">Something cannot be saved.</exception>
    public void Save(SavedComparison comparison)
    {
        var old = saved.Find(comparison.Name)?.Sync;
        if (comparison.Sync is not null) SetTask(comparison, comparison.Sync);
        saved.Save(comparison);
        if (old is not null && saved.Find(comparison.Name)?.Sync?.Id != old.Id) Forget(old);
    }

    /// <summary>Changes how a comparison is synchronised.</summary>
    /// <param name="job">Null to do that no longer.</param>
    /// <exception cref="IOException">Something cannot be saved.</exception>
    /// <exception cref="UnauthorizedAccessException">Something cannot be saved.</exception>
    public void SetJob(SavedComparison comparison, SyncJob? job)
    {
        if (job is not null) SetTask(comparison, job);
        saved.SetSync(comparison.Name, job);
        if (comparison.Sync is { } old && old.Id != job?.Id) Forget(old);
    }

    /// <exception cref="IOException">Something cannot be saved.</exception>
    /// <exception cref="UnauthorizedAccessException">Something cannot be saved.</exception>
    public void Rename(string name, string newName)
    {
        saved.Rename(name, newName);

        // The list of Windows shows the name.
        if (saved.Find(newName) is { Sync: { } job } renamed) SetTask(renamed, job);
    }

    /// <exception cref="IOException">Something cannot be saved.</exception>
    /// <exception cref="UnauthorizedAccessException">Something cannot be saved.</exception>
    public void Remove(string name)
    {
        var job = saved.Find(name)?.Sync;
        saved.Remove(name);
        if (job is not null) Forget(job);
    }

    /// <summary>Starts a job now, and waits until it is finished.</summary>
    /// <exception cref="IOException">It could not be started.</exception>
    public Task RunAsync(SyncJob job) => tasks.RunAsync(job.Id);

    /// <summary>Puts tasks right, for example after this program was moved to another folder.</summary>
    public void Repair()
    {
        foreach (var comparison in saved.Read().Where(comparison => comparison.Sync?.Schedule is not null))
        {
            try
            {
                if (!tasks.IsReady(comparison.Sync!.Id)) tasks.Set(comparison);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // There will be another try.
            }
        }
    }

    private void SetTask(SavedComparison comparison, SyncJob job)
    {
        if (job.Schedule is null) tasks.Remove(job.Id);
        else tasks.Set(comparison with { Sync = job });
    }

    private void Forget(SyncJob job)
    {
        tasks.Remove(job.Id);
        logs.Remove(job.Id);
    }
}
