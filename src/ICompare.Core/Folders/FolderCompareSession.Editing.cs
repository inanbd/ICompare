using System.Collections.Concurrent;
using System.Collections.Immutable;
using ICompare.Core.Servers;

namespace ICompare.Core.Folders;

/// <summary>Items that are about to be copied or moved to a folder that is not part of the comparison.</summary>
public sealed class FolderTransfer
{
    internal FolderTransfer(FolderCompareSession session, FolderPlan plan) => (Session, Plan) = (session, plan);

    /// <summary>What will be done, with the chosen folder as the right side.</summary>
    public FolderPlan Plan { get; }

    /// <summary>The full path of the chosen folder.</summary>
    public string Folder => Session.Root.RightName!;

    /// <summary>The chosen folder compared with the items.</summary>
    internal FolderCompareSession Session { get; }
}

/// <summary>What the user can do with single items, apart from copying them to the other side and deleting them.</summary>
public sealed partial class FolderCompareSession
{
    private static readonly IReadOnlySet<FolderItem> Nothing = new HashSet<FolderItem>();

    /// <summary>True if files on a side have the attributes of Windows, like read-only and hidden.</summary>
    public bool HasAttributes(CompareSide side) => GetSource(side) is DiskFolder;

    /// <summary>Items together with everything in them.</summary>
    public static IEnumerable<FolderItem> WithContents(IEnumerable<FolderItem> items) =>
        items.SelectMany(item => item is FolderNode folder ? EnumerateItems(folder).Prepend(item) : [item]);

    /// <summary>True for files with contents on both sides that the user cares about.</summary>
    public static bool HasContents(FolderItem item) => item is not FolderNode && item is { IsLink: false, IsIgnored: false, LeftName: not null, RightName: not null };

    /// <summary>Compares the contents of files that are on both sides, even if their sizes and dates are the same.</summary>
    public async Task<ContentSummary> CompareContentsAsync(
        IEnumerable<FolderItem> items, ContentOptions options, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var judge = Options with { Mode = FolderCompareMode.Contents };
        var files = WithContents(items).Where(HasContents).ToList();
        foreach (var file in files)
        {
            file.Problem = null;

            // Files of different sizes can still have the same text.
            file.Parent!.SetStatus(file, ItemStatus.Pending);
            if (options.Method != ContentMethod.Text) file.Parent.SetStatus(file, judge.Judge(file.Left, file.Right));
        }

        Changed?.Invoke(this, FolderChange.Statuses);
        await ReadPendingAsync(files, progress, cancellationToken, options);
        int same = files.Count(file => file.Status == ItemStatus.Same), sameText = files.Count(file => file.IsSameText), unreadable = files.Count(file => file.Status == ItemStatus.Unreadable);
        return new ContentSummary(same - sameText, sameText, files.Count - same - unreadable, unreadable);
    }

    /// <summary>Looks at items again, and at everything in them. Items that were added next to them appear too.</summary>
    public Task RescanAsync(IReadOnlyCollection<FolderItem> items, CancellationToken cancellationToken = default) =>
        RescanAsync(items.Where(item => item.Parent is not null).Select(item => item.Parent!).Distinct().ToList(), items.ToHashSet(), cancellationToken);

    /// <summary>Looks at files and folders again that something else has changed, wherever they are. Paths outside of the compared folders are left out.</summary>
    public Task RescanPathsAsync(IEnumerable<string> paths, CancellationToken cancellationToken = default)
    {
        var folders = new HashSet<FolderNode>();
        var renewed = new HashSet<FolderItem>();
        var children = new Dictionary<(FolderNode, CompareSide?), ILookup<string?, FolderItem>>();
        foreach (string path in paths)
        {
            foreach (var side in new[] { CompareSide.Left, CompareSide.Right }) Find(path, side);
        }

        // Everything in a renewed folder is read anyway, and it may not exist any more.
        return RescanAsync(folders.Where(folder => !IsRenewed(folder)).ToList(), renewed, cancellationToken);

        void Find(string path, CompareSide side)
        {
            string root = Root.GetPath(side);
            if (!FolderItem.Contains(root, path)) return;
            char[] separators = ServerPath.Is(root) ? ['/'] : ['/', '\\'];
            var folder = Root;
            string[] names = path[root.Length..].Split(separators, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < names.Length; i++)
            {
                var item = GetChildren(folder, side)[names[i]].OrderByDescending(child => child.GetName(side) == names[i]).FirstOrDefault();
                if (item is FolderNode subfolder && i < names.Length - 1)
                {
                    folder = subfolder;
                    continue;
                }

                // What is new on this side can belong to an item on the other one.
                folders.Add(folder);
                item ??= GetChildren(folder, null)[names[i]].FirstOrDefault();
                if (item is not null) renewed.Add(item);
                return;
            }
        }

        ILookup<string?, FolderItem> GetChildren(FolderNode folder, CompareSide? side)
        {
            if (children.TryGetValue((folder, side), out var known)) return known;
            return children[(folder, side)] = folder.Children.ToLookup(child => side is null ? child.Name : child.GetName(side.Value), StringComparer.OrdinalIgnoreCase);
        }

        bool IsRenewed(FolderItem? item)
        {
            for (; item is not null; item = item.Parent)
            {
                if (renewed.Contains(item)) return true;
            }

            return false;
        }
    }

    /// <summary>Gives an item another name on one side.</summary>
    /// <returns>The item as it is now, or null if the filter leaves it out. With the new name, it can belong to another one on the other side.</returns>
    public async Task<FolderItem?> RenameAsync(FolderItem item, CompareSide side, string name, CancellationToken cancellationToken = default, UndoRecorder? undo = null)
    {
        var folder = GetChangeable(side);
        string path = item.GetPath(side), newPath = FolderItem.JoinPath(item.Parent!.GetPath(side), name);
        await Task.Run(() =>
        {
            ThrowIfNotAllowed(name, newPath);
            PlanRunner.ThrowIfCompared(path, _left, _right);
            if (folder.ReadDetails(path, cancellationToken) is not { } details) throw new FileNotFoundException($"'{path}' does not exist any more.");

            // For Windows, a name that differs only in upper and lower case is the same file.
            bool isSameFile = folder is DiskFolder && string.Equals(name, item.GetName(side), StringComparison.OrdinalIgnoreCase) && OperatingSystem.IsWindows();
            if (!isSameFile) ThrowIfTaken(folder, name, newPath, cancellationToken);
            folder.Rename(path, newPath, details);
            undo?.Renamed(path, newPath, details.IsFolder());
        }, CancellationToken.None);
        await RescanAsync([item.Parent], Nothing, cancellationToken);
        return Find(item.Parent, side, name);
    }

    /// <summary>Creates a folder in another one that exists on that side.</summary>
    /// <returns>The new folder, or null if the filter leaves it out.</returns>
    public async Task<FolderItem?> CreateFolderAsync(FolderNode parent, CompareSide side, string name, CancellationToken cancellationToken = default, UndoRecorder? undo = null)
    {
        var folder = GetChangeable(side);
        string path = FolderItem.JoinPath(parent.GetPath(side), name);
        await Task.Run(() =>
        {
            ThrowIfNotAllowed(name, path);
            ThrowIfTaken(folder, name, path, cancellationToken);
            folder.CreateFolder(path, cancellationToken);
            undo?.CreatedFolder(path);
        }, CancellationToken.None);
        await RescanAsync([parent], Nothing, cancellationToken);
        return Find(parent, side, name);
    }

    /// <summary>Changes attributes like read-only. Only possible if <see cref="HasAttributes"/> is true.</summary>
    /// <param name="set">What the items will have.</param>
    /// <param name="cleared">What they will not have. The others stay as they are.</param>
    public Task<IReadOnlyList<PlanProblem>> SetAttributesAsync(
        IEnumerable<FolderItem> items, CompareSide side, FileAttributes set, FileAttributes cleared, CancellationToken cancellationToken = default, UndoRecorder? undo = null) =>
        ChangeAsync(items, side, (_, item, path, details) => File.SetAttributes(path, (details.Attributes | set) & ~cleared), cancellationToken, undo);

    /// <summary>Changes when items were modified.</summary>
    /// <param name="modifiedUtc">The new date, or null to take the one that each item has on the other side.</param>
    public Task<IReadOnlyList<PlanProblem>> SetDatesAsync(
        IEnumerable<FolderItem> items, CompareSide side, DateTime? modifiedUtc, CancellationToken cancellationToken = default, UndoRecorder? undo = null)
    {
        var other = side == CompareSide.Left ? CompareSide.Right : CompareSide.Left;
        return ChangeAsync(
            items.Where(item => modifiedUtc is not null || item.Exists(other)), side,
            (folder, item, path, details) => folder.SetModified(path, modifiedUtc ?? item.GetDetails(other).ModifiedUtc, details, cancellationToken), cancellationToken, undo);
    }

    /// <summary>Leaves items out of the results, or takes them in again. They stay in the list.</summary>
    /// <param name="items">Items that are not in an ignored folder.</param>
    public async Task SetIgnoredAsync(IReadOnlyCollection<FolderItem> items, bool isIgnored, CancellationToken cancellationToken = default)
    {
        var paths = items.Select(item => item.GetRelativePath());
        Options = Options with { Ignored = isIgnored ? Options.Ignored.Union(paths) : Options.Ignored.Except(paths) };
        var files = new List<FolderItem>();
        foreach (var item in WithContents(items))
        {
            // Something in it can be ignored for itself.
            item.IsIgnored = isIgnored || item.Parent!.IsIgnored || Options.Ignores(item);
            if (item is not FolderNode) files.Add(item);
        }

        var statuses = await Task.Run(() => files.ConvertAll(file => FolderScanner.JudgeFile(file, _left, _right, Options, cancellationToken)), cancellationToken);
        for (int i = 0; i < files.Count; i++) files[i].Status = statuses[i];
        OnItemsChanged();
        await ReadPendingAsync(files, null, cancellationToken);
    }

    /// <summary>Treats two items as the same one although their names are different.</summary>
    /// <param name="left">An item that is only on the left, or whose partner will be left alone.</param>
    /// <param name="right">An item of the same kind on the right, in the same folder.</param>
    public Task AlignAsync(FolderItem left, FolderItem right, CancellationToken cancellationToken = default)
    {
        if (!CanAlign(left, right)) throw new ArgumentException("The items cannot belong together.");
        Options = Options.Align(left.Parent!, new NamePair(left.LeftName!, right.RightName!), isPair: true);
        return RescanAsync([left.Parent!], Nothing, cancellationToken);
    }

    public static bool CanAlign(FolderItem left, FolderItem right) =>
        left.LeftName is not null && right.RightName is not null && left != right && left.Parent == right.Parent && left is FolderNode == right is FolderNode;

    /// <summary>True if an item is a pair only because the user said so.</summary>
    public bool IsAligned(FolderItem item) =>
        item is { LeftName: { } left, RightName: { } right, Parent: { } folder } && Options.GetAligned(folder).Contains(new NamePair(left, right));

    /// <summary>Takes two items apart that were aligned.</summary>
    public Task SeparateAsync(FolderItem pair, CancellationToken cancellationToken = default)
    {
        Options = Options.Align(pair.Parent!, new NamePair(pair.LeftName!, pair.RightName!), isPair: false);
        return RescanAsync([pair.Parent!], Nothing, cancellationToken);
    }

    /// <summary>Finds out what would happen if items were copied or moved to any folder. Nothing is changed yet.</summary>
    /// <param name="items">Items that exist on the given side and are not inside each other.</param>
    /// <exception cref="IOException">The items cannot go there.</exception>
    public Task<FolderTransfer> PrepareTransferAsync(
        IReadOnlyCollection<FolderItem> items, CompareSide side, string folder, bool isMove, CancellationToken cancellationToken = default) => Task.Run(() =>
        {
            var source = GetSource(side);
            if (FolderSource.Open(CompareSide.Right, folder, cancellationToken) is not ChangeableFolder target) throw new IOException("Files cannot be copied into an archive.");
            string? place = Locate(target, target.Path);
            foreach (var item in items)
            {
                if (Locate(source, item.Parent!.GetPath(side)) is not { } parent || place is null) break;
                var comparison = target is ServerFolder ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                if (string.Equals(place, parent, comparison)) throw new IOException($"'{item.GetName(side)}' is already in this folder.");
                if (item is FolderNode && place.StartsWith(Locate(source, item.GetPath(side))!, comparison)) throw new IOException($"'{item.GetName(side)}' cannot be copied into itself.");
            }

            var picked = new PickedItems(source, items);
            var options = new FolderCompareOptions { Mode = FolderCompareMode.SizeAndDate, SkipsRightOnly = true };
            var root = FolderScanner.Scan(picked, target, options, null, cancellationToken);
            var plan = isMove ? FolderPlan.Move(root.Children, CompareSide.Right) : FolderPlan.Copy(root.Children, CompareSide.Right);
            return new FolderTransfer(new FolderCompareSession(root, picked, target, options), plan);
        }, cancellationToken);

    /// <summary>Copies or moves items to a folder that is not part of the comparison.</summary>
    public async Task<PlanResult> RunAsync(
        FolderTransfer transfer, IRecycleBin recycleBin, IProgress<double>? progress = null, CancellationToken cancellationToken = default, UndoRecorder? undo = null)
    {
        var result = await transfer.Session.RunAsync(transfer.Plan, recycleBin, progress, cancellationToken, undo);
        if (transfer.Plan.Moved.Count > 0) TakeOutGone();
        return result;
    }

    private static FolderItem? Find(FolderNode folder, CompareSide side, string name) => folder.Children.FirstOrDefault(child => child.GetName(side) == name);

    private ChangeableFolder GetChangeable(CompareSide side) => GetSource(side) as ChangeableFolder ?? throw new InvalidOperationException("Archives cannot be changed.");

    /// <summary>The real place of a folder of a side, with a separator at the end. Null if it is in an archive.</summary>
    private static string? Locate(FolderSource source, string path) => source switch
    {
        DiskFolder => Resolve(source.Path) + (path.Length > source.Path.Length ? path[source.Path.Length..].TrimStart('\\', '/') + Path.DirectorySeparatorChar : ""),
        ServerFolder { Location: var (server, realPath) } => $"{server}{realPath.TrimEnd('/')}{path[source.Path.Length..].TrimEnd('/')}/",
        _ => null,
    };

    private static void ThrowIfNotAllowed(string name, string path)
    {
        if (ServerPath.Is(path) ? FileNames.IsValidOnServer(name) : FileNames.IsValid(name)) return;
        throw new IOException($"'{name}' cannot be a name for a file or folder.");
    }

    private static void ThrowIfTaken(ChangeableFolder folder, string name, string path, CancellationToken cancellationToken)
    {
        if (folder.ReadDetails(path, cancellationToken) is not null) throw new IOException($"There is already a file or folder with the name '{name}'.");
    }

    /// <summary>Changes details of items, and judges files again whose date is another one now.</summary>
    private async Task<IReadOnlyList<PlanProblem>> ChangeAsync(
        IEnumerable<FolderItem> items, CompareSide side, Action<ChangeableFolder, FolderItem, string, FileDetails> change, CancellationToken cancellationToken, UndoRecorder? undo)
    {
        var folder = GetChangeable(side);
        var changes = new ConcurrentQueue<(FolderItem Item, FileDetails Details)>();
        var problems = new ConcurrentQueue<PlanProblem>();
        var wanted = items.Where(item => item.Exists(side)).ToList();
        try
        {
            await Task.Run(() => WorkQueue.ForEach(wanted, folder.ParallelCopies, Change, cancellationToken), CancellationToken.None);
        }
        finally
        {
            var files = new List<FolderItem>();
            foreach (var (item, details) in changes)
            {
                bool isOther = item.GetDetails(side).GetStamp() != details.GetStamp();
                item.Set(side, item.GetName(side), details);
                if (item is FolderNode || !isOther) continue;
                item.Parent!.SetStatus(item, FolderScanner.JudgeFile(item, _left, _right, Options, CancellationToken.None));
                files.Add(item);
            }

            Changed?.Invoke(this, FolderChange.Items);
            await ReadPendingAsync(files, null, CancellationToken.None);
        }

        return [.. problems.OrderBy(problem => problem.Path, StringComparer.OrdinalIgnoreCase)];

        void Change(FolderItem item)
        {
            string path = item.GetPath(side);
            try
            {
                if (folder.ReadDetails(path, cancellationToken) is not { } details) throw new FileNotFoundException("It does not exist any more.");
                if (details.IsLink) throw new IOException("Links are left alone.");
                change(folder, item, path, details);
                var now = folder.ReadDetails(path, CancellationToken.None) ?? details;
                if (now != details) undo?.Changed(path, details, now);
                changes.Enqueue((item, now));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                problems.Enqueue(new PlanProblem(path, e.Message));
            }
        }
    }

    /// <summary>Lists folders again and takes over what is new. Items that are still there stay the same objects.</summary>
    /// <param name="renewed">Items of which everything is read again.</param>
    private async Task RescanAsync(IReadOnlyCollection<FolderNode> folders, IReadOnlySet<FolderItem> renewed, CancellationToken cancellationToken)
    {
        var results = await Task.Run(
            () => folders.Select(folder => (Old: folder, New: FolderScanner.Rescan(folder, _left, _right, Options, renewed, cancellationToken))).ToList(), cancellationToken);
        foreach (var (old, (current, kept)) in results) Merge(old, current, kept);
        OnItemsChanged();
        await ReadPendingAsync(folders.SelectMany(EnumerateItems), null, cancellationToken);
    }

    private static void Merge(FolderNode folder, FolderNode current, HashSet<FolderItem> kept)
    {
        // An item that has lost its partner or found one is still the same for the user.
        var byLeft = folder.Children.Where(child => child.LeftName is not null).ToLookup(child => (child is FolderNode, child.LeftName));
        var byRight = folder.Children.Where(child => child.RightName is not null).ToLookup(child => (child is FolderNode, child.RightName));
        var used = new HashSet<FolderItem>();
        folder.Problem = current.Problem;
        folder.Children = current.Children.Select(Take).ToArray();

        FolderItem Take(FolderItem item)
        {
            var known = byLeft[(item is FolderNode, item.LeftName)].FirstOrDefault(IsFree) ?? byRight[(item is FolderNode, item.RightName)].FirstOrDefault(IsFree);
            if (known is null)
            {
                item.Parent = folder;
                return item;
            }

            used.Add(known);
            bool isSame = kept.Contains(item) && known.Left.GetStamp() == item.Left.GetStamp() && known.Right.GetStamp() == item.Right.GetStamp();
            known.Set(CompareSide.Left, item.LeftName, item.Left);
            known.Set(CompareSide.Right, item.RightName, item.Right);
            known.IsIgnored = item.IsIgnored;
            if (known is FolderNode subfolder)
            {
                if (!kept.Contains(item)) Merge(subfolder, (FolderNode)item, kept);
            }
            else if (!isSame)
            {
                (known.Status, known.Problem) = (item.Status, item.Problem);
            }

            return known;
        }

        bool IsFree(FolderItem item) => !used.Contains(item);
    }
}
