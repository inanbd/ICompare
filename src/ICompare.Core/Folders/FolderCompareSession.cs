using System.Collections.Concurrent;

namespace ICompare.Core.Folders;

/// <summary>What changed in a comparison.</summary>
public enum FolderChange
{
    /// <summary>Items have another status, but they are the same items.</summary>
    Statuses,

    /// <summary>Items were added, removed or renamed, or have other dates.</summary>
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

    internal FolderCompareSession(FolderNode root, FolderSource left, FolderSource right, FolderCompareOptions options)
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
                var all = options with { SourceFilters = [.. new[] { leftSource.Filter, rightSource.Filter }.Where(filter => filter.Length > 0)] };
                var root = FolderScanner.Scan(leftSource, rightSource, all, progress, cancellationToken);
                return new FolderCompareSession(root, leftSource, rightSource, all);
            },
            cancellationToken);
    }

    /// <summary>False if files on a side can only be read, because it is an archive or does not exist.</summary>
    public bool CanChange(CompareSide side) => GetSource(side) is ChangeableFolder;

    /// <summary>False if a side is a snapshot, which has no contents that could be shown or copied.</summary>
    public bool CanOpen(CompareSide side) => GetSource(side).CanOpen;

    /// <summary>Which kind of archive a side is, or "" for a folder.</summary>
    public string GetDescription(CompareSide side) => GetSource(side).Description;

    /// <summary>Where Windows finds a file, or null if it is on a server or in an archive.</summary>
    internal string? GetPathOnDisk(FolderItem file, CompareSide side) => GetSource(side).GetPathOnDisk(file);

    /// <summary>Reads the files that are still pending, and updates their status bit by bit.</summary>
    /// <param name="progress">Receives the finished part, by bytes.</param>
    public Task CompareContentsAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
        ReadPendingAsync(EnumerateItems(Root), progress, cancellationToken);

    /// <summary>Looks for mistakes in the JSON, XML, CSS, JavaScript and HTML files among some items and everything in them.</summary>
    /// <param name="progress">Receives the finished part, by bytes.</param>
    public Task<FolderCheckResult> FindProblemsAsync(
        IReadOnlyCollection<FolderItem> items, CompareSide side, IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => FolderCheck.Run(GetSource(side), WithContents(items), progress, cancellationToken), cancellationToken);

    /// <summary>Looks again at items that other programs may have changed, and at everything next to them if they did.</summary>
    public async Task RefreshAsync(IReadOnlyCollection<FolderItem> items, CancellationToken cancellationToken = default)
    {
        var folders = await Task.Run(() => items.Where(IsListed).Where(IsChanged).SelectMany(GetFolders).Distinct().ToList(), cancellationToken);
        if (folders.Count > 0) await RescanAsync(folders, Nothing, cancellationToken);

        // The item can have disappeared since it was opened.
        static bool IsListed(FolderItem item)
        {
            for (; item.Parent is { } folder; item = folder)
            {
                if (!folder.Children.Contains(item)) return false;
            }

            return true;
        }

        // Nobody can tell from outside if something in a folder is different.
        bool IsChanged(FolderItem item) => item is FolderNode || IsOther(item, _left) || IsOther(item, _right);

        bool IsOther(FolderItem file, FolderSource source)
        {
            try
            {
                return file.Exists(source.Side) && source.ReadDetails(file, cancellationToken) != file.GetDetails(source.Side);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        static IEnumerable<FolderNode> GetFolders(FolderItem item)
        {
            if (item.Parent is { } parent) yield return parent;
            if (item is FolderNode folder) yield return folder;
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
    /// <param name="undo">Writes down what is done, or null if it does not have to be undone.</param>
    /// <param name="done">Called for every file and folder as soon as it is finished, by many threads.</param>
    /// <exception cref="InvalidOperationException">The folders overlap, or the plan would change an archive.</exception>
    public async Task<PlanResult> RunAsync(
        FolderPlan plan, IRecycleBin recycleBin, IProgress<double>? progress = null, CancellationToken cancellationToken = default, UndoRecorder? undo = null, Action<FileChange>? done = null)
    {
        if (IsOverlapping) throw new InvalidOperationException("One of the folders is inside the other one.");
        var from = plan.Moved.Count == 0 ? null : GetSource(plan.MovedTo == CompareSide.Left ? CompareSide.Right : CompareSide.Left);
        bool isReadOnly = from is not null && (from is PickedItems picked ? picked.Source : from) is not ChangeableFolder;
        if (isReadOnly || plan.Actions.Any(action => !CanChange(action.Target))) throw new InvalidOperationException("Archives cannot be changed.");
        if (plan.Actions.Any(action => action.Kind == FileActionKind.Copy && !(action.Target == CompareSide.Left ? _right : _left).CanOpen))
            throw new InvalidOperationException(Snapshots.Snapshot.NoContents);
        var runner = new PlanRunner(_left, _right, recycleBin, undo, progress, cancellationToken, done);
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
        FolderScanner.Summarize(EnumerateItems(Root).OfType<FolderNode>().Prepend(Root), Options.WantsOnlySomeFiles);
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

    private async Task ReadPendingAsync(IEnumerable<FolderItem> items, IProgress<double>? progress, CancellationToken cancellationToken, ContentOptions? chosen = null)
    {
        var files = items.Where(item => item is not FolderNode && item.Status == ItemStatus.Pending).ToList();
        if (files.Count == 0) return;
        var results = new ConcurrentQueue<ContentCheck.Result>();
        var check = new ContentCheck(_left, _right, Options, chosen, results.Enqueue, cancellationToken);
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
                result.File.IsSameText = result.IsSameText;
                any = true;
            }

            progress?.Report(check.Progress);
            if (any) Changed?.Invoke(this, FolderChange.Statuses);
        }
    }
}
