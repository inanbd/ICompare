using ICompare.Core;
using ICompare.Core.Folders;
using static ICompare.App.ViewModels.FolderTexts;

namespace ICompare.App.ViewModels;

/// <summary>One line in the list of a preview.</summary>
public sealed class PlanStep(FileAction action)
{
    private CompareSide Source => action.Target == CompareSide.Left ? CompareSide.Right : CompareSide.Left;

    public string Action
    {
        get
        {
            string side = action.Target == CompareSide.Left ? "left" : "right";
            return action.Kind switch
            {
                FileActionKind.Delete => $"Delete on {side}",
                FileActionKind.CreateFolder => $"New folder on {side}",
                _ => action.Item.Exists(action.Target) ? $"Replace on {side}" : $"Copy to {side}",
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
            return System.IO.Path.GetRelativePath(root.GetPath(action.Target), FullPath);
        }
    }

    public string FullPath => action.Item.GetPath(action.Target);

    public string Size => action.Item is FolderNode ? "" : FormatSize(action.Item.GetDetails(action.Kind == FileActionKind.Delete ? action.Target : Source).Size);

    public bool IsDelete => action.Kind == FileActionKind.Delete;
}

/// <summary>Explains a plan in words, before anything is changed.</summary>
public sealed class PlanPreview
{
    /// <param name="title">What the user asked for, for example "Copy to the right".</param>
    /// <param name="action">The text of the button that starts it.</param>
    /// <param name="hasRecycleBin">Tells whether deleted files on a side can be restored.</param>
    public PlanPreview(string title, string action, FolderPlan plan, Func<CompareSide, bool> hasRecycleBin)
    {
        Title = title;
        Action = action;
        Plan = plan;
        Facts = [.. DescribeChanges(plan, hasRecycleBin)];
        Warnings = [.. DescribeRisks(plan, hasRecycleBin)];
        Steps = [.. plan.Actions.Select(action => new PlanStep(action))];
        LosesData = plan.ReplaceNewerCount > 0 || plan.Actions.Any(action => action.Kind == FileActionKind.Delete && !hasRecycleBin(action.Target));
    }

    public string Title { get; }

    public string Action { get; }

    public FolderPlan Plan { get; }

    public IReadOnlyList<string> Facts { get; }

    /// <summary>Everything that will be done, one by one.</summary>
    public IReadOnlyList<PlanStep> Steps { get; }

    /// <summary>True if the user should think twice, because newer or deleted files cannot be restored.</summary>
    public bool LosesData { get; }

    /// <summary>What cannot be undone, and what is left out.</summary>
    public IReadOnlyList<string> Warnings { get; }

    private static IEnumerable<string> DescribeChanges(FolderPlan plan, Func<CompareSide, bool> hasRecycleBin)
    {
        foreach (var side in new[] { CompareSide.Right, CompareSide.Left })
        {
            string name = side == CompareSide.Left ? "left" : "right";
            var source = side == CompareSide.Left ? CompareSide.Right : CompareSide.Left;
            var actions = plan.Actions.Where(action => action.Target == side).ToLookup(action => action.Kind);
            int copies = actions[FileActionKind.Copy].Count(), folders = actions[FileActionKind.CreateFolder].Count();
            if (copies > 0)
            {
                long size = actions[FileActionKind.Copy].Sum(action => action.Item.GetDetails(source).Size);
                yield return $"Copy {Count(copies, "file")} ({FormatSize(size)}) to the {name}.";
            }
            else if (folders > 0)
            {
                yield return $"Create {Count(folders, "empty folder")} on the {name}.";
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

    private static IEnumerable<string> DescribeRisks(FolderPlan plan, Func<CompareSide, bool> hasRecycleBin)
    {
        if (plan.Actions.Any(action => action.Kind == FileActionKind.Delete && !hasRecycleBin(action.Target)))
        {
            yield return "This drive has no Recycle Bin. Deleted files cannot be restored.";
        }

        if (plan.ReplaceCount > 0)
        {
            string newer = plan.ReplaceNewerCount > 0 ? $", {plan.ReplaceNewerCount:N0} of them newer than the copy" : "";
            yield return $"{Count(plan.ReplaceCount, "existing file")} will be replaced{newer}. The old versions are not kept.";
        }

        foreach (var group in plan.Skipped.GroupBy(skipped => skipped.Reason).OrderByDescending(group => group.Count()).Take(3))
        {
            yield return $"{Count(group.Count(), "item")} left out: {group.Key}";
        }
    }

    private static int CountFiles(FolderItem item, CompareSide side) => item is FolderNode folder
        ? FolderCompareSession.EnumerateItems(folder).Count(child => child is not FolderNode && child.Exists(side))
        : 1;
}
