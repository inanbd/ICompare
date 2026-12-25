using ICompare.Core.Folders;
using ICompare.Core.Servers;
using ICompare.Core.Settings;

namespace ICompare.Core.Automation;

/// <summary>
/// Synchronises the folders of a saved comparison without asking anybody. That is why it is more careful than a user: if
/// something looks wrong, it changes nothing at all and says why.
/// </summary>
public sealed class AutomaticSync(IRecycleBin recycleBin, UndoStore undoStore, SyncLogs logs)
{
    /// <summary>How much of the progress is about comparing.</summary>
    private const double ComparingShare = 0.4;

    /// <summary>A reason to do nothing.</summary>
    private sealed class RefusedException(string message) : Exception(message);

    /// <summary>Compares the folders, and does what the job says. Problems are in the result and in the log.</summary>
    /// <param name="saved">A comparison of folders with a job.</param>
    /// <param name="isPreview">True to write down what would be done, and change nothing.</param>
    /// <param name="echo">Gets every line of the log.</param>
    /// <exception cref="IOException">There can be no log, so nothing was done.</exception>
    /// <exception cref="UnauthorizedAccessException">There can be no log, so nothing was done.</exception>
    public async Task<SyncRun> RunAsync(
        SavedComparison saved, bool isPreview = false, Action<string>? echo = null, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var job = saved.Sync ?? throw new ArgumentException("There is no job.", nameof(saved));
        bool isRunning = logs.IsRunning(job.Id);
        using var log = logs.Begin(job.Id, saved.Name, echo);
        log.WriteLine($"ICompare: {saved.Name}");
        log.WriteLine($"Left:     {saved.Comparison.Left}");
        log.WriteLine($"Right:    {saved.Comparison.Right}");
        log.WriteLine($"What:     {SyncJob.Describe(job.Mode)}");
        log.WriteLine($"Started:  {log.Run.StartedUtc.ToLocalTime():f}");
        log.WriteLine();
        try
        {
            if (isRunning) throw new RefusedException("Nothing was done, because the last run is not finished yet.");
            var (outcome, summary) = await RunAsync(saved, job, log, isPreview, progress, cancellationToken).ConfigureAwait(false);
            return log.Finish(outcome, summary);
        }
        catch (OperationCanceledException)
        {
            return log.Finish(SyncOutcome.Stopped, "Stopped before anything was changed.");
        }
        catch (RefusedException e)
        {
            return log.Finish(SyncOutcome.NotDone, e.Message);
        }
        catch (Exception e)
        {
            // Nobody is there to see a message, so it has to be in the log whatever it is.
            string hint = e is SignInException ? " Open this comparison in ICompare, sign in, and let it remember the password." : "";
            return log.Finish(SyncOutcome.NotDone, $"Nothing was done. {e.Message}{hint}");
        }
        finally
        {
            logs.Remove(job.Id, SyncLogs.Capacity);
        }
    }

    private async Task<(SyncOutcome Outcome, string Summary)> RunAsync(
        SavedComparison saved, SyncJob job, SyncLog log, bool isPreview, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var options = (saved.Folders ?? new SavedFolderOptions()).ToCompareOptions();
        var session = await FolderCompareSession.OpenAsync(saved.Comparison.Left, saved.Comparison.Right, options, null, cancellationToken).ConfigureAwait(false);
        if (session.IsOverlapping) throw new RefusedException("Nothing was done, because one of the folders is inside the other one.");
        if (options.Mode == FolderCompareMode.Contents) log.Add("Comparing the contents");
        await session.CompareContentsAsync(progress.Part(0, ComparingShare), cancellationToken).ConfigureAwait(false);

        var plan = FolderPlan.Synchronize(session.Root, job.Mode);
        ThrowIfDangerous(session, plan, job);
        Describe(session, plan, log);
        foreach (var skipped in plan.Skipped) log.Add($"Left out   {GetPath(skipped.Item)}: {skipped.Reason}");

        // Things that will never be copied, such as links, are no reason to worry somebody every day.
        int unreadable = plan.Skipped.Count(skipped => skipped.Item is FolderNode { Problem: not null } || skipped.Item.Status == ItemStatus.Unreadable);
        string leftOut = plan.Skipped.Count == 0 ? "" : $"{CountText.Format(plan.Skipped.Count, "item")} left out";
        var outcome = unreadable > 0 ? SyncOutcome.Incomplete : SyncOutcome.Done;
        if (plan.Actions.Count == 0) return (outcome, Join("There was nothing to do", leftOut));
        if (isPreview)
        {
            foreach (var action in plan.Actions)
            {
                foreach (var change in FileChange.Create(action.Kind, action.Item, action.Target)) log.Add(Describe(change, isPlanned: true));
            }

            return (SyncOutcome.Stopped, "This was only a preview, so nothing was changed.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        undoStore.RemoveOld();
        PlanResult result;
        var running = progress.Part(ComparingShare, 1);
        using (var undo = job.KeepsOldVersions ? undoStore.Begin($"{saved.Name}: {SyncJob.Describe(job.Mode)}", session.Root.LeftName!, session.Root.RightName!) : null)
        {
            result = await session.RunAsync(plan, recycleBin, running, cancellationToken, undo, change => log.Add(Describe(change, isPlanned: false))).ConfigureAwait(false);
        }

        foreach (var problem in result.Problems) log.Add(problem.Path.Length == 0 ? $"Problem    {problem.Message}" : $"Problem    {problem.Path}: {problem.Message}");
        string summary = Join(
            result.WasCancelled ? "Stopped" : "",
            result.Copied > 0 ? $"{CountText.Format(result.Copied, "file")} copied" : "",
            result.Deleted > 0 ? $"{CountText.Format(result.Deleted, "file")} deleted" : "",
            result.Copied + result.Deleted == 0 && !result.WasCancelled ? result.Problems.Count > 0 ? "No files changed" : "Only folders changed" : "",
            leftOut,
            result.Problems.Count > 0 ? CountText.Format(result.Problems.Count, "problem") : "");
        return (result.WasCancelled ? SyncOutcome.Stopped : result.Problems.Count > 0 ? SyncOutcome.Incomplete : outcome, summary);
    }

    /// <summary>Stops everything if it looks as if a side is not what it should be.</summary>
    private void ThrowIfDangerous(FolderCompareSession session, FolderPlan plan, SyncJob job)
    {
        if (session.Root.Problem is { } problem) throw new RefusedException($"Nothing was done, because a folder could not be read. {problem}");
        if (!session.CanOpen(CompareSide.Left) || !session.CanOpen(CompareSide.Right)) throw new RefusedException("Nothing was done, because one side is a snapshot, which does not contain the files themselves.");
        foreach (var side in plan.Actions.Select(action => action.Target).Distinct())
        {
            if (!session.CanChange(side)) throw new RefusedException($"Nothing was done, because the {Name(side)} side is an archive. Files in it cannot be changed.");
        }

        // An empty folder is much more often a drive that was not connected than what somebody wants.
        var source = job.Mode == SyncMode.MirrorToLeft ? CompareSide.Right : CompareSide.Left;
        if (SyncJob.CanLose(job.Mode) && plan.DeleteCount > 0 && !FolderCompareSession.EnumerateItems(session.Root).Any(item => item is not FolderNode && item.Exists(source)))
            throw new RefusedException($"Nothing was done, because there are no files on the {Name(source)} side. Everything on the other side would have been deleted.");

        int lost = plan.DeleteCount + plan.ReplaceNewerCount;
        if (lost > job.MaxLost)
        {
            string what = plan.ReplaceNewerCount == 0 ? "deleted" : plan.DeleteCount == 0 ? "replaced by older ones" : "deleted or replaced by older ones";
            throw new RefusedException($"Nothing was done, because {CountText.Format(lost, "file")} would have been {what}. The limit is {job.MaxLost:N0}. Open this comparison in ICompare to see which ones.");
        }

        if (!job.KeepsOldVersions) return;
        var space = undoStore.GetSpace(plan, side => HasRecycleBin(session, side));
        if (!space.IsEnough) throw new RefusedException($"Nothing was done, because there is not enough room for the old versions on this computer ({SizeText.Format(space.Copied)}).");
    }

    private bool HasRecycleBin(FolderCompareSession session, CompareSide side) => !ServerPath.Is(session.Root.GetPath(side)) && recycleBin.IsAvailable(session.Root.GetPath(side));

    private static void Describe(FolderCompareSession session, FolderPlan plan, SyncLog log)
    {
        int files = FolderCompareSession.EnumerateItems(session.Root).Count(item => item is not FolderNode);
        string todo = string.Join(", ", new[]
        {
            plan.CopyCount > 0 ? $"{plan.CopyCount:N0} to copy ({SizeText.Format(plan.CopySize)})" : "",
            plan.DeleteCount > 0 ? $"{plan.DeleteCount:N0} to delete" : "",
        }.Where(text => text.Length > 0));
        log.Add($"{CountText.Format(files, "file")} compared{(todo.Length > 0 ? $", {todo}" : "")}");
    }

    private static string Describe(FileChange change, bool isPlanned)
    {
        var (done, planned) = change switch
        {
            { Kind: FileActionKind.CreateFolder } => ("New folder", "add"),
            { Kind: FileActionKind.Delete } => ("Deleted", "delete"),
            { Replaces: true } => ("Replaced", "replace"),
            _ => ("Copied", "copy"),
        };
        string size = change.Kind == FileActionKind.Copy ? $" ({SizeText.Format(change.Size)})" : "";
        return $"{(isPlanned ? $"Would {planned}".PadRight(13) : done.PadRight(10))} {change.Path}{size}";
    }

    private static string GetPath(FolderItem item) => item.GetPath(item.Exists(CompareSide.Left) ? CompareSide.Left : CompareSide.Right);

    private static string Name(CompareSide side) => side == CompareSide.Left ? "left" : "right";

    private static string Join(params string[] parts) => string.Join(", ", parts.Where(part => part.Length > 0));
}
