using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ICompare.Core.Servers;
using ICompare.Core.Settings;

namespace ICompare.Core.Folders;

/// <summary>Something that the user did with files, and that can be undone for a while.</summary>
public sealed record UndoEntry
{
    /// <summary>The name of the folder that belongs to it.</summary>
    [JsonIgnore]
    public string Id { get; init; } = "";

    public DateTime TimeUtc { get; init; }

    /// <summary>What the user did, for example "Copy to the right".</summary>
    public string Title { get; init; } = "";

    /// <summary>The two folders that were compared.</summary>
    public string Left { get; init; } = "";

    public string Right { get; init; } = "";

    /// <summary>Another folder that files went to, or null.</summary>
    public string? Folder { get; init; }

    /// <summary>How many files were changed. Zero if the program ended before it knew.</summary>
    public int Files { get; init; }

    public int Folders { get; init; }

    public bool IsUndone { get; init; }

    /// <summary>True if a part of it could not be undone or was not tried.</summary>
    public bool IsPartlyUndone { get; init; }
}

/// <summary>One thing that an action did, for a list.</summary>
/// <param name="HadOldVersion">True if a file was there before.</param>
/// <param name="Origin">The old path of something that was moved or renamed.</param>
public sealed record UndoLine(UndoKind Kind, string Path, bool HadOldVersion, bool IsGone, string? Origin);

/// <param name="Done">How many things are as they were before.</param>
/// <param name="Paths">Where something may be different now.</param>
public sealed record UndoResult(int Done, IReadOnlyList<PlanProblem> Problems, bool WasCancelled, IReadOnlyList<string> Paths);

/// <summary>
/// Remembers what the user did in folders, together with old versions of files. Every action has a folder with
/// "action.json", "steps.jsonl" with one line for everything that was done, and "files" with the old versions.
/// </summary>
public sealed class UndoStore(string folder, TimeProvider? clock = null)
{
    /// <summary>How long actions can be undone.</summary>
    public static readonly TimeSpan Duration = TimeSpan.FromDays(7);

    /// <summary>One step in one line, without what is not there.</summary>
    internal static readonly JsonSerializerOptions LineOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The one of the current user. It is on this computer only, because the files can be large.</summary>
    public static UndoStore Default { get; } = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ICompare", "Undo"));

    public string Folder { get; } = Path.GetFullPath(folder);

    /// <summary>True to treat all files as if they were on another drive.</summary>
    internal bool AlwaysCopies { get; init; }

    /// <summary>Starts to record an action.</summary>
    /// <param name="otherFolder">Where files go if it is not one of the two sides.</param>
    /// <exception cref="IOException">Nothing can be saved.</exception>
    /// <exception cref="UnauthorizedAccessException">Nothing can be saved.</exception>
    public UndoRecorder Begin(string title, string left, string right, string? otherFolder = null)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        string id = string.Create(CultureInfo.InvariantCulture, $"{now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        return new UndoRecorder(this, new UndoEntry { Id = id, TimeUtc = now, Title = title, Left = left, Right = right, Folder = otherFolder });
    }

    /// <summary>All actions that are remembered, the latest first.</summary>
    public IReadOnlyList<UndoEntry> Read()
    {
        try
        {
            if (!Directory.Exists(Folder)) return [];
            return
            [
                .. Directory.EnumerateDirectories(Folder).Select(path => GetFile(Path.GetFileName(path)).Read() with { Id = Path.GetFileName(path) })
                    .Where(entry => entry is { TimeUtc.Ticks: > 0, Title: not null, Left: not null, Right: not null }).OrderByDescending(entry => entry.TimeUtc),
            ];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>The latest action in a pair of folders that has not been undone or tried yet.</summary>
    public UndoEntry? FindLast(string left, string right) => Read().FirstOrDefault(entry => entry is { IsUndone: false, IsPartlyUndone: false }
        && ((AnyPath.AreEqual(entry.Left, left) && AnyPath.AreEqual(entry.Right, right)) || (AnyPath.AreEqual(entry.Left, right) && AnyPath.AreEqual(entry.Right, left))));

    /// <summary>What an action did, or what is left of it if a part has been undone.</summary>
    public IReadOnlyList<UndoLine> ReadLines(UndoEntry entry)
    {
        try
        {
            using var file = OpenSteps(entry, FileAccess.Read, FileShare.ReadWrite);
            return [.. UndoRunner.Combine(ReadSteps(file)).Select(step => new UndoLine(step.Kind, step.Path, step.Before is not null, step.After is null, step.Origin))];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>How much space all old versions take, in bytes.</summary>
    public long GetSize()
    {
        try
        {
            return Directory.Exists(Folder) ? new DirectoryInfo(Folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).Sum(file => file.Length) : 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0; // Something was removed at the same time.
        }
    }

    /// <summary>How much space there is for old versions, in bytes.</summary>
    public long GetFreeSpace()
    {
        try
        {
            return new DriveInfo(Path.GetPathRoot(Folder)!).AvailableFreeSpace;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return long.MaxValue; // Then copying will tell.
        }
    }

    /// <summary>True if old versions of files in a folder only have to be moved, which needs no time and no space.</summary>
    public bool CanTakeFrom(string path) => !AlwaysCopies && !ServerPath.Is(path) && IsSameDrive(path, Folder);

    /// <summary>Forgets actions that are too old.</summary>
    public void RemoveOld()
    {
        var oldest = _clock.GetUtcNow().UtcDateTime - Duration;
        foreach (var entry in Read().Where(entry => entry.TimeUtc < oldest)) Remove(entry);
    }

    /// <summary>Forgets all actions, apart from those that are running now.</summary>
    public void Clear()
    {
        foreach (var entry in Read()) Remove(entry);
    }

    /// <summary>Puts everything back that an action has changed. Files that were changed again since then are left alone and reported.</summary>
    /// <exception cref="IOException">A drive or server is not there, or the action is being undone in another window. Nothing was changed.</exception>
    public Task<UndoResult> UndoAsync(UndoEntry entry, IRecycleBin recycleBin, IProgress<double>? progress = null, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        // Only one window can do this at a time.
        using var file = OpenSteps(entry, FileAccess.ReadWrite, FileShare.None);
        var steps = UndoRunner.Combine(ReadSteps(file));
        ThrowIfMissing(entry, steps, cancellationToken);
        var runner = new UndoRunner(steps, this, entry, recycleBin, progress, cancellationToken);
        var result = runner.Run();
        if (runner.Remaining.Count == 0)
        {
            Write(entry with { IsUndone = true, IsPartlyUndone = false });
            foreach (string kept in Directory.EnumerateFiles(GetFilesFolder(entry))) DiskFolder.TryDelete(kept);
            return result;
        }

        Write(entry with { IsPartlyUndone = true });
        file.SetLength(0);
        using var writer = new StreamWriter(file);
        foreach (var step in runner.Remaining) writer.WriteLine(JsonSerializer.Serialize(step, LineOptions));
        return result;
    }, CancellationToken.None);

    internal static bool IsSameDrive(string path, string other) => string.Equals(Path.GetPathRoot(path), Path.GetPathRoot(other), StringComparison.OrdinalIgnoreCase);

    internal string GetStepsPath(UndoEntry entry) => Path.Join(Folder, entry.Id, "steps.jsonl");

    internal string GetFilesFolder(UndoEntry entry) => Path.Join(Folder, entry.Id, "files");

    internal void Write(UndoEntry entry) => GetFile(entry.Id).Change(_ => entry);

    /// <summary>Forgets an action, unless it is being recorded or undone.</summary>
    internal void Remove(UndoEntry entry)
    {
        try
        {
            string path = GetStepsPath(entry);
            if (File.Exists(path)) File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();
            var root = new DirectoryInfo(Path.Join(Folder, entry.Id));
            foreach (var file in root.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
            {
                if (file.IsReadOnly) file.IsReadOnly = false;
            }

            root.Delete(recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // There will be another try.
        }
    }

    private JsonFile<UndoEntry> GetFile(string id) => new(Path.Join(Folder, id, "action.json"));

    private FileStream OpenSteps(UndoEntry entry, FileAccess access, FileShare share)
    {
        try
        {
            return new FileStream(GetStepsPath(entry), FileMode.Open, access, share);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new IOException("This cannot be undone any more, because the old versions have been removed.", e);
        }
    }

    private static List<UndoStep> ReadSteps(FileStream file)
    {
        var steps = new List<UndoStep>();
        using var reader = new StreamReader(file, leaveOpen: true);
        while (reader.ReadLine() is { } line)
        {
            try
            {
                if (JsonSerializer.Deserialize<UndoStep>(line, LineOptions) is { Path: not null } step) steps.Add(step);
            }
            catch (JsonException)
            {
                // The computer can have stopped in the middle of the last line.
            }
        }

        return steps;
    }

    /// <summary>If a drive is not connected, it would look as if somebody had deleted everything.</summary>
    private static void ThrowIfMissing(UndoEntry entry, IReadOnlyCollection<UndoStep> steps, CancellationToken cancellationToken)
    {
        foreach (string? root in new[] { entry.Left, entry.Right, entry.Folder })
        {
            if (string.IsNullOrEmpty(root) || !steps.Any(step => IsInside(step.Path, root) || IsInside(step.Origin, root))) continue;
            AnyPath.ConnectTo(root, cancellationToken);
            if (!AnyPath.IsFolder(root, cancellationToken)) throw new DirectoryNotFoundException($"The folder '{root}' is not there at the moment, so nothing was undone.");
        }

        static bool IsInside(string? path, string root) => path is not null && path.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }
}
