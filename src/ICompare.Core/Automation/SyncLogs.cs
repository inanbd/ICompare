using System.Globalization;
using ICompare.Core.Settings;

namespace ICompare.Core.Automation;

public enum SyncOutcome
{
    /// <summary>It is not finished, or the computer was turned off meanwhile.</summary>
    Running,

    /// <summary>Everything is as it should be.</summary>
    Done,

    /// <summary>Some files could not be read, copied or deleted. The rest was done.</summary>
    Incomplete,

    /// <summary>Nothing was changed, although it should have been.</summary>
    NotDone,

    /// <summary>The user has stopped it, or only wanted to see what would happen.</summary>
    Stopped,
}

/// <summary>One time that folders were synchronised without a window.</summary>
public sealed record SyncRun
{
    /// <summary>The name of the files that belong to it.</summary>
    public string Id { get; init; } = "";

    /// <summary>The job that it was about.</summary>
    public Guid Job { get; init; }

    /// <summary>The name that the comparison had then.</summary>
    public string Name { get; init; } = "";

    public DateTime StartedUtc { get; init; }

    public DateTime? FinishedUtc { get; init; }

    public SyncOutcome Outcome { get; init; }

    /// <summary>What was done, or why nothing was done, in a sentence.</summary>
    public string Summary { get; init; } = "";

    /// <summary>True if the user should look at it.</summary>
    public bool HasProblem => Outcome is SyncOutcome.Incomplete or SyncOutcome.NotDone;
}

/// <summary>Keeps a text file for every time that folders were synchronised without a window.</summary>
public sealed class SyncLogs(string folder, TimeProvider? clock = null)
{
    /// <summary>How many are kept for each job.</summary>
    public const int Capacity = 100;

    private const string InfoFile = ".json", TextFile = ".log";
    private const int MaxNameLength = 60;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The ones of the current user.</summary>
    public static SyncLogs Default { get; } = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ICompare", "Logs"));

    public string Folder { get; } = Path.GetFullPath(folder);

    /// <summary>Starts a new log.</summary>
    /// <param name="echo">Gets every line too, from any thread but never two at the same time.</param>
    /// <exception cref="IOException">Nothing can be saved.</exception>
    /// <exception cref="UnauthorizedAccessException">Nothing can be saved.</exception>
    internal SyncLog Begin(Guid job, string name, Action<string>? echo = null)
    {
        Directory.CreateDirectory(Folder);
        var now = _clock.GetUtcNow();
        string readable = string.Concat(name.Select(letter => Path.GetInvalidFileNameChars().Contains(letter) || "<>:\"/\\|?*".Contains(letter) ? '_' : letter)).Trim();
        string start = string.Create(CultureInfo.InvariantCulture, $"{TimeZoneInfo.ConvertTime(now, _clock.LocalTimeZone):yyyy-MM-dd HH.mm.ss} {(readable.Length > MaxNameLength ? readable[..MaxNameLength].Trim() : readable)}");
        for (int number = 1; ; number++)
        {
            string id = number == 1 ? start : $"{start} ({number})";
            try
            {
                var file = new FileStream(GetPath(id, TextFile), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                return new SyncLog(this, new SyncRun { Id = id, Job = job, Name = name, StartedUtc = now.UtcDateTime }, file, _clock, echo);
            }
            catch (IOException) when (number < Capacity && File.Exists(GetPath(id, TextFile)))
            {
                // Two in the same second.
            }
        }
    }

    /// <summary>Everything that is remembered, the latest first.</summary>
    public IReadOnlyList<SyncRun> Read()
    {
        try
        {
            if (!Directory.Exists(Folder)) return [];
            return
            [
                .. Directory.EnumerateFiles(Folder, "*" + InfoFile).Select(path => GetFile(Path.GetFileNameWithoutExtension(path)).Read() with { Id = Path.GetFileNameWithoutExtension(path) })
                    .Where(run => run is { StartedUtc.Ticks: > 0, Name: not null, Summary: not null }).OrderByDescending(run => run.StartedUtc)
                    .Select(run => run.Outcome == SyncOutcome.Running && !IsOpen(run) ? run with { Outcome = SyncOutcome.Incomplete, Summary = "It was interrupted before the end." } : run),
            ];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>What was written down. Empty if it is not there any more.</summary>
    public string ReadText(SyncRun run)
    {
        try
        {
            using var reader = new StreamReader(new FileStream(GetPath(run), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            return reader.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    public string GetPath(SyncRun run) => GetPath(run.Id, TextFile);

    /// <summary>True if a job is at work now, in this program or in another one.</summary>
    internal bool IsRunning(Guid job) => Read().Any(run => run.Job == job && run.Outcome == SyncOutcome.Running);

    /// <summary>Forgets a job, or only what is too old.</summary>
    public void Remove(Guid job, int kept = 0)
    {
        foreach (var run in Read().Where(run => run.Job == job && run.Outcome != SyncOutcome.Running).Skip(kept))
        {
            try
            {
                File.Delete(GetPath(run));
                File.Delete(GetPath(run.Id, InfoFile));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // There will be another try.
            }
        }
    }

    internal void Write(SyncRun run) => GetFile(run.Id).Change(_ => run);

    /// <summary>Whoever writes a log keeps it open until the end.</summary>
    private bool IsOpen(SyncRun run)
    {
        try
        {
            File.Open(GetPath(run), FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e is not FileNotFoundException;
        }
    }

    private JsonFile<SyncRun> GetFile(string id) => new(GetPath(id, InfoFile));

    private string GetPath(string id, string extension) => Path.Join(Folder, id + extension);
}

/// <summary>A log that is being written. Can be used by many threads at the same time.</summary>
internal sealed class SyncLog : IDisposable
{
    private readonly SyncLogs _logs;
    private readonly StreamWriter _writer;
    private readonly TimeProvider _clock;
    private readonly Action<string>? _echo;
    private readonly Lock _gate = new();

    public SyncLog(SyncLogs logs, SyncRun run, FileStream file, TimeProvider clock, Action<string>? echo)
    {
        (_logs, Run, _clock, _echo) = (logs, run, clock, echo);

        // Everything is there at once, even if the computer is turned off in the middle.
        _writer = new StreamWriter(file) { AutoFlush = true };
        try
        {
            logs.Write(run);
        }
        catch
        {
            _writer.Dispose();
            throw;
        }
    }

    public SyncRun Run { get; private set; }

    /// <summary>Writes a line without the time.</summary>
    public void WriteLine(string text = "")
    {
        lock (_gate)
        {
            _echo?.Invoke(text);
            try
            {
                _writer.WriteLine(text);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The drive is full. What is done with the files is more important.
            }
        }
    }

    /// <summary>Writes what has just happened.</summary>
    public void Add(string text) => WriteLine($"{_clock.GetLocalNow():T}  {text}");

    public SyncRun Finish(SyncOutcome outcome, string summary)
    {
        WriteLine();
        Add(summary);
        Run = Run with { Outcome = outcome, Summary = summary, FinishedUtc = _clock.GetUtcNow().UtcDateTime };
        try
        {
            _logs.Write(Run);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Then it looks as if it had been interrupted, and the text tells the rest.
        }

        return Run;
    }

    public void Dispose() => _writer.Dispose();
}
