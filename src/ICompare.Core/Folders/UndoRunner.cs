using System.Collections.Concurrent;
using ICompare.Core.Servers;

namespace ICompare.Core.Folders;

/// <summary>
/// Takes back what an action did, the last things first. Every file is checked right before it is touched: if it is not as
/// the action left it, somebody has worked with it since then, and it is left alone.
/// </summary>
internal sealed class UndoRunner(
    IReadOnlyCollection<UndoStep> steps, UndoStore store, UndoEntry entry, IRecycleBin recycleBin, IProgress<double>? progress, CancellationToken cancellationToken)
{
    private const string FolderWasKept = "The folder was kept, because there are other items in it now.";
    private const int Threads = 8;

    // Even an empty file takes time, so it counts like this many bytes in the progress.
    private const long FileCost = 64 * 1024;

    private readonly ConcurrentDictionary<UndoStep, bool> _done = new(ReferenceEqualityComparer.Instance);
    private readonly ConcurrentQueue<UndoStep> _halfDone = new();
    private readonly ConcurrentQueue<PlanProblem> _problems = new();
    private readonly Dictionary<ServerAddress, ServerFolder> _servers = [];
    private readonly ConcurrentDictionary<string, DiskFolder> _drives = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _files = store.GetFilesFolder(entry);
    private long _total;
    private long _finished;

    /// <summary>What still has to be undone.</summary>
    public IReadOnlyList<UndoStep> Remaining => [.. steps.Where(step => !_done.ContainsKey(step)), .. _halfDone];

    /// <summary>A file that was moved to another drive has two steps: it was copied, and then the original was deleted. They only make sense together.</summary>
    public static IReadOnlyList<UndoStep> Combine(IReadOnlyCollection<UndoStep> steps)
    {
        var moved = new Dictionary<string, UndoStep>(StringComparer.Ordinal);
        foreach (var step in steps.Where(step => step.Kind == UndoKind.Moved)) moved[step.Path] = step;
        return
        [
            .. steps.Where(step => step.Kind != UndoKind.Moved).Select(step => step.Kind == UndoKind.File && step.Phase == UndoPhase.Copy && moved.TryGetValue(step.Path, out var move)
                ? step with { Origin = move.Origin, OriginState = move.OriginState }
                : step),
        ];
    }

    public UndoResult Run()
    {
        // Without a connection, nothing can be done at all.
        foreach (var step in steps)
        {
            Connect(step.Path);
            if (step.Origin is not null) Connect(step.Origin);
        }

        bool wasCancelled = false;
        _total = steps.Sum(GetCost);
        try
        {
            // The folders that a moved file was in were deleted after it was moved, so they come back first.
            foreach (var phase in steps.GroupBy(step => step.Phase).OrderByDescending(phase => phase.Key))
            {
                var kinds = phase.ToLookup(step => step.Kind);
                foreach (var level in kinds[UndoKind.DeletedFolder].GroupBy(GetDepth).OrderBy(level => level.Key)) ForEach(level, CreateFolder);
                ForEach(kinds[UndoKind.Lost], _ => throw new IOException("Links cannot be restored."));
                RestoreRecycled([.. kinds[UndoKind.Recycled]]);
                ForEach(kinds[UndoKind.File], RestoreFile);
                ForEach(kinds[UndoKind.Details], RestoreDetails);
                ForEach(kinds[UndoKind.Renamed], RestoreName);
                foreach (var level in kinds[UndoKind.NewFolder].GroupBy(GetDepth).OrderByDescending(level => level.Key)) ForEach(level, DeleteFolder);
            }
        }
        catch (OperationCanceledException)
        {
            wasCancelled = true;
        }

        var problems = _problems.OrderBy(problem => problem.Path, StringComparer.OrdinalIgnoreCase).ToList();
        return new UndoResult(_done.Count - _halfDone.Count, problems, wasCancelled, [.. steps.SelectMany(step => new[] { step.Path, step.Origin }).OfType<string>().Distinct(StringComparer.Ordinal)]);
    }

    private static int GetDepth(UndoStep step) => step.Path.Count(letter => letter is '/' or '\\');

    private static long GetCost(UndoStep step) => FileCost + (step.Kind == UndoKind.File ? (step.Kept is null ? 0 : step.Before!.Size) + (step.Origin is null ? 0 : step.After!.Size) : 0);

    private void Connect(string path)
    {
        if (!ServerPath.Is(path)) return;
        var server = ServerPath.Parse(path).Server;
        if (_servers.ContainsKey(server)) return;
        _servers[server] = ServerFolder.Open(CompareSide.Left, ServerPool.Connect(server, true, cancellationToken), "/", cancellationToken)
            ?? throw new IOException($"The files on {server.DisplayName} cannot be reached.");
    }

    private ChangeableFolder GetFolder(string path) => ServerPath.Is(path)
        ? _servers[ServerPath.Parse(path).Server]
        : _drives.GetOrAdd(Path.GetPathRoot(path)!, root => new DiskFolder(CompareSide.Left, root));

    private void ForEach(IEnumerable<UndoStep> group, Action<UndoStep> undo)
    {
        var list = group.ToList();
        if (list.Count > 0) WorkQueue.ForEach(list, Math.Min(list.Count, _servers.Count > 0 ? ServerConnection.ParallelCalls : Threads), step => Undo(step, undo), cancellationToken);
    }

    private void Undo(UndoStep step, Action<UndoStep> undo)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            undo(step);
            _done[step] = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            if (e is not NotEmptyException) _problems.Enqueue(new PlanProblem(step.Path, e.Message));
        }

        progress?.Report(Math.Min(1, (double)Interlocked.Add(ref _finished, GetCost(step)) / _total));
    }

    /// <summary>Thrown for a folder with something in it that could not be undone, which has been reported already.</summary>
    private sealed class NotEmptyException : IOException;

    private void CreateFolder(UndoStep step)
    {
        var folder = GetFolder(step.Path);
        bool isNew = folder.ReadDetails(step.Path, cancellationToken) is null;
        folder.CreateFolder(step.Path, cancellationToken);
        if (isNew) folder.SetState(step.Path, step.Before!, cancellationToken);
    }

    private void DeleteFolder(UndoStep step)
    {
        var folder = GetFolder(step.Path);
        if (folder.ReadDetails(step.Path, cancellationToken) is not { } now) return;
        if (!now.IsFolder()) throw new IOException("There is something else with this name now, so it was left alone.");
        try
        {
            folder.DeleteFolder(step.Path, cancellationToken);
        }
        catch (IOException) when (folder.ListAll(step.Path, cancellationToken).Any())
        {
            if (steps.Any(other => !_done.ContainsKey(other) && other != step && FolderItem.Contains(step.Path, other.Path))) throw new NotEmptyException();
            throw new IOException(FolderWasKept);
        }
    }

    private void RestoreRecycled(IReadOnlyList<UndoStep> group)
    {
        if (group.Count == 0) return;
        cancellationToken.ThrowIfCancellationRequested();
        var free = new List<UndoStep>();
        foreach (var step in group)
        {
            if (FileDetails.Read(step.Path) is null) free.Add(step);
            else _problems.Enqueue(new PlanProblem(step.Path, "There is something else with this name now, so it was left in the Recycle Bin."));
        }

        var problems = recycleBin.Restore([.. free.Select(step => new RecycledItem(step.Path, step.TimeUtc ?? default))]).ToLookup(problem => problem.Path);
        foreach (var step in free)
        {
            if (problems[step.Path].FirstOrDefault() is { Path: not null } problem) _problems.Enqueue(problem);
            else _done[step] = true;
        }

        progress?.Report(Math.Min(1, (double)Interlocked.Add(ref _finished, group.Count * FileCost) / _total));
    }

    private void RestoreFile(UndoStep step)
    {
        var folder = GetFolder(step.Path);
        var now = folder.ReadDetails(step.Path, cancellationToken);
        if (!UndoState.AreEqual(step.After, now))
        {
            // Somebody was faster, or this was stopped after the file was restored.
            if (step.Origin is null && UndoState.AreEqual(step.Before, now)) return;
            throw new IOException(step.After is null ? "There is something else with this name now, so it was left alone."
                : now is null ? "It does not exist any more."
                : "It was changed since then, so it was left alone.");
        }

        if (step.Origin is not null)
        {
            MoveBack(folder, step, now!.Value);
            now = null;
        }

        if (step.Kept is null)
        {
            if (now is not null) folder.DeleteFile(step.Path, now.Value, cancellationToken);
            return;
        }

        try
        {
            PutBack(folder, step, replaces: now is not null);
        }
        catch when (step.Origin is not null)
        {
            // The file is back in its old place, so only this is left.
            _done[step] = true;
            _halfDone.Enqueue(step with { After = null, Origin = null, OriginState = null });
            throw;
        }
    }

    /// <summary>Brings back an old version.</summary>
    private void PutBack(ChangeableFolder folder, UndoStep step, bool replaces)
    {
        string kept = Path.Join(_files, step.Kept), temporary = folder.GetTemporaryPath(step.Path);
        if (!File.Exists(kept)) throw new FileNotFoundException("The old version is missing.");
        bool isMoved = store.CanTakeFrom(step.Path);
        try
        {
            if (isMoved) File.Move(kept, temporary);
            else folder.Import(kept, step.Before!.ModifiedTicks, temporary, replaces ? step.Path : null, _ => { }, cancellationToken);
            if (folder.ReadDetails(temporary, cancellationToken)?.Size != step.Before!.Size) throw new IOException("The old version is not complete.");
            if (replaces) folder.Replace(temporary, step.Path, null);
            else folder.Move(temporary, step.Path);
        }
        catch
        {
            if (!isMoved) folder.DeleteTemporary(temporary);
            else if (File.Exists(temporary) && !File.Exists(kept)) File.Move(temporary, kept);
            throw;
        }

        folder.SetState(step.Path, step.Before, CancellationToken.None);
    }

    /// <summary>Takes a file back to where it was moved from.</summary>
    private void MoveBack(ChangeableFolder folder, UndoStep step, FileDetails now)
    {
        string origin = step.Origin!;
        var home = GetFolder(origin);
        if (home.ReadDetails(origin, cancellationToken) is not null) throw new IOException($"There is something else at its old place now: {origin}");
        if (folder is DiskFolder && home is DiskFolder && UndoStore.IsSameDrive(step.Path, origin))
        {
            home.Move(step.Path, origin);
            home.SetState(origin, step.OriginState!, CancellationToken.None);
            return;
        }

        string temporary = home.GetTemporaryPath(origin);
        try
        {
            if (home is DiskFolder)
            {
                folder.Export(step.Path, now, temporary, _ => { }, cancellationToken);
            }
            else if (folder is DiskFolder)
            {
                home.Import(step.Path, now.ModifiedTicks, temporary, null, _ => { }, cancellationToken);
            }
            else
            {
                string between = Path.Join(_files, $"{Guid.NewGuid():N}.tmp");
                try
                {
                    folder.Export(step.Path, now, between, _ => { }, cancellationToken);
                    home.Import(between, now.ModifiedTicks, temporary, null, _ => { }, cancellationToken);
                }
                finally
                {
                    DiskFolder.TryDelete(between);
                }
            }

            if (home.ReadDetails(temporary, cancellationToken)?.Size != now.Size) throw new IOException("The file was not copied completely.");
            if (!UndoState.AreEqual(step.After, folder.ReadDetails(step.Path, cancellationToken))) throw new IOException("It was changed at the same time, so it was left alone.");
            home.Move(temporary, origin);
        }
        catch
        {
            home.DeleteTemporary(temporary);
            throw;
        }

        home.SetState(origin, step.OriginState!, CancellationToken.None);
        folder.DeleteFile(step.Path, now, CancellationToken.None);
    }

    private void RestoreName(UndoStep step)
    {
        var folder = GetFolder(step.Path);
        string oldPath = step.Origin!;
        var old = folder.ReadDetails(oldPath, cancellationToken);
        if (folder.ReadDetails(step.Path, cancellationToken) is not { } now)
        {
            if (old is not null) return; // It has its old name already.
            throw new FileNotFoundException("It does not exist any more.");
        }

        // For Windows, a name that differs only in upper and lower case is the same file.
        bool isSameFile = folder is DiskFolder && OperatingSystem.IsWindows() && string.Equals(step.Path, oldPath, StringComparison.OrdinalIgnoreCase);
        if (old is not null && !isSameFile) throw new IOException($"There is something else with its old name now: {oldPath}");
        folder.Rename(step.Path, oldPath, now);
    }

    private void RestoreDetails(UndoStep step)
    {
        var folder = GetFolder(step.Path);
        var (before, after) = (step.Before!, step.After!);
        if (folder.ReadDetails(step.Path, cancellationToken) is not { } now) throw new FileNotFoundException("It does not exist any more.");
        if (before.ModifiedTicks != after.ModifiedTicks && now.ModifiedTicks != before.ModifiedTicks)
        {
            if (now.ModifiedTicks != after.ModifiedTicks) throw new IOException("It was changed since then, so its date was left alone.");
            folder.SetModified(step.Path, new DateTime(before.ModifiedTicks, DateTimeKind.Utc), now, cancellationToken);
        }

        // Others can have been changed since then.
        var changed = before.Attributes ^ after.Attributes;
        if (changed != 0) folder.SetState(step.Path, before with { Attributes = (now.Attributes & ~changed) | (before.Attributes & changed) }, cancellationToken);
    }
}
