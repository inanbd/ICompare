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
public sealed partial class FolderCompareSession
{
    private static readonly TimeSpan UpdateInterval = TimeSpan.FromMilliseconds(200);

    private readonly FolderSource _left;
    private readonly FolderSource _right;

    private FolderCompareSession(FolderNode root, FolderSource left, FolderSource right, FolderCompareOptions options)
    {
        (_left, _right) = (left, right);
        Root = root;
        Options = options;
    }

    public event EventHandler<FolderChange>? Changed;

    /// <summary>The two compared folders.</summary>
    public FolderNode Root { get; }

    /// <summary>These change when the user ignores or aligns items.</summary>
    public FolderCompareOptions Options { get; private set; }

    /// <summary>Lists both folders. Files whose contents matter are left <see cref="ItemStatus.Pending"/>.</summary>
    /// <param name="left">A folder, an archive, a folder in an archive or on a server, or <see cref="Text.NoFile"/>.</param>
    /// <param name="progress">Receives the number of items found so far.</param>
    public static async Task<FolderCompareSession> OpenAsync(
        string left, string right, FolderCompareOptions options, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        return await Task.Run(
            () =>
            {
                var leftSource = FolderSource.Open(CompareSide.Left, left, cancellationToken);
                var rightSource = FolderSource.Open(CompareSide.Right, right, cancellationToken);
                var root = FolderScanner.Scan(leftSource, rightSource, options, progress, cancellationToken);
                return new FolderCompareSession(root, leftSource, rightSource, options);
            },
            cancellationToken);
    }

    /// <summary>False if files on a side can only be read, because it is an archive or does not exist.</summary>
    public bool CanChange(CompareSide side) => GetSource(side) is ChangeableFolder;

    /// <summary>Which kind of archive a side is, or "" for a folder.</summary>
    public string GetDescription(CompareSide side) => GetSource(side).Description;

    /// <summary>Reads the files that are still pending, and updates their status bit by bit.</summary>
    /// <param name="progress">Receives the finished part, by bytes.</param>
    public Task CompareContentsAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
        ReadPendingAsync(EnumerateItems(Root), progress, cancellationToken);

    /// <summary>Looks at some files again, for example after they were edited.</summary>
    public async Task RefreshAsync(IReadOnlyCollection<FolderItem> files, CancellationToken cancellationToken = default)
    {
        var details = await Task.Run(() => files.Select(file => (File: file, Left: Read(file, _left), Right: Read(file, _right))).ToList(), cancellationToken);
        var changed = new List<FolderItem>();
        foreach (var (file, left, right) in details)
        {
            // Files that appeared or vanished need a new comparison, because they can change the folders around them.
            if (left is null != file.LeftName is null || right is null != file.RightName is null) continue;
            if ((left ?? default) == file.Left && (right ?? default) == file.Right) continue;
            if (left is { } l) file.Left = l;
            if (right is { } r) file.Right = r;
            file.Problem = null;
            file.Parent!.SetStatus(file, FolderScanner.JudgeFile(file, _left, _right, Options, cancellationToken));
            changed.Add(file);
        }

        if (changed.Count == 0) return;
        Changed?.Invoke(this, FolderChange.Statuses);
        await ReadPendingAsync(changed, null, cancellationToken);

        FileDetails? Read(FolderItem file, FolderSource source)
        {
            try
            {
                return file.Exists(source.Side) ? source.ReadDetails(file, cancellationToken) : null;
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
            if (_left is ServerFolder { Location: var one } && _right is ServerFolder { Location: var other })
            {
                return one.Server == other.Server && (IsInside(one.Path, other.Path) || IsInside(other.Path, one.Path));
            }

            if (_left is not DiskFolder || _right is not DiskFolder) return false;
            string left = Resolve(Root.LeftName!), right = Resolve(Root.RightName!);
            return left.StartsWith(right, StringComparison.OrdinalIgnoreCase) || right.StartsWith(left, StringComparison.OrdinalIgnoreCase);

            static bool IsInside(string path, string folder) => (path.TrimEnd('/') + "/").StartsWith(folder.TrimEnd('/') + "/", StringComparison.Ordinal);
        }
    }

    /// <summary>The real path of a folder on disk, with a separator at the end.</summary>
    private static string Resolve(string path)
    {
        // Windows cannot look for the target of a whole drive or share, so ask first if there is one.
        var folder = new DirectoryInfo(path);
        string target = folder.LinkTarget is null ? path : folder.ResolveLinkTarget(returnFinalTarget: true)!.FullName;
        return Path.TrimEndingDirectorySeparator(target) + Path.DirectorySeparatorChar;
    }

    /// <summary>
    /// Carries out a plan and updates the items. Cancelling keeps what has been done so far. Problems with
    /// single files do not stop the others.
    /// </summary>
    /// <exception cref="InvalidOperationException">The folders overlap, or the plan would change an archive.</exception>
    public async Task<PlanResult> RunAsync(
        FolderPlan plan, IRecycleBin recycleBin, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        if (IsOverlapping) throw new InvalidOperationException("One of the folders is inside the other one.");
        var from = plan.Moved.Count == 0 ? null : GetSource(plan.MovedTo == CompareSide.Left ? CompareSide.Right : CompareSide.Left);
        bool isReadOnly = from is not null && (from is PickedItems picked ? picked.Source : from) is not ChangeableFolder;
        if (isReadOnly || plan.Actions.Any(action => !CanChange(action.Target))) throw new InvalidOperationException("Archives cannot be changed.");
        var runner = new PlanRunner(_left, _right, recycleBin, progress, cancellationToken);
        var result = await Task.Run(() => runner.Run(plan), CancellationToken.None);

        foreach (var change in runner.Changes)
        {
            if (change.Name is null)
            {
                Remove(change.Item, change.Side);
                continue;
            }

            change.Item.Set(change.Side, change.Name, change.Details);
            if (change.IsCopy) (change.Item.Status, change.Item.Problem) = (change.Item.IsIgnored ? ItemStatus.Ignored : ItemStatus.Same, null);
        }

        TakeOutGone();
        return result;

        static void Remove(FolderItem item, CompareSide side)
        {
            item.Set(side, null, default);
            if (item is FolderNode folder) foreach (var child in folder.Children) Remove(child, side);
            else if (!item.IsIgnored) item.Status = side == CompareSide.Left ? ItemStatus.RightOnly : ItemStatus.LeftOnly;
        }
    }

    /// <summary>Takes out items that are on neither side any more.</summary>
    private void TakeOutGone()
    {
        foreach (var folder in EnumerateItems(Root).OfType<FolderNode>().Prepend(Root).ToList())
        {
            if (folder.Children.Any(IsGone)) folder.Children = folder.Children.Where(child => !IsGone(child)).ToArray();
        }

        OnItemsChanged();

        static bool IsGone(FolderItem item) => item.LeftName is null && item.RightName is null;
    }

    private void OnItemsChanged()
    {
        FolderScanner.Summarize(EnumerateItems(Root).OfType<FolderNode>().Prepend(Root), new NameFilter(Options.Filter).HasIncludes);
        Changed?.Invoke(this, FolderChange.Items);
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

    private FolderSource GetSource(CompareSide side) => side == CompareSide.Left ? _left : _right;

    private async Task ReadPendingAsync(IEnumerable<FolderItem> items, IProgress<double>? progress, CancellationToken cancellationToken, FolderCompareOptions? options = null)
    {
        var files = items.Where(item => item is not FolderNode && item.Status == ItemStatus.Pending).ToList();
        if (files.Count == 0) return;
        var results = new ConcurrentQueue<(FolderItem File, ItemStatus Status, string? Problem)>();
        var check = new ContentCheck(_left, _right, options ?? Options, (file, status, problem) => results.Enqueue((file, status, problem)), cancellationToken);
        var work = Task.Run(() => check.Run(files), cancellationToken);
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

            progress?.Report(check.Progress);
            if (any) Changed?.Invoke(this, FolderChange.Statuses);
        }
    }
}
