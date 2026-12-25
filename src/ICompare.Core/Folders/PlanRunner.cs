using System.Collections.Concurrent;
using ICompare.Core.Servers;

namespace ICompare.Core.Folders;

/// <summary>Moves items to the Recycle Bin.</summary>
public interface IRecycleBin
{
    /// <summary>False if files in this folder can only be deleted for good, as on network drives.</summary>
    bool IsAvailable(string folder);

    /// <summary>Items that cannot be moved are left where they are; the caller checks what is gone.</summary>
    void Recycle(IReadOnlyList<string> paths);

    /// <summary>Puts items back where they were.</summary>
    /// <returns>Why some of them could not be restored.</returns>
    IReadOnlyList<PlanProblem> Restore(IReadOnlyCollection<RecycledItem> items);
}

/// <summary>A file that could not be copied or deleted.</summary>
public readonly record struct PlanProblem(string Path, string Message);

/// <summary>What was done of a plan.</summary>
/// <param name="Copied">How many files are now in both places.</param>
/// <param name="Moved">How many files are now only in the new place.</param>
public sealed record PlanResult(int Copied, int Deleted, IReadOnlyList<PlanProblem> Problems, bool WasCancelled, int Moved = 0);

/// <summary>
/// Carries out a plan. Every file is checked right before it is touched: if it is not what the user saw in the
/// comparison, it is left alone and reported.
/// </summary>
/// <param name="undo">Writes down what is done, or null if it does not have to be undone.</param>
/// <param name="done">Called for every file and folder as soon as it is finished, by many threads.</param>
internal sealed class PlanRunner(
    FolderSource left, FolderSource right, IRecycleBin recycleBin, UndoRecorder? undo, IProgress<double>? progress, CancellationToken cancellationToken, Action<FileChange>? done = null)
{
    private const string Changed = "The file was changed after the comparison. Compare again before you copy or delete it.";
    private const string FolderWasKept = "The folder was kept, because it contains items that were not part of the comparison or could not be deleted.";
    private const int SmallFile = 1024 * 1024;
    private const int DeleteBatch = 200;

    // Even an empty file takes time, so it counts like this many bytes in the progress.
    private const long FileCost = 64 * 1024;

    /// <summary>A side of an item as it is now. No name means that it is gone.</summary>
    public readonly record struct Change(FolderItem Item, CompareSide Side, string? Name, FileDetails Details, bool IsCopy);

    /// <summary>A folder whose contents are being deleted.</summary>
    private sealed class HalfDeleted(FolderNode node, string path, HalfDeleted? parent)
    {
        /// <summary>How many of its items are not finished yet.</summary>
        public int Remaining;

        public FolderNode Node => node;

        public string Path => path;

        public HalfDeleted? Parent => parent;

        /// <summary>True if something in it was not moved and has to stay.</summary>
        public volatile bool IsKept;
    }

    private readonly ConcurrentQueue<Change> _changes = new();
    private readonly ConcurrentQueue<PlanProblem> _problems = new();
    private readonly List<(FolderItem Item, CompareSide Side, string Path)> _toRecycle = [];

    // Folders that could not be created. Nothing may be written there, whatever is in their place.
    private readonly ConcurrentDictionary<FolderNode, bool> _blocked = [];

    // Where the copies of files are that will be deleted in their old place, by the original item.
    private readonly ConcurrentDictionary<FolderItem, string> _copies = [];
    private bool _isMove;
    private long _total;
    private long _done;
    private int _copied;
    private int _deleted;
    private int _moved;
    private int _notTried;
    private volatile bool _isDiskFull;

    public IEnumerable<Change> Changes => _changes;

    public PlanResult Run(FolderPlan plan)
    {
        _isMove = plan.Moved.Count > 0;
        _total = plan.CopySize + (plan.CopyCount + plan.DeleteCount) * FileCost + (undo is null ? 0 : plan.Actions.Select(action => action.Target).Distinct().Sum(side => undo.CanTakeFrom(GetTarget(side).Path) ? 0 : plan.GetLostSize(side, HasRecycleBin(side))));
        bool wasCancelled = false;
        try
        {
            // Deleting comes first, because a folder can be in the way of a file with the same name.
            foreach (var side in plan.Actions.Where(action => action.Kind == FileActionKind.Delete).GroupBy(action => action.Target))
            {
                if (HasRecycleBin(side.Key)) foreach (var action in side) Delete(action.Item, action.Target);
                else DeleteForGood(side.Select(action => action.Item), GetTarget(side.Key));
            }

            FlushRecycled();
            foreach (var level in plan.Actions.Where(action => action.Kind == FileActionKind.CreateFolder).GroupBy(action => (action.Target, Depth: GetDepth(action.Item))).OrderBy(level => level.Key.Depth))
            {
                InParallel(level, level.Key.Target, action => CreateFolder((FolderNode)action.Item, action.Target));
            }

            // An archive that has to be unpacked from start to end hands out its files in its own order.
            var inOrder = plan.Actions.Where(action => action.Kind == FileActionKind.Copy).ToLookup(action => GetSource(action.Target).ReadsInOrder);
            foreach (var side in inOrder[true].GroupBy(action => action.Target)) CopyInOrder([.. side]);

            // Large files would only slow each other down.
            var copies = inOrder[false].ToLookup(action => GetSourceDetails(action).Size <= SmallFile);
            foreach (var side in copies[true].GroupBy(action => action.Target)) InParallel(side, side.Key, action => Copy(action));
            foreach (var action in copies[false]) Copy(action);
            if (_isMove) DeleteOriginals(plan);
            if (_notTried > 0) _problems.Enqueue(new PlanProblem("", $"The drive is full, so {_notTried:N0} more files were not copied."));
            if (undo?.Problem is { } problem) _problems.Enqueue(new PlanProblem("", problem));
        }
        catch (OperationCanceledException)
        {
            wasCancelled = true;
        }

        return new PlanResult(_copied - _moved, _deleted, [.. _problems.OrderBy(problem => problem.Path, StringComparer.OrdinalIgnoreCase)], wasCancelled, _moved);
    }

    private static CompareSide Opposite(CompareSide side) => side == CompareSide.Left ? CompareSide.Right : CompareSide.Left;

    /// <summary>Where files for a side come from.</summary>
    private FolderSource GetSource(CompareSide target) => target == CompareSide.Left ? right : left;

    private ChangeableFolder GetTarget(CompareSide side) => (ChangeableFolder)(side == CompareSide.Left ? left : right);

    private bool HasRecycleBin(CompareSide side) => GetTarget(side) is { HasRecycleBin: true, Path: var path } && recycleBin.IsAvailable(path);

    private static int GetDepth(FolderItem item) => item.Parent is null ? 0 : GetDepth(item.Parent) + 1;

    private void InParallel(IEnumerable<FileAction> actions, CompareSide target, Action<FileAction> run) => WorkQueue.ForEach(
        actions, ThreadCount.Get(GetSource(target), GetTarget(target), GetTarget(target).ParallelCopies), run, cancellationToken);

    private static FileDetails GetSourceDetails(FileAction action) => action.Item.GetDetails(Opposite(action.Target));

    private static bool IsUnchanged(FileDetails? current, FileDetails expected) =>
        current is { } now && now.Size == expected.Size && now.ModifiedTicks == expected.ModifiedTicks && now.IsLink == expected.IsLink;

    private void ThrowIfCompared(string path) => ThrowIfCompared(path, left, right);

    /// <summary>An archive can be in the folder that it is compared with, and must not be lost while it is needed.</summary>
    public static void ThrowIfCompared(string path, FolderSource left, FolderSource right)
    {
        foreach (string? archive in new[] { left.ArchiveOnDisk, right.ArchiveOnDisk })
        {
            if (archive is null || !archive.StartsWith(path, StringComparison.OrdinalIgnoreCase)) continue;
            if (archive.Length == path.Length) throw new IOException("This is the archive that is being compared, so it was left alone.");
            if (archive[path.Length] is '\\' or '/') throw new IOException("The archive that is being compared is in this folder, so it was left alone.");
        }
    }

    private void CreateFolder(FolderNode folder, CompareSide side)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = folder.GetPath(side);
        _blocked[folder] = true;
        Try(path, () =>
        {
            ThrowIfBlocked(folder.Parent);
            bool isNew = undo is not null && GetTarget(side).ReadDetails(path, cancellationToken) is null;
            _changes.Enqueue(new Change(folder, side, folder.Name, GetTarget(side).CreateFolder(path, cancellationToken), false));
            if (isNew) undo!.CreatedFolder(path);
            Announce(FileActionKind.CreateFolder, folder, side);
            _blocked.TryRemove(folder, out _);
        });
    }

    private void ThrowIfBlocked(FolderNode? folder)
    {
        for (; folder is not null; folder = folder.Parent)
        {
            if (_blocked.ContainsKey(folder)) throw new IOException("Its folder could not be created.");
        }
    }

    private void CopyInOrder(List<FileAction> actions)
    {
        var source = GetSource(actions[0].Target);
        var missing = actions.ToDictionary(action => action.Item);
        try
        {
            source.OpenEach([.. missing.Keys], (item, contents) =>
            {
                missing.Remove(item, out var action);
                Copy(action, contents);
            }, cancellationToken);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            foreach (var action in missing.Values) _problems.Enqueue(new PlanProblem(action.Item.GetPath(action.Target), e.Message));
        }
    }

    /// <param name="contents">What to copy, if it is already open.</param>
    private void Copy(FileAction action, Stream? contents = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_isDiskFull)
        {
            Interlocked.Increment(ref _notTried);
            return;
        }

        var (item, side) = (action.Item, action.Target);
        var (source, target) = (GetSource(side), GetTarget(side));
        string path = item.GetPath(side);
        long reported = 0;
        Try(path, () =>
        {
            bool replaces = item.Exists(side);
            ThrowIfCompared(path);
            ThrowIfBlocked(item.Parent);
            if (!IsUnchanged(source.ReadDetails(item, cancellationToken), GetSourceDetails(action))) throw new IOException(Changed);
            var existing = target.ReadDetails(path, cancellationToken);
            if (replaces && !IsUnchanged(existing, item.GetDetails(side))) throw new IOException(Changed);

            // Also the case if names in an archive or on a server differ only in upper and lower case, which is the same file for Windows.
            if (!replaces && existing is not null) throw new IOException("Another file with the same name is in the way.");

            // Copy next to the target and swap it in at the end, so that a failure never leaves half a file. On the same
            // drive, a file that is moved only needs another name.
            string temporary = target.GetTemporaryPath(path);
            string? movedFrom = _isMove && target is DiskFolder && source.GetPathOnDisk(item) is { } original && UndoStore.IsSameDrive(original, path) ? original : null;
            KeptFile? old = null;
            bool isTaken = replaces && undo?.CanTakeFrom(path) == true;
            try
            {
                if (movedFrom is not null)
                {
                    File.Move(movedFrom, temporary);
                }
                else
                {
                    target.Write(source, item, contents, temporary, replaces ? path : null, Advance, cancellationToken);
                    if (!IsUnchanged(source.ReadDetails(item, cancellationToken), GetSourceDetails(action))) throw new IOException("The file was changed while it was being copied.");
                }

                if (target.ReadDetails(temporary, cancellationToken)?.Size != GetSourceDetails(action).Size) throw new IOException("The file was not copied completely.");
                if (replaces && undo is not null) old = isTaken ? undo.Reserve(existing!.Value) : undo.Keep(target, path, existing!.Value, AdvanceMore, cancellationToken);
                if (replaces) target.Replace(temporary, path, isTaken ? undo!.GetPath(old!.Value) : null);
                else target.Move(temporary, path);
            }
            catch
            {
                if (movedFrom is null) target.DeleteTemporary(temporary);
                else if (File.Exists(temporary) && !File.Exists(movedFrom)) File.Move(temporary, movedFrom);
                if (old is not null && !isTaken) undo!.Discard(old.Value);
                throw;
            }

            var now = target.ReadDetails(path, CancellationToken.None) ?? default;
            undo?.Written(path, old, now, GetCopyOf(action), movedFrom, GetSourceDetails(action));
            if (_isMove) _copies[GetOriginal(item, side)] = path;
            _changes.Enqueue(new Change(item, side, item.GetName(side) ?? item.Name, now, true));
            Announce(FileActionKind.Copy, item, side);
            Interlocked.Increment(ref _copied);
        });
        Advance(GetSourceDetails(action).Size + FileCost - reported);

        void Advance(long bytes)
        {
            reported += bytes;
            AdvanceMore(bytes);
        }
    }

    private void AdvanceMore(long bytes) => progress?.Report(Math.Min(1, (double)Interlocked.Add(ref _done, bytes) / _total));

    /// <summary>The item that a copy to a side is made of. It is another one if the user picked it in another comparison.</summary>
    private FolderItem GetOriginal(FolderItem item, CompareSide target) => GetSource(target) is PickedItems picked ? picked.Find(item) : item;

    /// <summary>Where the contents of a copy can be found later, if that is not an archive and stays there.</summary>
    private UndoSource? GetCopyOf(FileAction action)
    {
        var source = GetSource(action.Target);
        if (_isMove || (source is PickedItems picked ? picked.Source : source) is not ChangeableFolder folder) return null;
        return new UndoSource(GetOriginal(action.Item, action.Target).GetPath(folder.Side), UndoState.From(GetSourceDetails(action)));
    }

    /// <summary>The second half of moving. Whatever was not copied stays where it is, and so do the folders around it.</summary>
    private void DeleteOriginals(FolderPlan plan)
    {
        var side = plan.MovedTo;
        var source = GetSource(side) is PickedItems picked ? picked.Source : GetSource(side);
        var kept = plan.Skipped.Select(skipped => skipped.Item).Concat(_blocked.Keys).Select(item => GetOriginal(item, side)).ToHashSet();
        DeleteForGood(plan.Moved.Select(item => GetOriginal(item, side)), (ChangeableFolder)source, new MovedItems(_copies, kept, GetTarget(side)));
    }

    /// <summary>What has been copied and can be deleted now.</summary>
    /// <param name="Copies">The path of the copy of every file.</param>
    /// <param name="Kept">Other items that must stay.</param>
    /// <param name="Target">Where the copies are.</param>
    private sealed record MovedItems(IReadOnlyDictionary<FolderItem, string> Copies, HashSet<FolderItem> Kept, ChangeableFolder Target)
    {
        public bool CanDelete(FolderItem item) => !Kept.Contains(item) && (item is FolderNode || Copies.ContainsKey(item));
    }

    /// <summary>
    /// Deletes a file after it was copied. Two paths can lead to the same file, for example through a network share of
    /// this computer. Then the copy would be deleted with it, so the file first gets another name to see if that happens.
    /// </summary>
    private void DeleteOriginal(ChangeableFolder folder, string path, FileDetails details, MovedItems moved, FolderItem item)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var state = undo is null ? null : UndoState.From(details, folder.ReadMode(path, cancellationToken));
        string aside = folder.GetTemporaryPath(path);
        folder.Move(path, aside);
        try
        {
            if (moved.Target.ReadDetails(moved.Copies[item], CancellationToken.None) is null) throw new IOException("The old and the new place are the same, so the file was left alone.");
            folder.DeleteFile(aside, details, CancellationToken.None);
            undo?.Moved(path, state!, moved.Copies[item]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try
            {
                folder.Move(aside, path);
            }
            catch (Exception) when (folder.ReadDetails(aside, CancellationToken.None) is not null)
            {
                throw new IOException($"{e.Message} The file now has the name '{aside}'.");
            }

            throw;
        }
    }

    /// <summary>Moves an item on disk to the Recycle Bin.</summary>
    private void Delete(FolderItem item, CompareSide side)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = item.GetPath(side);
        Try(path, () =>
        {
            ThrowIfCompared(path);
            if (FileDetails.Read(path) is not { } now)
            {
                Removed(item, side, 0); // Someone else was faster.
            }
            else if (now.IsLink != item.GetDetails(side).IsLink)
            {
                throw new IOException(Changed);
            }
            else if (item is FolderNode folder)
            {
                if (IsUnchanged(folder, side, path)) AddRecycled(item, side, path);
                else DeleteContents(folder, side, path);
            }
            else if (!IsUnchanged(now, item.GetDetails(side)))
            {
                throw new IOException(Changed);
            }
            else if (item.IsLink)
            {
                // Remove the link itself and never what it points to.
                GetTarget(side).DeleteFile(path, now, cancellationToken);
                undo?.Lost(path);
                Removed(item, side, 1);
            }
            else
            {
                AddRecycled(item, side, path);
            }
        });
    }

    /// <summary>True if a folder on disk contains exactly what the user saw, so that it can go as a whole.</summary>
    private static bool IsUnchanged(FolderNode folder, CompareSide side, string path)
    {
        var expected = folder.Children.Where(child => child.Exists(side)).ToDictionary(child => child.GetName(side)!, StringComparer.Ordinal);
        foreach (var info in new DirectoryInfo(path).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
        {
            if (!expected.Remove(info.Name, out var child)) return false;
            var (now, before) = (FileDetails.From(info), child.GetDetails(side));
            if (now.IsLink || before.IsLink) return false;
            bool isUnchanged = child is FolderNode subfolder
                ? info is DirectoryInfo && IsUnchanged(subfolder, side, info.FullName)
                : info is FileInfo && now.Size == before.Size && now.ModifiedTicks == before.ModifiedTicks;
            if (!isUnchanged) return false;
        }

        return expected.Count == 0;
    }

    /// <summary>Deletes only what the user saw, and the folder itself only if it is empty then.</summary>
    private void DeleteContents(FolderNode folder, CompareSide side, string path)
    {
        foreach (var child in folder.Children.Where(child => child.Exists(side))) Delete(child, side);
        FlushRecycled();
        if (Directory.EnumerateFileSystemEntries(path).Any())
        {
            throw new IOException(FolderWasKept);
        }

        Directory.Delete(path, recursive: false);
        undo?.DeletedFolder(path, folder.GetDetails(side), null, UndoPhase.Delete);
        Removed(folder, side, 0); // Its files have been counted one by one.
    }

    /// <summary>
    /// Deletes items where there is no Recycle Bin, or because there is a copy of them now. Only what the user saw, and
    /// folders only if they are empty then.
    /// </summary>
    /// <param name="moved">What has been copied, or null if the items are deleted for good.</param>
    private void DeleteForGood(IEnumerable<FolderItem> items, ChangeableFolder target, MovedItems? moved = null)
    {
        var side = target.Side;
        var queue = new WorkQueue(target.ParallelCopies, cancellationToken);
        foreach (var item in items)
        {
            queue.Add(() => Try(item.GetPath(side), () =>
            {
                ThrowIfCompared(item.GetPath(side));
                Delete(item, target.ReadDetails(item.GetPath(side), cancellationToken), null);
            }));
        }

        queue.Run();

        void Delete(FolderItem item, FileDetails? now, HalfDeleted? parent)
        {
            if (moved?.CanDelete(item) == false)
            {
                if (parent is not null) parent.IsKept = true;
                Finish(parent);
                return;
            }

            string path = item.GetPath(side);
            HalfDeleted? folder = null;
            Try(path, () => folder = Start(item, path, now, parent));
            if (folder is null) Finish(parent);
        }

        // Returns a folder if something in it has to be deleted first.
        HalfDeleted? Start(FolderItem item, string path, FileDetails? now, HalfDeleted? parent)
        {
            if (now is not { } details)
            {
                Removed(item, side, 0); // Someone else was faster, or it was moved as a whole.
                if (moved is not null && item is not FolderNode) Interlocked.Increment(ref _moved);
            }
            else if (item is FolderNode node)
            {
                if (details.IsLink || !details.Attributes.HasFlag(FileAttributes.Directory)) throw new IOException(Changed);

                // One look at the whole folder is much faster than one at every file.
                var current = target.ListAll(path, cancellationToken).ToDictionary(entry => entry.Name, StringComparer.Ordinal);
                var children = node.Children.Where(child => child.Exists(side)).ToList();
                var folder = new HalfDeleted(node, path, parent) { Remaining = children.Count };
                foreach (var child in children)
                {
                    FileDetails? childNow = current.TryGetValue(child.GetName(side)!, out var entry) ? entry.Details : null;
                    queue.Add(() => Delete(child, childNow, folder));
                }

                if (children.Count > 0) return folder;
                DeleteFolder(folder);
            }
            else
            {
                if (!IsUnchanged(details, item.GetDetails(side))) throw new IOException(Changed);
                if (moved is null)
                {
                    DeleteFile(path, details);
                }
                else
                {
                    DeleteOriginal(target, path, details, moved, item);
                    Interlocked.Increment(ref _moved);
                }

                Removed(item, side, moved is null ? 1 : 0);
            }

            return null;
        }

        void DeleteFile(string path, FileDetails details)
        {
            if (undo is null || details.IsLink)
            {
                target.DeleteFile(path, details, cancellationToken);
                undo?.Lost(path);
                return;
            }

            KeptFile old;
            if (undo.CanTakeFrom(path))
            {
                old = undo.Reserve(details);
                target.Move(path, undo.GetPath(old));
            }
            else
            {
                old = undo.Keep(target, path, details, AdvanceMore, cancellationToken);
                target.DeleteFile(path, details, cancellationToken);
            }

            undo.Deleted(path, old);
        }

        // The last item of a folder takes the folder with it.
        void Finish(HalfDeleted? folder)
        {
            for (; folder is not null && Interlocked.Decrement(ref folder.Remaining) == 0; folder = folder.Parent)
            {
                var empty = folder;
                if (!empty.IsKept) Try(empty.Path, () => DeleteFolder(empty));
                else if (empty.Parent is { } parent) parent.IsKept = true;
            }
        }

        void DeleteFolder(HalfDeleted folder)
        {
            int? mode = undo is null ? null : target.ReadMode(folder.Path, cancellationToken);
            try
            {
                target.DeleteFolder(folder.Path, cancellationToken);
            }
            catch (IOException) when (target.ListAll(folder.Path, cancellationToken).Any())
            {
                throw new IOException(FolderWasKept);
            }

            undo?.DeletedFolder(folder.Path, folder.Node.GetDetails(side), mode, moved is null ? UndoPhase.Delete : UndoPhase.DeleteOriginals);
            Removed(folder.Node, side, 0); // Its files have been counted one by one.
        }
    }

    private void AddRecycled(FolderItem item, CompareSide side, string path)
    {
        _toRecycle.Add((item, side, path));
        if (_toRecycle.Count >= DeleteBatch) FlushRecycled();
    }

    private void FlushRecycled()
    {
        if (_toRecycle.Count == 0) return;
        cancellationToken.ThrowIfCancellationRequested();
        var batch = _toRecycle.ToList();
        _toRecycle.Clear();
        string? error = null;
        var time = DateTime.UtcNow;
        try
        {
            recycleBin.Recycle([.. batch.Select(entry => entry.Path)]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            error = e.Message;
        }

        foreach (var (item, side, path) in batch)
        {
            if (Path.Exists(path))
            {
                _problems.Enqueue(new PlanProblem(path, error ?? "The item could not be moved to the Recycle Bin."));
                continue;
            }

            int count = CountFiles(item, side);
            undo?.Recycled(path, time, item is FolderNode, count);
            Removed(item, side, count, withContents: true);
        }
    }

    private static int CountFiles(FolderItem item, CompareSide side) => item is FolderNode folder
        ? FolderCompareSession.EnumerateItems(folder).Count(child => child is not FolderNode && child.Exists(side))
        : 1;

    /// <param name="withContents">True if everything in a folder went at the same time, and nobody has been told about that.</param>
    private void Removed(FolderItem item, CompareSide side, int files, bool withContents = false)
    {
        Interlocked.Add(ref _deleted, files);
        _changes.Enqueue(new Change(item, side, null, default, false));
        if (withContents || (item is not FolderNode && files > 0)) Announce(FileActionKind.Delete, item, side);
        else if (item is FolderNode) done?.Invoke(new FileChange(FileActionKind.Delete, item.GetPath(side), false, 0));
        if (files > 0) progress?.Report(Math.Min(1, (double)Interlocked.Add(ref _done, files * FileCost) / _total));
    }

    private void Announce(FileActionKind kind, FolderItem item, CompareSide side)
    {
        if (done is null) return;
        foreach (var change in FileChange.Create(kind, item, side)) done(change);
    }

    private void Try(string path, Action action)
    {
        try
        {
            action();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            _problems.Enqueue(new PlanProblem(path, e.Message));

            // Windows: ERROR_HANDLE_DISK_FULL, ERROR_DISK_FULL. Linux: ENOSPC.
            if ((e.HResult & 0xFFFF) is 39 or 112 or 28) _isDiskFull = true;
        }
    }
}
