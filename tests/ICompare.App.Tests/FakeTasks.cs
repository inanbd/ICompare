using System.IO;
using ICompare.Core.Automation;
using ICompare.Core.Settings;

namespace ICompare.App.Tests;

/// <summary>Remembers what Windows should start, and starts nothing by itself.</summary>
internal sealed class FakeTasks : ISyncTasks
{
    public string Program => @"C:\Tools\ICompare.exe";

    public Dictionary<Guid, SavedComparison> All { get; } = [];

    /// <summary>What Windows says if it does not want to.</summary>
    public string? Error { get; set; }

    /// <summary>What happens when the user starts a job.</summary>
    public Func<Guid, Task> Run { get; set; } = _ => Task.CompletedTask;

    public void Set(SavedComparison saved)
    {
        if (Error is not null) throw new IOException(Error);
        All[saved.Sync!.Id] = saved;
    }

    public void Remove(Guid job) => All.Remove(job);

    public bool IsReady(Guid job) => All.ContainsKey(job);

    public Task RunAsync(Guid job) => Run(job);
}
