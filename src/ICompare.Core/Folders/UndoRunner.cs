using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using ICompare.Core.Servers;

namespace ICompare.Core.Folders;

/// <summary>
/// Takes back what an action did, the last things first. Every file is checked right before it is touched: if it is not as
/// the action left it, somebody has worked with it since then, and it is left alone. What happens here is recorded in the
/// same way as the action itself, so that this can be taken back as well.
/// </summary>
/// <param name="record">Writes down how to take this back, or null if that is not possible.</param>
/// <param name="mustKeep">True to leave a file alone if its current version cannot be kept.</param>
internal sealed class UndoRunner(
    IReadOnlyCollection<UndoStep> steps, UndoStore store, UndoEntry entry, IRecycleBin recycleBin, UndoRecorder? record, bool mustKeep,
    IProgress<double>? progress, CancellationToken cancellationToken)
{
    private const string FolderWasKept = "The folder was kept, because there are other items in it now.";
    private const string Changed = "It was changed since then, so it was left alone.";
    private const string Missing = "It does not exist any more.";
    private const int Threads = 8;
    private const int RecycleBatch = 200;

    /// <summary>Windows gets into trouble if a drive is completely full.</summary>
    private const long Reserve = 512 * 1024 * 1024;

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
        return Join(
        [
            .. steps.Where(step => step.Kind != UndoKind.Moved).Select(step => step.Kind == UndoKind.File && step.Phase == UndoPhase.Copy && moved.TryGetValue(step.Path, out var move)
                ? step with { Origin = move.Origin, OriginState = move.OriginState }
                : step),
        ]);
    }

    /// <summary>
    /// If a file was moved back first, and the old version in its place came back only with another try, there are two
    /// steps for it. One would be in the way of the other, so they become one again.
    /// </summary>
    private static List<UndoStep> Join(List<UndoStep> steps)
    {
        var moves = steps.Where(step => step is { Kind: UndoKind.File, Origin: not null, Before: null, Covered: null }).ToList();
        if (moves.Count == 0) return steps;
        var others = new Dictionary<(UndoPhase, string), UndoStep>();
        foreach (var step in steps.Where(step => step is { Kind: UndoKind.File, Origin: null })) others[(step.Phase, step.Path)] = step;
        var joined = new Dictionary<UndoStep, UndoStep?>(ReferenceEqualityComparer.Instance);
        foreach (var move in moves)
        {
            if (others.TryGetValue((move.Phase, move.Path), out var old) && old is { After: null, Before: not null })
            {
                joined[move] = move with { Before = old.Before, Kept = old.Kept, Source = old.Source };
                joined[old] = null;
            }
            else if (others.TryGetValue((move.Phase, move.Origin!), out var covered) && covered is { After: not null, Before: null })
            {
                joined[move] = move with { Covered = covered.After };
                joined[covered] = null;
            }
        }

        return [.. steps.Select(step => joined.GetValueOrDefault(step, step)).OfType<UndoStep>()];
    }

    public UndoResult Run()
    {
        // Without a connection, nothing can be done at all.
        foreach (var step in steps)
        {
            Connect(step.Path);
            if (step.Origin is not null) Connect(step.Origin);
            if (step.Source is not null) Connect(step.Source.Path);
            if (step.CopyOf is not null) TryConnect(step.CopyOf.Path);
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
                foreach (var batch in kinds[UndoKind.Restored].Chunk(RecycleBatch)) Recycle(batch);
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

    private static long GetCost(UndoStep step) => FileCost + (step.Kind == UndoKind.File ? (step.Before?.Size ?? 0) + (step.Origin is null ? 0 : step.After!.Size) : 0);

    private void Connect(string path)
    {
        if (!ServerPath.Is(path)) return;
        var server = ServerPath.Parse(path).Server;
        if (_servers.ContainsKey(server)) return;
        _servers[server] = ServerFolder.Open(CompareSide.Left, ServerPool.Connect(server, true, cancellationToken), "/", cancellationToken)
            ?? throw new IOException($"The files on {server.DisplayName} cannot be reached.");
    }

    /// <summary>Connects to a server that is only needed to save space.</summary>
    private void TryConnect(string path)
    {
        try
        {
            Connect(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // Then there is another way.
        }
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

    /// <summary>A step that takes back what has just been done for another one. What was done last has to be taken back first.</summary>
    private static UndoStep Reverse(UndoStep step, UndoKind kind, string path) => new(kind, UndoPhase.DeleteOriginals - (int)step.Phase, path);

    private UndoState ReadState(ChangeableFolder folder, string path) => UndoState.From(folder.ReadDetails(path, CancellationToken.None) ?? default);

    /// <summary>Thrown for a folder with something in it that could not be undone, which has been reported already.</summary>
    private sealed class NotEmptyException : IOException;

    private void CreateFolder(UndoStep step)
    {
        var folder = GetFolder(step.Path);
        bool isNew = folder.ReadDetails(step.Path, cancellationToken) is null;
        folder.CreateFolder(step.Path, cancellationToken);
        if (!isNew) return;
        record?.Add(Reverse(step, UndoKind.NewFolder, step.Path));
        folder.SetState(step.Path, step.Before!, cancellationToken);
    }

    private void DeleteFolder(UndoStep step)
    {
        var folder = GetFolder(step.Path);
        if (folder.ReadDetails(step.Path, cancellationToken) is not { } now) return;
        if (!now.IsFolder()) throw new IOException("There is something else with this name now, so it was left alone.");
        int? mode = record is null ? null : folder.ReadMode(step.Path, cancellationToken);
        try
        {
            folder.DeleteFolder(step.Path, cancellationToken);
            record?.Add(Reverse(step, UndoKind.DeletedFolder, step.Path) with { Before = UndoState.From(now, mode) });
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
            if (problems[step.Path].FirstOrDefault() is { Path: not null } problem)
            {
                _problems.Enqueue(problem);
                continue;
            }

            _done[step] = true;
            if (record is null || FileDetails.Read(step.Path) is not { } now) continue;
            record.Add(Reverse(step, UndoKind.Restored, step.Path) with { After = UndoState.From(now), Fingerprint = now.IsFolder() ? GetFingerprint(step.Path) : null });
        }

        progress?.Report(Math.Min(1, (double)Interlocked.Add(ref _finished, group.Count * FileCost) / _total));
    }

    /// <summary>Puts items into the Recycle Bin again.</summary>
    private void Recycle(IReadOnlyList<UndoStep> group)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ready = new List<UndoStep>();
        foreach (var step in group)
        {
            if (FindChange(step) is { } problem) _problems.Enqueue(new PlanProblem(step.Path, problem));
            else ready.Add(step);
        }

        string? error = null;
        var time = DateTime.UtcNow;
        try
        {
            if (ready.Count > 0) recycleBin.Recycle([.. ready.Select(step => step.Path)]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            error = e.Message;
        }

        foreach (var step in ready)
        {
            if (Path.Exists(step.Path))
            {
                _problems.Enqueue(new PlanProblem(step.Path, error ?? "It could not be moved to the Recycle Bin."));
                continue;
            }

            _done[step] = true;
            record?.Add(Reverse(step, UndoKind.Recycled, step.Path) with { TimeUtc = time });
        }

        progress?.Report(Math.Min(1, (double)Interlocked.Add(ref _finished, group.Count * FileCost) / _total));
    }

    /// <summary>Says why something must not go to the Recycle Bin again, or returns null.</summary>
    private string? FindChange(UndoStep step)
    {
        if (FileDetails.Read(step.Path) is not { } now) return Missing;
        if (!recycleBin.IsAvailable(step.Path)) return "There is no Recycle Bin for it.";
        if (step.Fingerprint is null) return UndoState.AreEqual(step.After, now) ? null : Changed;
        return now.IsFolder() && GetFingerprint(step.Path) == step.Fingerprint ? null : "Something in this folder was changed since then, so it was left alone.";
    }

    /// <summary>A short text that is different if anything in a folder is.</summary>
    private static string GetFingerprint(string folder)
    {
        try
        {
            var root = new DirectoryInfo(folder);
            var lines = root.EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false })
                .Select(info => info is FileInfo file && file.LinkTarget is null ? $"{file.FullName[root.FullName.Length..]}|{file.Length}|{file.LastWriteTimeUtc.Ticks}" : info.FullName[root.FullName.Length..])
                .Order(StringComparer.Ordinal);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"unknown {Guid.NewGuid():N}"; // Never the same as another one, so the folder will be left alone.
        }
    }

    /// <summary>A version of a file that is about to go, and where its contents can be found later.</summary>
    /// <param name="IsTaken">True if the file itself has to be moved to the old versions, and was not copied.</param>
    private readonly record struct Leaving(UndoState State, KeptFile? Kept, UndoSource? Source, bool IsTaken);

    /// <param name="copyOf">What the file is a copy of, or null.</param>
    private Leaving Save(ChangeableFolder folder, string path, FileDetails now, UndoSource? copyOf)
    {
        if (record is null) return new Leaving(UndoState.From(now), null, null, false);
        var state = UndoState.From(now, folder.ReadMode(path, cancellationToken));

        // Keeping it would take twice the space for something that is still there.
        if (copyOf is not null && IsThere(copyOf)) return new Leaving(state, null, copyOf, false);
        if (record.CanTakeFrom(path)) return new Leaving(state, record.Reserve(now, state.Mode), null, true);
        try
        {
            if (!mustKeep && store.GetFreeSpace() - Reserve < now.Size) return new Leaving(state, null, null, false);
            return new Leaving(state, record.Keep(folder, path, now, _ => { }, cancellationToken), null, false);
        }
        catch (IOException) when (!mustKeep)
        {
            return new Leaving(state, null, null, false);
        }
    }

    private string? GetPlace(Leaving? leaving) => leaving is { IsTaken: true, Kept: { } kept } ? record!.GetPath(kept) : null;

    /// <summary>The file is still there after all, so there is no need for a copy.</summary>
    private void Forget(Leaving? leaving)
    {
        if (leaving is { IsTaken: false, Kept: { } kept }) record!.Discard(kept);
    }

    private bool IsThere(UndoSource source)
    {
        try
        {
            if (ServerPath.Is(source.Path) && !_servers.ContainsKey(ServerPath.Parse(source.Path).Server)) return false;
            return UndoState.AreEqual(source.State, GetFolder(source.Path).ReadDetails(source.Path, cancellationToken));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void RestoreFile(UndoStep step)
    {
        var folder = GetFolder(step.Path);
        var now = folder.ReadDetails(step.Path, cancellationToken);
        if (!UndoState.AreEqual(step.After, now))
        {
            // Somebody was faster, or this was stopped after the file was restored.
            if (step.Origin is null && UndoState.AreEqual(step.Before, now)) return;
            throw new IOException(step.After is null ? "There is something else with this name now, so it was left alone." : now is null ? Missing : Changed);
        }

        if (step.Origin is not null)
        {
            MoveBack(folder, step, now!.Value);
            return;
        }

        ThrowIfLost(step);
        var leaving = now is { } current ? Save(folder, step.Path, current, step.CopyOf) : (Leaving?)null;
        try
        {
            if (step.Before is not null) PutBack(folder, step, leaving);
            else if (GetPlace(leaving) is { } place) folder.Move(step.Path, place);
            else if (now is not null) folder.DeleteFile(step.Path, now.Value, cancellationToken);
        }
        catch
        {
            Forget(leaving);
            throw;
        }

        record?.Add(Reverse(step, UndoKind.File, step.Path) with
        {
            Before = leaving?.State,
            Kept = leaving?.Kept?.Name,
            Source = leaving?.Source,
            After = step.Before is null ? null : ReadState(folder, step.Path),
            CopyOf = step.Source,
        });
    }

    private void ThrowIfLost(UndoStep step)
    {
        if (step.Before is null) return;
        if (step.Source is not null)
        {
            if (!IsThere(step.Source)) throw new IOException($"The file that it was copied from is not there any more, or it was changed since then: {step.Source.Path}");
        }
        else if (step.Kept is null || !File.Exists(Path.Join(_files, step.Kept)))
        {
            throw new FileNotFoundException("The old version is missing.");
        }
    }

    /// <summary>Brings back an old version.</summary>
    /// <param name="leaving">What is there now, or null.</param>
    private void PutBack(ChangeableFolder folder, UndoStep step, Leaving? leaving)
    {
        ThrowIfLost(step);
        string kept = Path.Join(_files, step.Kept), temporary = folder.GetTemporaryPath(step.Path);
        string? replaced = leaving is null ? null : step.Path;
        bool isMoved = step.Source is null && store.CanTakeFrom(step.Path);
        try
        {
            if (isMoved) File.Move(kept, temporary);
            else if (step.Source is null) folder.Import(kept, step.Before!.ModifiedTicks, temporary, replaced, _ => { }, cancellationToken);
            else CopyAgain(step.Source, folder, temporary, replaced);
            if (folder.ReadDetails(temporary, cancellationToken)?.Size != step.Before!.Size) throw new IOException("The old version is not complete.");
            if (replaced is null) folder.Move(temporary, step.Path);
            else folder.Replace(temporary, step.Path, GetPlace(leaving));
        }
        catch
        {
            if (!isMoved) folder.DeleteTemporary(temporary);
            else if (File.Exists(temporary) && !File.Exists(kept)) File.Move(temporary, kept);
            throw;
        }

        folder.SetState(step.Path, step.Before, CancellationToken.None);
    }

    private void CopyAgain(UndoSource source, ChangeableFolder folder, string temporary, string? replaced)
    {
        var from = GetFolder(source.Path);
        if (from.ReadDetails(source.Path, cancellationToken) is not { } details) throw new FileNotFoundException(Missing);
        Transfer(from, source.Path, details, folder, temporary, replaced);
        if (!IsThere(source)) throw new IOException("The file was changed while it was being copied.");
    }

    /// <summary>Copies a file to a new one, which can be in another place.</summary>
    /// <param name="replaced">The existing file whose place the new one will take, or null.</param>
    private void Transfer(ChangeableFolder from, string path, FileDetails details, ChangeableFolder to, string temporary, string? replaced)
    {
        if (to is DiskFolder)
        {
            from.Export(path, details, temporary, _ => { }, cancellationToken);
            return;
        }

        if (from is DiskFolder)
        {
            to.Import(path, details.ModifiedTicks, temporary, replaced, _ => { }, cancellationToken);
            return;
        }

        string between = Path.Join(_files, $"{Guid.NewGuid():N}.tmp");
        try
        {
            from.Export(path, details, between, _ => { }, cancellationToken);
            to.Import(between, details.ModifiedTicks, temporary, replaced, _ => { }, cancellationToken);
        }
        finally
        {
            DiskFolder.TryDelete(between);
        }
    }

    /// <summary>Takes a file back to where it was moved from, and then brings back what was in its new place.</summary>
    private void MoveBack(ChangeableFolder folder, UndoStep step, FileDetails now)
    {
        string origin = step.Origin!;
        var home = GetFolder(origin);
        var there = home.ReadDetails(origin, cancellationToken);
        if (there is not null && !UndoState.AreEqual(step.Covered, there)) throw new IOException($"There is something else at its old place now: {origin}");
        var state = UndoState.From(now, record is null ? null : folder.ReadMode(step.Path, cancellationToken));
        var leaving = there is { } covering ? Save(home, origin, covering, null) : (Leaving?)null;
        try
        {
            MoveBack(folder, step, now, home, leaving);
        }
        catch
        {
            Forget(leaving);
            throw;
        }

        var reverse = Reverse(step, UndoKind.File, origin) with
        {
            Before = leaving?.State,
            Kept = leaving?.Kept?.Name,
            After = ReadState(home, origin),
            Origin = step.Path,
            OriginState = state,
        };
        if (step.Before is null)
        {
            record?.Add(reverse);
            return;
        }

        try
        {
            PutBack(folder, step, null);
            record?.Add(reverse with { Covered = ReadState(folder, step.Path) });
        }
        catch
        {
            // The file is back in its old place, so only this is left.
            _done[step] = true;
            _halfDone.Enqueue(step with { After = null, CopyOf = null, Origin = null, OriginState = null });
            record?.Add(reverse);
            throw;
        }
    }

    private void MoveBack(ChangeableFolder folder, UndoStep step, FileDetails now, ChangeableFolder home, Leaving? leaving)
    {
        string origin = step.Origin!;
        bool isSameDrive = folder is DiskFolder && home is DiskFolder && UndoStore.IsSameDrive(step.Path, origin);
        string temporary = isSameDrive ? step.Path : home.GetTemporaryPath(origin);
        try
        {
            if (!isSameDrive)
            {
                Transfer(folder, step.Path, now, home, temporary, leaving is null ? null : origin);
                if (home.ReadDetails(temporary, cancellationToken)?.Size != now.Size) throw new IOException("The file was not copied completely.");
                if (!UndoState.AreEqual(step.After, folder.ReadDetails(step.Path, cancellationToken))) throw new IOException("It was changed at the same time, so it was left alone.");
            }

            if (leaving is null) home.Move(temporary, origin);
            else home.Replace(temporary, origin, GetPlace(leaving));
        }
        catch
        {
            if (!isSameDrive) home.DeleteTemporary(temporary);
            throw;
        }

        home.SetState(origin, step.OriginState!, CancellationToken.None);
        if (!isSameDrive) folder.DeleteFile(step.Path, now, CancellationToken.None);
    }

    private void RestoreName(UndoStep step)
    {
        var folder = GetFolder(step.Path);
        string oldPath = step.Origin!;
        var old = folder.ReadDetails(oldPath, cancellationToken);
        if (folder.ReadDetails(step.Path, cancellationToken) is not { } now)
        {
            if (old is not null) return; // It has its old name already.
            throw new FileNotFoundException(Missing);
        }

        // For Windows, a name that differs only in upper and lower case is the same file.
        bool isSameFile = folder is DiskFolder && OperatingSystem.IsWindows() && string.Equals(step.Path, oldPath, StringComparison.OrdinalIgnoreCase);
        if (old is not null && !isSameFile) throw new IOException($"There is something else with its old name now: {oldPath}");
        folder.Rename(step.Path, oldPath, now);
        record?.Add(Reverse(step, UndoKind.Renamed, oldPath) with { Origin = step.Path });
    }

    private void RestoreDetails(UndoStep step)
    {
        var folder = GetFolder(step.Path);
        var (before, after) = (step.Before!, step.After!);
        if (folder.ReadDetails(step.Path, cancellationToken) is not { } now) throw new FileNotFoundException(Missing);
        if (before.ModifiedTicks != after.ModifiedTicks && now.ModifiedTicks != before.ModifiedTicks)
        {
            if (now.ModifiedTicks != after.ModifiedTicks) throw new IOException("It was changed since then, so its date was left alone.");
            folder.SetModified(step.Path, new DateTime(before.ModifiedTicks, DateTimeKind.Utc), now, cancellationToken);
        }

        // Others can have been changed since then.
        var changed = before.Attributes ^ after.Attributes;
        if (changed != 0) folder.SetState(step.Path, before with { Attributes = (now.Attributes & ~changed) | (before.Attributes & changed) }, cancellationToken);
        record?.Add(Reverse(step, UndoKind.Details, step.Path) with { Before = UndoState.From(now), After = ReadState(folder, step.Path) });
    }
}
