using System.Collections.Concurrent;

namespace ICompare.Core.Folders;

/// <summary>Moves items to the Recycle Bin.</summary>
public interface IRecycleBin
{
    /// <summary>False if files in this folder can only be deleted for good, as on network drives.</summary>
    bool IsAvailable(string folder);

    /// <summary>Items that cannot be moved are left where they are; the caller checks what is gone.</summary>
    void Recycle(IReadOnlyList<string> paths);
}

/// <summary>A file that could not be copied or deleted.</summary>
public readonly record struct PlanProblem(string Path, string Message);

/// <summary>What was done of a plan.</summary>
public sealed record PlanResult(int Copied, int Deleted, IReadOnlyList<PlanProblem> Problems, bool WasCancelled);

/// <summary>
/// Carries out a plan. Every file is checked right before it is touched: if it is not what the user saw in the
/// comparison, it is left alone and reported.
/// </summary>
internal sealed class PlanRunner(
    FolderSource left, FolderSource right, IRecycleBin recycleBin, IProgress<double>? progress, CancellationToken cancellationToken)
{
    private const string InTheWay = "with the same name is in the way.";
    private const string Changed = "The file was changed after the comparison. Compare again before you copy or delete it.";
    private const int SmallFile = 1024 * 1024;
    private const int ParallelCopies = 8;
    private const int DeleteBatch = 200;

    // Even an empty file takes time, so it counts like this many bytes in the progress.
    private const long FileCost = 64 * 1024;

    /// <summary>A side of an item as it is now. No name means that it is gone.</summary>
    public readonly record struct Change(FolderItem Item, CompareSide Side, string? Name, FileDetails Details, bool IsCopy);

    private readonly ConcurrentQueue<Change> _changes = new();
    private readonly ConcurrentQueue<PlanProblem> _problems = new();
    private readonly List<(FolderItem Item, CompareSide Side, string Path)> _toRecycle = [];

    // Folders that could not be created. Nothing may be written there, whatever is in their place.
    private readonly HashSet<FolderNode> _blocked = [];
    private long _total;
    private long _done;
    private int _copied;
    private int _deleted;
    private int _notTried;
    private volatile bool _isDiskFull;

    public IEnumerable<Change> Changes => _changes;

    public PlanResult Run(FolderPlan plan)
    {
        _total = plan.CopySize + (plan.CopyCount + plan.DeleteCount) * FileCost;
        bool wasCancelled = false;
        try
        {
            // Deleting comes first, because a folder can be in the way of a file with the same name.
            foreach (var action in plan.Actions.Where(action => action.Kind == FileActionKind.Delete)) Delete(action.Item, action.Target);
            FlushRecycled();
            foreach (var action in plan.Actions.Where(action => action.Kind == FileActionKind.CreateFolder)) CreateFolder((FolderNode)action.Item, action.Target);

            // An archive that has to be unpacked from start to end hands out its files in its own order.
            var inOrder = plan.Actions.Where(action => action.Kind == FileActionKind.Copy).ToLookup(action => GetSource(action.Target).ReadsInOrder);
            foreach (var side in inOrder[true].GroupBy(action => action.Target)) CopyInOrder([.. side]);

            // Many small files are faster at the same time, but large ones would only slow each other down.
            var copies = inOrder[false].ToLookup(action => GetSourceDetails(action).Size <= SmallFile);
            Parallel.ForEach(
                Partitioner.Create(copies[true], EnumerablePartitionerOptions.NoBuffering),
                new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = ParallelCopies },
                action => Copy(action));
            foreach (var action in copies[false]) Copy(action);
            if (_notTried > 0) _problems.Enqueue(new PlanProblem("", $"The drive is full, so {_notTried:N0} more files were not copied."));
        }
        catch (OperationCanceledException)
        {
            wasCancelled = true;
        }

        return new PlanResult(_copied, _deleted, [.. _problems.OrderBy(problem => problem.Path, StringComparer.OrdinalIgnoreCase)], wasCancelled);
    }

    private static CompareSide Opposite(CompareSide side) => side == CompareSide.Left ? CompareSide.Right : CompareSide.Left;

    /// <summary>Where files for a side come from.</summary>
    private FolderSource GetSource(CompareSide target) => target == CompareSide.Left ? right : left;

    private static FileDetails GetSourceDetails(FileAction action) => action.Item.GetDetails(Opposite(action.Target));

    private static bool IsUnchanged(string path, FileDetails expected) => IsUnchanged(FileDetails.Read(path), expected);

    private static bool IsUnchanged(FileDetails? current, FileDetails expected) =>
        current is { } now && now.Size == expected.Size && now.ModifiedTicks == expected.ModifiedTicks && now.IsLink == expected.IsLink;

    /// <summary>An archive can be in the folder that it is compared with, and must not be lost while it is needed.</summary>
    private void ThrowIfCompared(string path)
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
        _blocked.Add(folder);
        Try(path, () =>
        {
            ThrowIfBlocked(folder.Parent);

            // Going on through a link would write files to a place that the user has not seen.
            if (FileDetails.Read(path) is { } existing && (existing.IsLink || !existing.Attributes.HasFlag(FileAttributes.Directory)))
            {
                throw new IOException($"A {(existing.IsLink ? "link" : "file")} {InTheWay}");
            }

            Directory.CreateDirectory(path);
            _changes.Enqueue(new Change(folder, side, folder.Name, FileDetails.From(new DirectoryInfo(path)), false));
            _blocked.Remove(folder);
        });
    }

    private void ThrowIfBlocked(FolderNode? folder)
    {
        for (; folder is not null; folder = folder.Parent)
        {
            if (_blocked.Contains(folder)) throw new IOException("Its folder could not be created.");
        }
    }

    private void CopyInOrder(List<FileAction> actions)
    {
        var source = (ArchiveFolder)GetSource(actions[0].Target);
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
        var source = GetSource(side);
        string target = item.GetPath(side);
        long reported = 0;
        Try(target, () =>
        {
            bool replaces = item.Exists(side);
            ThrowIfCompared(target);
            ThrowIfBlocked(item.Parent);
            if (!IsUnchanged(source.ReadDetails(item), GetSourceDetails(action))) throw new IOException(Changed);
            if (replaces && !IsUnchanged(target, item.GetDetails(side))) throw new IOException(Changed);

            // Also the case if names in an archive differ only in upper and lower case, which is the same file for Windows.
            if (!replaces && FileDetails.Read(target) is not null) throw new IOException($"Another file {InTheWay}");

            // Copy next to the target and swap it in at the end, so that a failure never leaves half a file.
            string temporary = Path.Join(Path.GetDirectoryName(target), $".icompare-{Guid.NewGuid():N}.tmp");
            try
            {
                if (contents is null) source.Copy(item, temporary, Advance, cancellationToken);
                else ((ArchiveFolder)source).Copy(item, contents, temporary, Advance, cancellationToken);
                if (!IsUnchanged(source.ReadDetails(item), GetSourceDetails(action))) throw new IOException("The file was changed while it was being copied.");
                if (replaces) Replace(temporary, target);
                else File.Move(temporary, target, overwrite: false);
            }
            catch
            {
                DeleteTemporary(temporary);
                throw;
            }

            _changes.Enqueue(new Change(item, side, item.GetName(side) ?? item.Name, FileDetails.Read(target) ?? default, true));
            Interlocked.Increment(ref _copied);
        });
        Advance(GetSourceDetails(action).Size + FileCost - reported);

        void Advance(long bytes)
        {
            reported += bytes;
            progress?.Report(Math.Min(1, (double)Interlocked.Add(ref _done, bytes) / _total));
        }
    }

    /// <summary>Replaces a file even if it is read-only, because the user has already agreed to it.</summary>
    private static void Replace(string temporary, string target)
    {
        var attributes = File.GetAttributes(target);
        bool isReadOnly = attributes.HasFlag(FileAttributes.ReadOnly);
        if (isReadOnly) File.SetAttributes(target, attributes & ~FileAttributes.ReadOnly);
        try
        {
            FileReplacer.Replace(temporary, target);
        }
        catch
        {
            if (isReadOnly && File.Exists(target)) File.SetAttributes(target, attributes);
            throw;
        }
    }

    private static void DeleteTemporary(string path)
    {
        try
        {
            if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The first error is the one to report.
        }
    }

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
            else if (!IsUnchanged(path, item.GetDetails(side)))
            {
                throw new IOException(Changed);
            }
            else if (item.IsLink)
            {
                // Remove the link itself and never what it points to.
                if (item.GetDetails(side).Attributes.HasFlag(FileAttributes.Directory)) Directory.Delete(path, recursive: false);
                else File.Delete(path);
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
            throw new IOException("The folder was kept, because it contains items that were not part of the comparison or could not be deleted.");
        }

        Directory.Delete(path, recursive: false);
        Removed(folder, side, 0); // Its files have been counted one by one.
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
            if (Path.Exists(path)) _problems.Enqueue(new PlanProblem(path, error ?? "The item could not be moved to the Recycle Bin."));
            else Removed(item, side, CountFiles(item, side));
        }
    }

    private static int CountFiles(FolderItem item, CompareSide side) => item is FolderNode folder
        ? FolderCompareSession.EnumerateItems(folder).Count(child => child is not FolderNode && child.Exists(side))
        : 1;

    private void Removed(FolderItem item, CompareSide side, int files)
    {
        _deleted += files;
        _changes.Enqueue(new Change(item, side, null, default, false));
        if (files > 0) progress?.Report(Math.Min(1, (double)Interlocked.Add(ref _done, files * FileCost) / _total));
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
