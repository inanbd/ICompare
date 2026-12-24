using CommunityToolkit.Mvvm.ComponentModel;
using ICompare.Core;
using ICompare.Core.Folders;
using static ICompare.App.ViewModels.FolderTexts;

namespace ICompare.App.ViewModels;

/// <summary>One line in the list of a preview.</summary>
/// <param name="isMove">True if the original disappears afterwards.</param>
/// <param name="isOtherFolder">True if the target is not one of the two sides.</param>
public sealed class PlanStep(FileAction action, bool isMove, bool isOtherFolder)
{
    private CompareSide Source => action.Target == CompareSide.Left ? CompareSide.Right : CompareSide.Left;

    public string Action
    {
        get
        {
            string side = action.Target == CompareSide.Left ? "left" : "right", on = isOtherFolder ? "" : $" on {side}";
            return action.Kind switch
            {
                FileActionKind.Delete => $"Delete{on}",
                FileActionKind.CreateFolder => $"New folder{on}",
                _ when action.Item.Exists(action.Target) => $"Replace{on}",
                _ => (isMove ? "Move" : "Copy") + (isOtherFolder ? "" : $" to {side}"),
            };
        }
    }

    /// <summary>The path inside the compared folder.</summary>
    public string Path
    {
        get
        {
            var root = action.Item.Parent!;
            while (root.Parent is not null) root = root.Parent;
            return FullPath[root.GetPath(action.Target).Length..].TrimStart('\\', '/');
        }
    }

    public string FullPath => action.Item.GetPath(action.Target);

    /// <summary>The size of a file, or how many files are in a folder that is deleted.</summary>
    public string Size => action.Item is FolderNode
        ? IsDelete ? Count(CountFiles(action.Item, action.Target), "file") : ""
        : FormatSize(action.Item.GetDetails(action.Kind == FileActionKind.Delete ? action.Target : Source).Size);

    public bool IsDelete => action.Kind == FileActionKind.Delete;
}

/// <summary>Explains a plan in words, before anything is changed.</summary>
public sealed partial class PlanPreview : ObservableObject
{
    /// <summary>Windows gets into trouble if a drive is completely full.</summary>
    private const long Reserve = 512 * 1024 * 1024;

    private readonly Func<CompareSide, bool> _hasRecycleBin;
    private readonly int _hidden;

    /// <param name="title">What the user asked for, for example "Copy to the right".</param>
    /// <param name="action">The text of the button that starts it.</param>
    /// <param name="hasRecycleBin">Tells whether deleted files on a side can be restored.</param>
    /// <param name="hidden">How many of the files the user does not see in the list at the moment.</param>
    /// <param name="folder">Where files go if it is not the other side.</param>
    /// <param name="undo">Where old versions can be kept, or null if it cannot be undone.</param>
    public PlanPreview(
        string title, string action, FolderPlan plan, Func<CompareSide, bool> hasRecycleBin, int hidden = 0, string? folder = null, UndoStore? undo = null)
    {
        (_hasRecycleBin, _hidden) = (hasRecycleBin, hidden);
        Title = title;
        Action = action;
        Plan = plan;
        Facts = [.. DescribeChanges(plan, hasRecycleBin, folder)];
        Steps = [.. plan.Actions.Select(action => new PlanStep(action, plan.Moved.Count > 0, folder is not null))];
        HasOldVersions = plan.ReplaceCount > 0 || IsDeletedForGood;
        if (undo is null) return;

        long kept = 0, copied = 0;
        foreach (var side in plan.Actions.GroupBy(step => step.Target))
        {
            long size = plan.GetLostSize(side.Key, hasRecycleBin(side.Key));
            kept += size;
            if (!undo.CanTakeFrom(side.First().Item.GetPath(side.Key))) copied += size;
        }

        IsUndoable = CanBeUndone = copied == 0 || copied + Reserve <= undo.GetFreeSpace();
        int days = UndoStore.Duration.Days;
        UndoText = !HasOldVersions ? $"This can be undone for {days} days."
            : !CanBeUndone ? $"This cannot be undone, because there is not enough room for the old versions on this computer ({FormatSize(copied)})."
            : $"Keep the old versions for {days} days, so that this can be undone ({(copied > 0 ? $"{FormatSize(copied)} will first be copied to this computer" : FormatSize(kept))})";
    }

    public string Title { get; }

    public string Action { get; }

    public FolderPlan Plan { get; }

    public IReadOnlyList<string> Facts { get; }

    /// <summary>Everything that will be done, one by one.</summary>
    public IReadOnlyList<PlanStep> Steps { get; }

    /// <summary>True if files are replaced, or deleted where there is no Recycle Bin.</summary>
    public bool HasOldVersions { get; }

    /// <summary>True if there is enough room for the old versions.</summary>
    public bool CanBeUndone { get; }

    /// <summary>What the user has to know about undoing this. Empty if it is not possible at all.</summary>
    public string UndoText { get; } = "";

    /// <summary>True if the old versions will be kept.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Warnings))]
    public partial bool IsUndoable { get; set; }

    /// <summary>True if the user should think twice, because newer or deleted files cannot be restored.</summary>
    public bool LosesData => !IsUndoable && (Plan.ReplaceNewerCount > 0 || IsDeletedForGood);

    /// <summary>What cannot be undone, and what is left out.</summary>
    public IReadOnlyList<string> Warnings => [.. DescribeRisks()];

    private bool IsDeletedForGood => Plan.Actions.Any(action => action.Kind == FileActionKind.Delete && !_hasRecycleBin(action.Target));

    private static IEnumerable<string> DescribeChanges(FolderPlan plan, Func<CompareSide, bool> hasRecycleBin, string? folder)
    {
        foreach (var side in new[] { CompareSide.Right, CompareSide.Left })
        {
            string name = side == CompareSide.Left ? "left" : "right", place = folder is null ? $"the {name}" : $"'{folder}'";
            var source = side == CompareSide.Left ? CompareSide.Right : CompareSide.Left;
            var actions = plan.Actions.Where(action => action.Target == side).ToLookup(action => action.Kind);
            int copies = actions[FileActionKind.Copy].Count(), folders = actions[FileActionKind.CreateFolder].Count();
            if (copies > 0)
            {
                long size = actions[FileActionKind.Copy].Sum(action => action.Item.GetDetails(source).Size);
                yield return $"{(plan.Moved.Count > 0 ? "Move" : "Copy")} {Count(copies, "file")} ({FormatSize(size)}) to {place}.";
            }
            else if (folders > 0)
            {
                yield return $"{(plan.Moved.Count > 0 ? "Move" : "Create")} {Count(folders, "empty folder")} {(folder is null && plan.Moved.Count == 0 ? "on" : "to")} {place}.";
            }

            int deletedFolders = actions[FileActionKind.Delete].Count(action => action.Item is FolderNode);
            int deletedFiles = actions[FileActionKind.Delete].Sum(action => CountFiles(action.Item, side));
            if (deletedFolders + deletedFiles == 0) continue;
            string what = deletedFiles == 0 ? Count(deletedFolders, "empty folder")
                : deletedFolders == 0 ? Count(deletedFiles, "file")
                : $"{Count(deletedFiles, "file")} and {Count(deletedFolders, "folder")}";
            yield return hasRecycleBin(side) ? $"Move {what} on the {name} to the Recycle Bin." : $"Delete {what} on the {name}.";
        }
    }

    private IEnumerable<string> DescribeRisks()
    {
        if (IsDeletedForGood && !IsUndoable) yield return "There is no Recycle Bin for these files. What is deleted cannot be restored.";
        if (Plan.ReplaceCount > 0)
        {
            string newer = Plan.ReplaceNewerCount > 0 ? $", {Plan.ReplaceNewerCount:N0} of them newer than the copy" : "";
            yield return $"{Count(Plan.ReplaceCount, "existing file")} will be replaced{newer}.{(IsUndoable ? "" : " The old versions are not kept.")}";
        }

        if (_hidden > 0) yield return $"{Count(_hidden, "file")} of these {(_hidden == 1 ? "is" : "are")} hidden in the list at the moment. Click All to see everything.";
        foreach (var group in Plan.Skipped.GroupBy(skipped => skipped.Reason).OrderByDescending(group => group.Count()).Take(3))
        {
            yield return $"{Count(group.Count(), "item")} left out: {group.Key}";
        }
    }
}
