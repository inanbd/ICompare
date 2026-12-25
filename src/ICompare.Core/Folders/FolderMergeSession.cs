using System.Globalization;
using ICompare.Core.Merge;
using ICompare.Core.Servers;
using ICompare.Core.Text;

namespace ICompare.Core.Folders;

/// <summary>
/// Two versions of a folder, the base that both started from, and what is to become of every file. Nothing is changed
/// before the result is written with <see cref="RunAsync"/>. Methods must be called from one thread at a time.
/// </summary>
public sealed class FolderMergeSession : IDisposable
{
    /// <summary>Larger files are not merged line by line without asking.</summary>
    private const long MaxTextSize = 64 * 1024 * 1024;

    private const int TextWorkers = 4;
    private static readonly TimeSpan UpdateInterval = TimeSpan.FromMilliseconds(200);

    private readonly MergeSources _sources;
    private readonly FolderCompareOptions _options;

    // Where merged files are until the result is written. Files that were merged before the folders were read again stay where they are.
    private readonly List<DirectoryInfo> _merged = [Directory.CreateTempSubdirectory("icompare-merge-")];
    private int _mergedCount;

    private FolderMergeSession(FolderMergeItem root, MergeSources sources, FolderCompareOptions options) => (Root, _sources, _options) = (root, sources, options);

    /// <summary>Raised after a decision.</summary>
    public event EventHandler? Changed;

    /// <summary>The merged folders themselves.</summary>
    public FolderMergeItem Root { get; }

    /// <summary>True if <see cref="Reset"/> would change something.</summary>
    public bool CanReset(FolderMergeItem item) => GetFiles([item]).Any(IsDecided);

    /// <summary>True if the user has decided anything that was not clear, or in another way than it was found.</summary>
    public bool HasDecisions => Root.Enumerate().Any(IsDecided);

    /// <summary>True if there is a base, and it is more than a snapshot. Only then it can be chosen, and texts can be merged.</summary>
    public bool HasBase => _sources.BaseAsRight is not NoFolder && _sources.BaseAsRight.CanOpen;

    /// <summary>
    /// Compares two versions of a folder with their base. Changes of only one side are taken over, and texts that both
    /// sides changed in different places are merged. The rest are conflicts.
    /// </summary>
    /// <param name="left">A folder or an archive, or a folder in an archive or on a server.</param>
    /// <param name="basis">Where both versions started from, which can also be a snapshot. Without one (<see cref="NoFile"/>), every file with two versions is a conflict.</param>
    /// <param name="found">Receives the number of items found so far.</param>
    /// <param name="progress">Receives the finished part, once everything has been found.</param>
    /// <exception cref="NotSupportedException">One of the versions is a snapshot, which has no contents.</exception>
    public static async Task<FolderMergeSession> OpenAsync(
        string left, string basis, string right, string filter = "", FolderCompareMode mode = FolderCompareMode.ContentsIfDateDiffers,
        IProgress<int>? found = null, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var session = await Task.Run(() =>
        {
            var sources = new MergeSources(
                FolderSource.Open(CompareSide.Left, left, cancellationToken), FolderSource.Open(CompareSide.Right, basis, cancellationToken),
                FolderSource.Open(CompareSide.Left, basis, cancellationToken), FolderSource.Open(CompareSide.Right, right, cancellationToken));
            if (!sources.Left.CanOpen || !sources.Right.CanOpen) throw new NotSupportedException("A snapshot remembers how a folder looked, but not what was in the files. So it can only be the base of a merge.");
            var options = new FolderCompareOptions { Mode = mode, Filter = filter, SourceFilters = sources.BaseAsRight.Filter is { Length: > 0 } only ? [only] : [] };
            return new FolderMergeSession(FolderMergeScanner.Scan(sources, options, found, cancellationToken), sources, options);
        }, cancellationToken).ConfigureAwait(false);
        try
        {
            await session.CompareAsync(progress, cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    /// <summary>Which kind of archive a version is, or "" for a folder.</summary>
    public string GetDescription(CompareSide side) => (side switch { CompareSide.Left => _sources.Left, CompareSide.Right => _sources.Right, _ => _sources.BaseAsRight }).Description;

    /// <summary>True if a version can be taken for a file, or for the files in a folder.</summary>
    public bool CanTake(FolderMergeItem item, FolderMergeChoice choice) => GetFiles([item]).Any(file => IsPossible(file, choice));

    /// <summary>Decides about files, and about everything that was changed in folders.</summary>
    public void Take(IEnumerable<FolderMergeItem> items, FolderMergeChoice choice)
    {
        foreach (var file in GetFiles(items).Where(file => IsPossible(file, choice))) file.Choice = choice;
        OnChanged();
    }

    /// <summary>Decides about all conflicts that are still open.</summary>
    public void TakeForOpen(FolderMergeChoice choice) => Take([.. Root.Enumerate().Where(item => item.IsOpen)], choice);

    /// <summary>Takes back what the user decided.</summary>
    public void Reset(IEnumerable<FolderMergeItem> items)
    {
        foreach (var file in GetFiles(items))
        {
            file.Choice = file.Suggestion;
            if (file.AutomaticPath is not null) (file.MergedPath, file.IsMergedByUser) = (file.AutomaticPath, false);
        }

        OnChanged();
    }

    /// <summary>
    /// Takes over what the user decided before the same folders were read again. Files that have been changed since then
    /// have to be decided anew. The old session cannot be used any more.
    /// </summary>
    public void Restore(FolderMergeSession old)
    {
        _merged.AddRange(old._merged);
        old._merged.Clear();
        var decided = old.Root.Enumerate().Where(IsDecided).ToDictionary(item => item.GetRelativePath());
        foreach (var file in GetFiles([Root]))
        {
            if (!decided.TryGetValue(file.GetRelativePath(), out var before) || !AreSame(file, before)) continue;
            if (before.MergedPath is not null) (file.MergedPath, file.IsMergedByUser) = (before.MergedPath, before.IsMergedByUser);
            if (IsPossible(file, before.Choice)) file.Choice = before.Choice;
        }

        OnChanged();
    }

    /// <summary>The same file as in an earlier session, or null if it is gone or one of its versions has been changed since then.</summary>
    public FolderMergeItem? FindSame(FolderMergeItem old)
    {
        string path = old.GetRelativePath();
        return Root.Enumerate().FirstOrDefault(item => ReferenceEquals(item, old) || (item.GetRelativePath() == path && AreSame(item, old)));
    }

    /// <summary>True if the lines of a file can be merged: it is in both versions, and each has another one.</summary>
    public bool CanMerge(FolderMergeItem item) =>
        !item.IsFolder && !item.IsLink && item.Problem is null && item.Kind == MergeKind.Conflict && item.Exists(CompareSide.Left) && item.Exists(CompareSide.Right)
        && (_sources.BaseAsRight.CanOpen || !item.Exists(CompareSide.Base));

    /// <summary>A place for the result if the user merges a file. It has the name of the file, but is not in the merged folder yet.</summary>
    public string GetMergePath(FolderMergeItem item)
    {
        string folder = Path.Combine(_merged[0].FullName, (++_mergedCount).ToString(CultureInfo.InvariantCulture));
        Directory.CreateDirectory(folder);

        // A server may allow names that Windows does not.
        return Path.Combine(folder, FileNames.IsValid(item.Name) ? item.Name : "merged.txt");
    }

    /// <summary>Takes a file that the user has merged.</summary>
    /// <param name="path">Where it was saved, see <see cref="GetMergePath"/>.</param>
    public void TakeMerged(FolderMergeItem item, string path)
    {
        (item.MergedPath, item.IsMergedByUser, item.Choice) = (path, true, FolderMergeChoice.Merged);
        OnChanged();
    }

    /// <summary>The next file to decide, starting after an item and going on at the other end. Null if there is none.</summary>
    /// <param name="from">Null for the beginning.</param>
    public FolderMergeItem? FindOpen(FolderMergeItem? from, int direction)
    {
        var all = Root.Enumerate().ToList();
        int start = from is null ? direction > 0 ? -1 : 0 : all.IndexOf(from);
        for (int i = 1; i <= all.Count; i++)
        {
            var item = all[((start + i * direction) % all.Count + all.Count) % all.Count];
            if (item.IsOpen) return item;
        }

        return null;
    }

    /// <summary>
    /// Finds out what has to be done so that a folder becomes the merged one. Nothing is changed yet. What the folder
    /// contains besides, and none of the versions knows, stays as it is.
    /// </summary>
    /// <param name="folder">Can be one of the versions.</param>
    /// <exception cref="InvalidOperationException">There are conflicts that have not been decided.</exception>
    /// <exception cref="IOException">The result cannot go there.</exception>
    public async Task<FolderTransfer> PrepareAsync(string folder, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        if (Root.OpenCount > 0) throw new InvalidOperationException("Some conflicts have not been decided.");
        var session = await Task.Run(() =>
        {
            if (FolderSource.Open(CompareSide.Right, folder, cancellationToken) is not ChangeableFolder target) throw new IOException("The result cannot be written to an archive or a snapshot. Choose a folder for it.");
            foreach (var source in new[] { _sources.Left, _sources.BaseAsRight, _sources.Right }) ThrowIfInside(target, source);
            var merged = new MergedFolder(_sources, Root);
            var options = _options with { Mode = FolderCompareMode.ContentsIfDateDiffers };
            var root = FolderScanner.Scan(merged, target, options, null, cancellationToken);
            KeepOthers(root, Root, merged);
            FolderScanner.Summarize(FolderCompareSession.EnumerateItems(root).OfType<FolderNode>().Prepend(root), options.WantsOnlySomeFiles);
            return new FolderCompareSession(root, merged, target, options);
        }, cancellationToken).ConfigureAwait(false);
        await session.CompareContentsAsync(progress, cancellationToken).ConfigureAwait(false);
        return new FolderTransfer(session, FolderPlan.Synchronize(session.Root, SyncMode.MirrorToRight));
    }

    /// <summary>Writes the result.</summary>
    /// <param name="undo">Writes down what is done, or null if it does not have to be undone.</param>
    public Task<PlanResult> RunAsync(
        FolderTransfer transfer, IRecycleBin recycleBin, IProgress<double>? progress = null, CancellationToken cancellationToken = default, UndoRecorder? undo = null) =>
        transfer.Session.RunAsync(transfer.Plan, recycleBin, progress, cancellationToken, undo);

    public void Dispose()
    {
        foreach (var folder in _merged)
        {
            try
            {
                folder.Delete(recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Windows tidies up the folder for temporary files too.
            }
        }

        _merged.Clear();
    }

    private static IEnumerable<FolderMergeItem> GetFiles(IEnumerable<FolderMergeItem> items) =>
        items.SelectMany(item => item.IsFolder ? item.Enumerate() : [item]).Where(item => !item.IsFolder && item.Kind != MergeKind.Unchanged && item.Problem is null);

    private static bool AreSame(FolderMergeItem one, FolderMergeItem other) => new[] { CompareSide.Left, CompareSide.Base, CompareSide.Right }
        .All(side => one.GetName(side) == other.GetName(side) && one.GetDetails(side).GetStamp() == other.GetDetails(side).GetStamp());

    private static bool IsDecided(FolderMergeItem item) => !item.IsFolder && item.Problem is null && (item.Choice != item.Suggestion || item.IsMergedByUser);

    private bool IsPossible(FolderMergeItem file, FolderMergeChoice choice) => choice switch
    {
        FolderMergeChoice.Left or FolderMergeChoice.Right => true,
        FolderMergeChoice.Base => _sources.BaseAsRight is not NoFolder && (_sources.BaseAsRight.CanOpen || !file.Exists(CompareSide.Base)),
        FolderMergeChoice.Merged => file.MergedPath is not null,
        _ => false,
    };

    private void OnChanged()
    {
        Summarize();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Summarize()
    {
        foreach (var item in Root.Enumerate().Prepend(Root).Reverse()) item.Count();
    }

    /// <summary>Reads files that may have been changed, and decides everything that is clear.</summary>
    private async Task CompareAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var files = Root.Enumerate().Where(item => !item.IsFolder).ToList();
        await ReadAsync(_sources.Left, _sources.BaseAsRight, files.Select(file => file.LeftPair), progress.Part(0, 0.3), cancellationToken).ConfigureAwait(false);
        await ReadAsync(_sources.BaseAsLeft, _sources.Right, files.Select(file => file.RightPair), progress.Part(0.3, 0.6), cancellationToken).ConfigureAwait(false);
        await Task.Run(() =>
        {
            foreach (var item in Root.Enumerate()) FolderMergeScanner.Judge(item, _sources.BaseAsRight is not NoFolder);

            // What both sides changed can still be the same change.
            foreach (var file in files.Where(IsInQuestion)) FolderMergeScanner.Pair(file, _sources, _options, cancellationToken);
        }, cancellationToken).ConfigureAwait(false);

        var both = files.Where(IsInQuestion).ToList();
        await ReadAsync(_sources.Left, _sources.Right, both.Select(file => file.BothPair), progress.Part(0.6, 0.8), cancellationToken).ConfigureAwait(false);
        foreach (var file in both) FolderMergeScanner.Judge(file, _sources.BaseAsRight is not NoFolder);
        await Task.Run(() => MergeTexts([.. both.Where(IsMergeable)], progress.Part(0.8, 1), cancellationToken), cancellationToken).ConfigureAwait(false);

        foreach (var file in files)
        {
            file.Suggestion = file.Kind switch
            {
                MergeKind.Right => FolderMergeChoice.Right,
                MergeKind.Conflict => file.AutomaticPath is null ? FolderMergeChoice.Open : FolderMergeChoice.Merged,
                _ => FolderMergeChoice.Left,
            };
            file.Choice = file.Suggestion;
        }

        Summarize();

        static bool IsInQuestion(FolderMergeItem file) => file.Problem is null && file.Kind == MergeKind.Conflict && file.Exists(CompareSide.Left) && file.Exists(CompareSide.Right);

        bool IsMergeable(FolderMergeItem file) => CanMerge(file) && file.Exists(CompareSide.Base)
            && file.GetDetails(CompareSide.Left).Size <= MaxTextSize && file.GetDetails(CompareSide.Right).Size <= MaxTextSize && file.GetDetails(CompareSide.Base).Size <= MaxTextSize;
    }

    private async Task ReadAsync(FolderSource left, FolderSource right, IEnumerable<FolderItem?> items, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var pending = items.Where(item => item?.Status == ItemStatus.Pending).Select(item => item!).ToList();
        var check = new ContentCheck(left, right, _options, null, Take, cancellationToken);
        var work = pending.Count == 0 ? Task.CompletedTask : Task.Run(() => check.Run(pending), cancellationToken);
        while (!work.IsCompleted)
        {
            await Task.WhenAny(work, Task.Delay(UpdateInterval, CancellationToken.None)).ConfigureAwait(false);
            progress?.Report(check.Progress);
        }

        await work.ConfigureAwait(false);
        progress?.Report(1);

        static void Take(ContentCheck.Result result) => (result.File.Status, result.File.Problem) = (result.Status, result.Problem);
    }

    /// <summary>Merges files whose changes are in different places, line by line. The others stay conflicts.</summary>
    private void MergeTexts(IReadOnlyCollection<FolderMergeItem> files, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (files.Count == 0) return;
        int done = 0;
        var paths = files.ToDictionary(file => file, GetMergePath);
        WorkQueue.ForEach(files, Math.Min(TextWorkers, ThreadCount.Get(_sources.Left, _sources.Right, TextWorkers)), file =>
        {
            try
            {
                using var merge = MergeSession.OpenAsync(
                    file.GetPath(CompareSide.Left), file.GetPath(CompareSide.Base), file.GetPath(CompareSide.Right), null, null, cancellationToken).GetAwaiter().GetResult();
                if (merge.ConflictCount == 0)
                {
                    merge.SaveAsync(paths[file], cancellationToken: cancellationToken).GetAwaiter().GetResult();
                    file.MergedPath = file.AutomaticPath = paths[file];
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // It is not a text, or cannot be read now. The user has to decide, and is told why when opening it.
            }

            progress?.Report((double)Interlocked.Increment(ref done) / files.Count);
        }, cancellationToken);
    }

    /// <summary>Marks what is only in the target and was in none of the versions, so that it is not deleted.</summary>
    private static void KeepOthers(FolderNode folder, FolderMergeItem known, MergedFolder merged)
    {
        foreach (var item in folder.Children)
        {
            var match = item.LeftName is not null ? merged.Find(item) : known.Children.FirstOrDefault(
                child => child.IsFolder == item is FolderNode && !child.IsInResult && string.Equals(child.Name, item.Name, StringComparison.OrdinalIgnoreCase));
            if (match is null) Keep(item);
            else if (item is FolderNode subfolder) KeepOthers(subfolder, match, merged);
        }

        static void Keep(FolderItem item)
        {
            foreach (var each in item is FolderNode folder ? FolderCompareSession.EnumerateItems(folder).Prepend(item) : [item])
            {
                each.IsIgnored = true;
                if (each is not FolderNode) each.Status = ItemStatus.Ignored;
            }
        }
    }

    /// <summary>The result can replace one of the versions, but must not be inside of it, or around it.</summary>
    private static void ThrowIfInside(ChangeableFolder target, FolderSource source)
    {
        if (FolderCompareSession.Locate(target, target.Path) is not { } place || FolderCompareSession.Locate(source, source.Path) is not { } other || place == other) return;
        var comparison = target is ServerFolder ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (place.Length != other.Length && (place.StartsWith(other, comparison) || other.StartsWith(place, comparison)))
            throw new IOException($"The result cannot go there, because '{target.Path}' and '{source.Path}' are inside each other.");
    }
}
