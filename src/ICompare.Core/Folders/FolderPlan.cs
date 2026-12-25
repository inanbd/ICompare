using ICompare.Core.Servers;

namespace ICompare.Core.Folders;

public enum FileActionKind
{
    CreateFolder,
    Copy,
    Delete,
}

/// <summary>One step of a plan.</summary>
/// <param name="Target">The side that is changed.</param>
public readonly record struct FileAction(FileActionKind Kind, FolderItem Item, CompareSide Target);

/// <summary>What is done with one file or folder.</summary>
/// <param name="Path">Where it is changed.</param>
/// <param name="Replaces">True if there was a file with the same name before.</param>
/// <param name="Size">The size of the new file, or of the deleted one.</param>
public readonly record struct FileChange(FileActionKind Kind, string Path, bool Replaces, long Size)
{
    /// <summary>What an action stands for. A folder is deleted with everything in it, so every file is named.</summary>
    /// <param name="item">As it was before.</param>
    internal static IEnumerable<FileChange> Create(FileActionKind kind, FolderItem item, CompareSide target)
    {
        var source = target == CompareSide.Left ? CompareSide.Right : CompareSide.Left;
        if (kind == FileActionKind.Copy) return [new FileChange(kind, item.GetPath(target), item.Exists(target), item.GetDetails(source).Size)];
        if (kind == FileActionKind.CreateFolder) return [new FileChange(kind, item.GetPath(target), false, 0)];
        return FolderCompareSession.WithContents([item]).Where(gone => gone.Exists(target))
            .Select(gone => new FileChange(kind, gone.GetPath(target), false, gone is FolderNode ? 0 : gone.GetDetails(target).Size));
    }
}

/// <summary>An item that was left out of a plan.</summary>
public readonly record struct SkippedItem(FolderItem Item, string Reason);

public enum SyncMode
{
    /// <summary>Copy new and newer files to the left.</summary>
    UpdateLeft,

    /// <summary>Copy new and newer files to the right.</summary>
    UpdateRight,

    /// <summary>Copy new and newer files in both directions.</summary>
    UpdateBoth,

    /// <summary>Make the left side like the right one, which also deletes files.</summary>
    MirrorToLeft,

    /// <summary>Make the right side like the left one, which also deletes files.</summary>
    MirrorToRight,
}

/// <summary>Changes to make in two folders. Creating a plan changes nothing, so that it can be shown first.</summary>
public sealed class FolderPlan
{
    private readonly List<FileAction> _actions = [];
    private readonly List<SkippedItem> _skipped = [];
    private readonly HashSet<FolderNode> _created = [];

    private FolderPlan()
    {
    }

    public IReadOnlyList<FileAction> Actions => _actions;

    /// <summary>What disappears from where it is once it has been copied. Empty if nothing is moved.</summary>
    public IReadOnlyList<FolderItem> Moved { get; private init; } = [];

    /// <summary>The side that things are moved to.</summary>
    internal CompareSide MovedTo { get; private init; }

    /// <summary>Items that differ but are not part of the plan, and why.</summary>
    public IReadOnlyList<SkippedItem> Skipped => _skipped;

    public int CopyCount { get; private set; }

    public long CopySize { get; private set; }

    /// <summary>How many copies replace an existing file.</summary>
    public int ReplaceCount { get; private set; }

    /// <summary>How many copies replace a file that is newer than the copy.</summary>
    public int ReplaceNewerCount { get; private set; }

    /// <summary>How many files are deleted, including those in deleted folders.</summary>
    public int DeleteCount { get; private set; }

    /// <summary>The size of all files on a side that are replaced or deleted for good, in bytes.</summary>
    public long GetLostSize(CompareSide side, bool hasRecycleBin) => _actions.Where(action => action.Target == side).Sum(action => action.Kind switch
    {
        FileActionKind.Copy => action.Item.GetDetails(side).Size, // Zero for a new file.
        FileActionKind.Delete when !hasRecycleBin => FolderCompareSession.WithContents([action.Item]).Sum(item => item.GetDetails(side).Size),
        _ => 0,
    });

    /// <summary>Copies items to the other side, without files that are already the same there.</summary>
    /// <param name="items">Items that are not inside each other.</param>
    /// <param name="isWanted">Leaves out some of what is in the items.</param>
    public static FolderPlan Copy(IEnumerable<FolderItem> items, CompareSide target, Func<FolderItem, bool>? isWanted = null)
    {
        var plan = new FolderPlan();
        var source = Opposite(target);
        foreach (var item in items) plan.Visit(item, child => child.Exists(source) && isWanted?.Invoke(child) != false ? Choice.CopyTo(target) : Choice.None);
        return plan;
    }

    /// <summary>
    /// Moves items to the other side. Files that seem to be the same there are copied too, because the originals are
    /// deleted, and equal sizes and dates are not a proof.
    /// </summary>
    /// <param name="items">Items that are not inside each other.</param>
    public static FolderPlan Move(IEnumerable<FolderItem> items, CompareSide target)
    {
        var source = Opposite(target);
        var plan = new FolderPlan { Moved = [.. items.Where(item => item.Exists(source))], MovedTo = target };
        foreach (var item in plan.Moved) plan.Visit(item, file => file.Exists(source) ? Choice.CopyTo(target) : Choice.None);
        return plan;
    }

    /// <summary>Deletes items on one side.</summary>
    /// <param name="items">Items that are not inside each other.</param>
    public static FolderPlan Delete(IEnumerable<FolderItem> items, CompareSide side)
    {
        var plan = new FolderPlan();
        foreach (var item in items)
        {
            if (item.Exists(side)) plan.AddDelete(item, side);
        }

        return plan;
    }

    /// <summary>Makes the two sides alike, in the given way.</summary>
    public static FolderPlan Synchronize(FolderNode root, SyncMode mode)
    {
        var plan = Synchronize(root.Children, mode);
        if (root.Problem is { } problem) plan._skipped.Add(new SkippedItem(root, problem));
        return plan;
    }

    /// <param name="items">Items that are not inside each other. The others stay as they are.</param>
    public static FolderPlan Synchronize(IEnumerable<FolderItem> items, SyncMode mode)
    {
        var plan = new FolderPlan();
        foreach (var item in items) plan.Visit(item, Decide);
        return plan;

        Choice Decide(FolderItem item) => (mode, item.Status) switch
        {
            (_, ItemStatus.Ignored) => Choice.None,
            (_, ItemStatus.Pending) => Choice.Skip("The contents have not been compared yet."),
            (SyncMode.UpdateRight or SyncMode.UpdateBoth, ItemStatus.LeftOnly or ItemStatus.LeftNewer) => Choice.CopyTo(CompareSide.Right),
            (SyncMode.UpdateLeft or SyncMode.UpdateBoth, ItemStatus.RightOnly or ItemStatus.RightNewer) => Choice.CopyTo(CompareSide.Left),
            (SyncMode.MirrorToRight, ItemStatus.RightOnly) => Choice.Delete(CompareSide.Right),
            (SyncMode.MirrorToRight, _) => Choice.CopyTo(CompareSide.Right),
            (SyncMode.MirrorToLeft, ItemStatus.LeftOnly) => Choice.Delete(CompareSide.Left),
            (SyncMode.MirrorToLeft, _) => Choice.CopyTo(CompareSide.Left),
            (_, ItemStatus.Different) => Choice.Skip("Both files have the same date, so it is not clear which one to keep."),
            _ => Choice.None,
        };
    }

    private static CompareSide Opposite(CompareSide side) => side == CompareSide.Left ? CompareSide.Right : CompareSide.Left;

    private void Visit(FolderItem item, Func<FolderItem, Choice> decide)
    {
        if (item is FolderNode folder)
        {
            if (folder.Problem is { } problem)
            {
                // An unreadable folder looks empty. Nothing may be concluded from that.
                _skipped.Add(new SkippedItem(folder, problem));
                return;
            }

            if (folder.LeftName is null || folder.RightName is null)
            {
                var choice = decide(folder);
                if (choice.Kind == FileActionKind.Delete)
                {
                    // Something in it has to stay, and then so does the folder.
                    if (folder.GetCount(ItemStatus.Ignored) == 0) AddDelete(folder, choice.Target);
                    else foreach (var child in folder.Children) Visit(child, decide);
                }

                if (choice.Kind is null or FileActionKind.Delete || IsNameRefused(folder, choice.Target)) return;
                AddFolder(folder, choice.Target);
            }

            foreach (var child in folder.Children) Visit(child, decide);
            return;
        }

        if (item.Status == ItemStatus.Same && Moved.Count == 0) return;
        if (item.Status == ItemStatus.Unreadable)
        {
            _skipped.Add(new SkippedItem(item, item.Problem ?? "The item could not be read."));
            return;
        }

        var action = decide(item);
        if (action.Reason is not null) _skipped.Add(new SkippedItem(item, action.Reason));
        else if (action.Kind == FileActionKind.Delete) AddDelete(item, action.Target);
        else if (action.Kind == FileActionKind.Copy) AddCopy(item, action.Target);
    }

    private void AddCopy(FolderItem file, CompareSide target)
    {
        if (file.IsLink)
        {
            _skipped.Add(new SkippedItem(file, "Links are not copied."));
            return;
        }

        if (IsNameRefused(file, target)) return;
        AddFolder(file.Parent!, target);
        _actions.Add(new FileAction(FileActionKind.Copy, file, target));
        CopyCount++;
        CopySize += file.GetDetails(Opposite(target)).Size;
        if (!file.Exists(target) || file.Status == ItemStatus.Same) return;
        ReplaceCount++;
        if (file.GetDetails(target).ModifiedTicks - file.GetDetails(Opposite(target)).ModifiedTicks > FolderCompareOptions.DateTolerance) ReplaceNewerCount++;
    }

    /// <summary>Skips an item if the other side cannot have it, or one of the folders around it.</summary>
    private bool IsNameRefused(FolderItem item, CompareSide target)
    {
        for (var missing = item; missing is not null && !missing.Exists(target); missing = missing.Parent)
        {
            bool isOnServer = ServerPath.Is(missing.GetPath(target));
            if (isOnServer ? FileNames.IsValidOnServer(missing.Name) : FileNames.IsValid(missing.Name)) continue;
            _skipped.Add(new SkippedItem(item, isOnServer ? "The name is not valid." : "Windows does not allow the name."));
            return true;
        }

        return false;
    }

    /// <summary>Creates a folder and those around it, as far as they are missing.</summary>
    private void AddFolder(FolderNode folder, CompareSide target)
    {
        if (folder.Exists(target) || !_created.Add(folder)) return;
        AddFolder(folder.Parent!, target);
        _actions.Add(new FileAction(FileActionKind.CreateFolder, folder, target));
    }

    private void AddDelete(FolderItem item, CompareSide side)
    {
        if (item is FolderNode folder)
        {
            // What could not be listed cannot be shown to the user before it is deleted.
            var unreadable = FolderCompareSession.EnumerateItems(folder).OfType<FolderNode>().Prepend(folder)
                .FirstOrDefault(node => node.Exists(side) && node.Problem is not null);
            if (unreadable is not null)
            {
                _skipped.Add(new SkippedItem(folder, $"'{unreadable.GetPath(side)}' could not be read: {unreadable.Problem}"));
                return;
            }

            DeleteCount += FolderCompareSession.EnumerateItems(folder).Count(child => child is not FolderNode && child.Exists(side));
        }
        else
        {
            DeleteCount++;
        }

        _actions.Add(new FileAction(FileActionKind.Delete, item, side));
    }

    /// <summary>What to do with an item. Nothing if there is no kind.</summary>
    private readonly record struct Choice(FileActionKind? Kind, CompareSide Target, string? Reason)
    {
        public static Choice None => default;

        public static Choice CopyTo(CompareSide target) => new(FileActionKind.Copy, target, null);

        public static Choice Delete(CompareSide side) => new(FileActionKind.Delete, side, null);

        public static Choice Skip(string reason) => new(null, default, reason);
    }
}
