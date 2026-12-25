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

    /// <summary>True if it was undone, at least a part of it, and that can be done again.</summary>
    public bool CanRedo { get; init; }

    /// <summary>True if a part of it could not be done again or was not tried.</summary>
    public bool IsPartlyRedone { get; init; }

    /// <summary>When it was undone or done again, or null if that never happened.</summary>
    public DateTime? ChangedUtc { get; init; }

    [JsonIgnore]
    internal DateTime LastUtc => ChangedUtc ?? TimeUtc;
}

/// <summary>One thing that an action did, for a list.</summary>
/// <param name="HadOldVersion">True if a file was there before.</param>
/// <param name="IsGone">True if there is nothing at this path afterwards.</param>
/// <param name="Origin">The old path of something that was moved or renamed.</param>
public sealed record UndoLine(UndoKind Kind, string Path, bool HadOldVersion, bool IsGone, string? Origin);

/// <param name="Done">How many things are as they were before.</param>
/// <param name="Paths">Where something may be different now.</param>
public sealed record UndoResult(int Done, IReadOnlyList<PlanProblem> Problems, bool WasCancelled, IReadOnlyList<string> Paths);

/// <summary>The space that old versions need if a plan is carried out.</summary>
/// <param name="Kept">The size of all of them, in bytes.</param>
/// <param name="Copied">How much of that has to be copied to this computer first, because it is on another drive or server.</param>
public readonly record struct UndoSpace(long Kept, long Copied, bool IsEnough);

/// <summary>
/// Remembers what the user did in folders, together with old versions of files. Every action has a folder with
/// "action.json", "steps.jsonl" with one line for everything that was done, and "files" with the old versions. Once
/// something was undone, "redo.jsonl" has the steps that take that back.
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

    /// <summary>Windows gets into trouble if a drive is completely full, so this much is left free, in bytes.</summary>
    private const long Reserve = 512 * 1024 * 1024;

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
    public UndoEntry? FindLast(string left, string right) => Find(left, right).Where(entry => entry is { IsUndone: false, IsPartlyUndone: false }).MaxBy(entry => entry.LastUtc);

    /// <summary>The action in a pair of folders that was undone last, or null if something new was done after that.</summary>
    public UndoEntry? FindRedo(string left, string right)
    {
        var entries = Find(left, right).ToList();
        var last = entries.Where(entry => entry is { CanRedo: true, IsPartlyRedone: false }).MaxBy(entry => entry.LastUtc);
        return last is null || entries.Any(entry => entry.TimeUtc > last.LastUtc) ? null : last;
    }

    private IEnumerable<UndoEntry> Find(string left, string right) => Read().Where(entry =>
        (AnyPath.AreEqual(entry.Left, left) && AnyPath.AreEqual(entry.Right, right)) || (AnyPath.AreEqual(entry.Left, right) && AnyPath.AreEqual(entry.Right, left)));

    /// <summary>What an action did, whether or not it has been undone.</summary>
    public IReadOnlyList<UndoLine> ReadLines(UndoEntry entry)
    {
        try
        {
            using var file = OpenSteps(entry, FileAccess.Read, FileShare.ReadWrite);
            IEnumerable<UndoStep> steps = UndoRunner.Combine(ReadSteps(file));
            if (File.Exists(GetRedoPath(entry)))
            {
                using var undone = new FileStream(GetRedoPath(entry), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                steps = steps.Concat(ReadSteps(undone).Select(step => step.Invert()));
            }

            return [.. steps.Select(step => new UndoLine(step.Kind, step.Path, step is { Kind: UndoKind.File, Before: not null }, IsGone(step), step.Origin))];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool IsGone(UndoStep step) => step.Kind == UndoKind.File ? step.After is null : step.Kind is UndoKind.DeletedFolder or UndoKind.Recycled or UndoKind.Lost;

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

    /// <summary>Finds out if there is room for the old versions of everything that a plan replaces or deletes.</summary>
    /// <param name="hasRecycleBin">Tells whether deleted files on a side go to the Recycle Bin, and not here.</param>
    public UndoSpace GetSpace(FolderPlan plan, Func<CompareSide, bool> hasRecycleBin)
    {
        long kept = 0, copied = 0;
        foreach (var side in plan.Actions.GroupBy(action => action.Target))
        {
            long size = plan.GetLostSize(side.Key, hasRecycleBin(side.Key));
            kept += size;
            if (!CanTakeFrom(side.First().Item.GetPath(side.Key))) copied += size;
        }

        return new UndoSpace(kept, copied, copied == 0 || copied + Reserve <= GetFreeSpace());
    }

    /// <summary>True if old versions of files in a folder only have to be moved, which needs no time and no space.</summary>
    public bool CanTakeFrom(string path) => !AlwaysCopies && !ServerPath.Is(path) && IsSameDrive(path, Folder);

    /// <summary>Forgets actions that are too old.</summary>
    public void RemoveOld()
    {
        var oldest = _clock.GetUtcNow().UtcDateTime - Duration;
        foreach (var entry in Read().Where(entry => entry.LastUtc < oldest)) Remove(entry);
    }

    /// <summary>Forgets all actions, apart from those that are running now.</summary>
    public void Clear()
    {
        foreach (var entry in Read()) Remove(entry);
    }

    /// <summary>Puts everything back that an action has changed. Files that were changed again since then are left alone and reported.</summary>
    /// <exception cref="IOException">A drive or server is not there, or the action is being undone in another window. Nothing was changed.</exception>
    public Task<UndoResult> UndoAsync(UndoEntry entry, IRecycleBin recycleBin, IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => Run(entry, false, recycleBin, progress, cancellationToken), CancellationToken.None);

    /// <summary>Does again what was undone, with the same care. Afterwards it can be undone like the first time.</summary>
    /// <exception cref="IOException">A drive or server is not there, or the action is being used in another window. Nothing was changed.</exception>
    public Task<UndoResult> RedoAsync(UndoEntry entry, IRecycleBin recycleBin, IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => Run(entry, true, recycleBin, progress, cancellationToken), CancellationToken.None);

    private UndoResult Run(UndoEntry entry, bool isRedo, IRecycleBin recycleBin, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        // Only one window can do this at a time.
        using var file = OpenSteps(entry, FileAccess.ReadWrite, FileShare.None);
        using var undone = OpenRedo(entry, isRedo);
        if (GetFile(entry.Id).Read() is { TimeUtc.Ticks: > 0 } latest) entry = latest with { Id = entry.Id };

        // Every step goes from one of the files to the other.
        var (from, to) = isRedo ? (undone!, file) : (file, undone);
        var steps = UndoRunner.Combine(ReadSteps(from));
        ThrowIfMissing(entry, steps, isRedo ? "done" : "undone", cancellationToken);
        UndoResult result;
        IReadOnlyList<UndoStep> remaining;
        string? problem;
        using (var record = to is null ? null : new UndoRecorder(this, entry, to))
        {
            // Undoing is more important than doing it again later. Nobody should be stuck because there is no space.
            var runner = new UndoRunner(steps, this, entry, recycleBin, record, isRedo, progress, cancellationToken);
            result = runner.Run();
            remaining = runner.Remaining;
            problem = record is null ? "" : record.Problem;
        }

        bool isRecorded = problem is null;
        if (isRedo && !isRecorded) result = result with { Problems = [.. result.Problems, new PlanProblem("", problem!)] };
        if (!isRedo && !isRecorded) undone?.SetLength(0);

        // If there is no way back, the list can still show what the action did.
        if (isRecorded || isRedo || remaining.Count > 0) Write(from, remaining);
        var now = _clock.GetUtcNow().UtcDateTime;
        entry = isRedo
            ? entry with { IsUndone = ReadSteps(file).Count == 0, IsPartlyUndone = false, CanRedo = remaining.Count > 0, IsPartlyRedone = remaining.Count > 0, ChangedUtc = now }
            : entry with { IsUndone = remaining.Count == 0, IsPartlyUndone = remaining.Count > 0, CanRedo = undone?.Length > 0, IsPartlyRedone = false, ChangedUtc = now };
        Write(entry);
        RemoveUnused(entry, remaining.Concat(to is null ? [] : ReadSteps(to)));
        return result;
    }

    private static void Write(FileStream file, IReadOnlyList<UndoStep> steps)
    {
        file.SetLength(0);
        using var writer = new StreamWriter(file, leaveOpen: true);
        foreach (var step in steps) writer.WriteLine(JsonSerializer.Serialize(step, LineOptions));
    }

    /// <summary>Deletes old versions that no step needs any more.</summary>
    private void RemoveUnused(UndoEntry entry, IEnumerable<UndoStep> steps)
    {
        string folder = GetFilesFolder(entry);
        if (!Directory.Exists(folder)) return;
        var used = steps.Select(step => step.Kept).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string kept in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { AttributesToSkip = 0 }))
        {
            if (!used.Contains(Path.GetFileName(kept))) DiskFolder.TryDelete(kept);
        }
    }

    /// <summary>Opens the file with what has been undone.</summary>
    /// <returns>Null if nothing can be written there, for example because the drive is full.</returns>
    private FileStream? OpenRedo(UndoEntry entry, bool isNeeded)
    {
        try
        {
            return new FileStream(GetRedoPath(entry), isNeeded ? FileMode.Open : FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return isNeeded ? throw new IOException("This cannot be done again, because it is not known any more what it was.", e) : null;
        }
    }

    internal static bool IsSameDrive(string path, string other) => string.Equals(Path.GetPathRoot(path), Path.GetPathRoot(other), StringComparison.OrdinalIgnoreCase);

    internal string GetStepsPath(UndoEntry entry) => Path.Join(Folder, entry.Id, "steps.jsonl");

    private string GetRedoPath(UndoEntry entry) => Path.Join(Folder, entry.Id, "redo.jsonl");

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
        file.Position = 0;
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
    private static void ThrowIfMissing(UndoEntry entry, IReadOnlyCollection<UndoStep> steps, string what, CancellationToken cancellationToken)
    {
        foreach (string? root in new[] { entry.Left, entry.Right, entry.Folder })
        {
            if (string.IsNullOrEmpty(root) || !steps.Any(step => IsInside(step.Path, root) || IsInside(step.Origin, root) || IsInside(step.Source?.Path, root))) continue;
            AnyPath.ConnectTo(root, cancellationToken);
            if (!AnyPath.IsFolder(root, cancellationToken)) throw new DirectoryNotFoundException($"The folder '{root}' is not there at the moment, so nothing was {what}.");
        }

        static bool IsInside(string? path, string root) => path is not null && path.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }
}
