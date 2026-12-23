using System.Collections.Concurrent;

namespace ICompare.Core.Folders;

/// <summary>What changed in a comparison.</summary>
public enum FolderChange
{
    /// <summary>Items have another status, but they are the same items.</summary>
    Statuses,

    /// <summary>Items were added, removed or renamed.</summary>
    Items,
}

/// <summary>
/// Two compared folders. Methods must be called from one thread at a time; the slow ones work in the
/// background and change the items only on the thread that called them.
/// </summary>
public sealed class FolderCompareSession
{
    private static readonly TimeSpan UpdateInterval = TimeSpan.FromMilliseconds(200);

    private FolderCompareSession(FolderNode root, FolderCompareOptions options)
    {
        Root = root;
        Options = options;
    }

    public event EventHandler<FolderChange>? Changed;

    /// <summary>The two compared folders.</summary>
    public FolderNode Root { get; }

    public FolderCompareOptions Options { get; }

    /// <summary>Lists both folders. Files whose contents matter are left <see cref="ItemStatus.Pending"/>.</summary>
    /// <param name="progress">Receives the number of items found so far.</param>
    public static async Task<FolderCompareSession> OpenAsync(
        string left, string right, FolderCompareOptions options, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        left = Path.GetFullPath(left);
        right = Path.GetFullPath(right);
        var root = await Task.Run(() => FolderScanner.Scan(left, right, options, progress, cancellationToken), cancellationToken);
        return new FolderCompareSession(root, options);
    }

    /// <summary>Reads the files that are still pending, and updates their status bit by bit.</summary>
    /// <param name="progress">Receives the finished part, by bytes.</param>
    public Task CompareContentsAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
        CompareContentsAsync(EnumerateItems(Root).Where(item => item is not FolderNode && item.Status == ItemStatus.Pending).ToList(), progress, cancellationToken);

    /// <summary>Looks at some files again, for example after they were edited.</summary>
    public async Task RefreshAsync(IReadOnlyCollection<FolderItem> files, CancellationToken cancellationToken = default)
    {
        var details = await Task.Run(() => files.Select(file => (File: file, Left: Read(file, CompareSide.Left), Right: Read(file, CompareSide.Right))).ToList(), cancellationToken);
        var changed = new List<FolderItem>();
        foreach (var (file, left, right) in details)
        {
            // Files that appeared or vanished need a new comparison, because they can change the folders around them.
            if (left is null != file.LeftName is null || right is null != file.RightName is null) continue;
            if ((left ?? default) == file.Left && (right ?? default) == file.Right) continue;
            if (left is { } l) file.Left = l;
            if (right is { } r) file.Right = r;
            file.Problem = null;
            file.Parent!.SetStatus(file, FolderScanner.JudgeFile(file, Options));
            changed.Add(file);
        }

        if (changed.Count == 0) return;
        Changed?.Invoke(this, FolderChange.Statuses);
        await CompareContentsAsync(changed.Where(file => file.Status == ItemStatus.Pending).ToList(), null, cancellationToken);

        static FileDetails? Read(FolderItem file, CompareSide side)
        {
            try
            {
                return FileDetails.Read(file.GetPath(side));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// True if one folder is the other one or lies inside it. Copying would then feed on its own results, and
    /// deleting would hit both sides, so <see cref="RunAsync"/> refuses to do anything.
    /// </summary>
    public bool IsOverlapping
    {
        get
        {
            string left = Resolve(Root.LeftName!), right = Resolve(Root.RightName!);
            return left.StartsWith(right, StringComparison.OrdinalIgnoreCase) || right.StartsWith(left, StringComparison.OrdinalIgnoreCase);

            static string Resolve(string path)
            {
                string target = Directory.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
                return Path.TrimEndingDirectorySeparator(target) + Path.DirectorySeparatorChar;
            }
        }
    }

    /// <summary>
    /// Carries out a plan and updates the items. Cancelling keeps what has been done so far. Problems with
    /// single files do not stop the others.
    /// </summary>
    /// <exception cref="InvalidOperationException">The folders overlap.</exception>
    public async Task<PlanResult> RunAsync(
        FolderPlan plan, IRecycleBin recycleBin, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        if (IsOverlapping) throw new InvalidOperationException("One of the folders is inside the other one.");
        var runner = new PlanRunner(recycleBin, progress, cancellationToken);
        var result = await Task.Run(() => runner.Run(plan), CancellationToken.None);

        foreach (var change in runner.Changes)
        {
            if (change.Name is null)
            {
                Remove(change.Item, change.Side);
                continue;
            }

            change.Item.Set(change.Side, change.Name, change.Details);
            if (change.IsCopy) (change.Item.Status, change.Item.Problem) = (ItemStatus.Same, null);
        }

        var folders = EnumerateItems(Root).OfType<FolderNode>().Prepend(Root).ToList();
        foreach (var folder in folders)
        {
            if (folder.Children.Any(IsGone)) folder.Children = folder.Children.Where(child => !IsGone(child)).ToArray();
        }

        FolderScanner.Summarize(EnumerateItems(Root).OfType<FolderNode>().Prepend(Root), new NameFilter(Options.Filter).HasIncludes);
        Changed?.Invoke(this, FolderChange.Items);
        return result;

        static bool IsGone(FolderItem item) => item.LeftName is null && item.RightName is null;

        static void Remove(FolderItem item, CompareSide side)
        {
            item.Set(side, null, default);
            if (item is not FolderNode folder) item.Status = side == CompareSide.Left ? ItemStatus.RightOnly : ItemStatus.LeftOnly;
            else foreach (var child in folder.Children) Remove(child, side);
        }
    }

    /// <summary>Everything below a folder, each folder before its contents.</summary>
    public static IEnumerable<FolderItem> EnumerateItems(FolderNode folder)
    {
        var stack = new Stack<FolderItem>(folder.Children.Reverse());
        while (stack.TryPop(out var item))
        {
            yield return item;
            if (item is not FolderNode subfolder) continue;
            for (int i = subfolder.Children.Count - 1; i >= 0; i--) stack.Push(subfolder.Children[i]);
        }
    }

    private async Task CompareContentsAsync(List<FolderItem> files, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (files.Count == 0) return;
        long total = files.Sum(file => file.Left.Size), done = 0;
        var results = new ConcurrentQueue<(FolderItem File, ItemStatus Status, string? Problem)>();
        var work = Task.Run(() => Parallel.ForEach(
            Partitioner.Create(files, EnumerablePartitionerOptions.NoBuffering),
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8) },
            file => results.Enqueue(Compare(file))), cancellationToken);

        while (!work.IsCompleted)
        {
            await Task.WhenAny(work, Task.Delay(UpdateInterval, CancellationToken.None));
            Apply();
        }

        Apply();
        await work;

        void Apply()
        {
            bool any = false;
            while (results.TryDequeue(out var result))
            {
                result.File.Problem = result.Problem;
                result.File.Parent!.SetStatus(result.File, result.Status);
                any = true;
            }

            progress?.Report(total == 0 ? 1 : Math.Min(1, (double)Interlocked.Read(ref done) / total));
            if (any) Changed?.Invoke(this, FolderChange.Statuses);
        }

        (FolderItem, ItemStatus, string?) Compare(FolderItem file)
        {
            long read = 0;
            try
            {
                bool isEqual = ContentComparer.AreEqual(file.GetPath(CompareSide.Left), file.GetPath(CompareSide.Right), Count, cancellationToken);
                return (file, isEqual ? ItemStatus.Same : FolderCompareOptions.JudgeDates(file.Left, file.Right), null);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return (file, ItemStatus.Unreadable, e.Message);
            }
            finally
            {
                // Files that differ early count as a whole.
                Interlocked.Add(ref done, file.Left.Size - read);
            }

            void Count(long bytes)
            {
                read += bytes;
                Interlocked.Add(ref done, bytes);
            }
        }
    }
}
