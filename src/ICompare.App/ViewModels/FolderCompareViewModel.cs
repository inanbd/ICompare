using System.ComponentModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core;
using ICompare.Core.Automation;
using ICompare.Core.Folders;
using ICompare.Core.Reports;
using ICompare.Core.Servers;
using ICompare.Core.Settings;
using ICompare.Core.Snapshots;
using ICompare.Core.Text;

namespace ICompare.App.ViewModels;

/// <summary>One tab that compares two folders or archives.</summary>
public sealed partial class FolderCompareViewModel : FolderTabViewModel
{
    private const int MaxRowsToOpen = 2000;

    private readonly SettingsFile _settings;

    // What was opened from here may have been changed since.
    private readonly HashSet<FolderItem> _opened = [];
    private CancellationTokenSource? _comparing;

    // What a saved comparison begins with, until the folders are open.
    private SavedFolderOptions _start = new();

    public FolderCompareViewModel(IDialogs dialogs, ITabs tabs, IRecycleBin recycleBin, UndoStore undoStore, SettingsFile settings)
        : base(dialogs, tabs, recycleBin, undoStore)
    {
        _settings = settings;
        Columns = settings.Read().FolderColumns;
        ColumnChoices = [.. Enum.GetValues<FolderColumn>().Where(column => column != FolderColumn.Name).Select(column => new ColumnChoice(this, column))];
        settings.Changed += OnSettingsChanged;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSession), nameof(LeftDescription), nameof(RightDescription))]
    public partial FolderBrowser? Browser { get; private set; }

    /// <summary>What the list shows next to the names. It is the same in all tabs.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<FolderColumn> Columns { get; private set; }

    /// <summary>Everything that the list can show.</summary>
    public IReadOnlyList<ColumnChoice> ColumnChoices { get; }

    [ObservableProperty]
    public partial FolderCompareMode Mode { get; set; } = FolderCompareOptions.Default.Mode;

    /// <summary>Which names to compare. Takes effect with <see cref="ApplyFilterCommand"/>.</summary>
    [ObservableProperty]
    public partial string Filter { get; set; } = "";

    /// <summary>Which files to compare, by size and date.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailsText))]
    public partial DetailFilter Details { get; private set; } = DetailFilter.None;

    /// <summary>What the button for filters shows. It is null as long as sizes and dates do not matter.</summary>
    public string? DetailsText => Details.IsEmpty ? null : FolderTexts.Describe(Details);

    /// <summary>Which items are in the list.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsDifferences))]
    public partial ItemFilter Shown { get; set; }

    /// <summary>What the button for differences shows. It is the last choice from its menu.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DifferencesText))]
    public partial ItemFilter Differences { get; private set; } = ItemFilter.Differences;

    public bool ShowsDifferences
    {
        get => Shown is not (ItemFilter.All or ItemFilter.Same);
        set
        {
            if (value) Shown = Differences;
        }
    }

    public string DifferencesText => Differences switch
    {
        ItemFilter.Changed => "Diffs: on both sides",
        ItemFilter.OneSided => "Diffs: on one side",
        ItemFilter.LeftNewer => "Diffs: left newer",
        ItemFilter.LeftOnly => "Diffs: left only",
        ItemFilter.LeftNewerOrOnly => "Diffs: left newer or only",
        ItemFilter.RightNewer => "Diffs: right newer",
        ItemFilter.RightOnly => "Diffs: right only",
        ItemFilter.RightNewerOrOnly => "Diffs: right newer or only",
        _ => "Diffs",
    };

    /// <summary>True if the sides are archives themselves and not folders, so that they can be shown in other ways too.</summary>
    [ObservableProperty]
    public partial bool ComparesFiles { get; private set; }

    /// <summary>True while files are read in the background.</summary>
    [ObservableProperty]
    public partial bool IsComparing { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryText))]
    public partial double ComparingProgress { get; private set; }

    public static IReadOnlyList<KeyValuePair<FolderCompareMode, string>> Modes { get; } =
    [
        new(FolderCompareMode.ContentsIfDateDiffers, "Size and date, contents if dates differ"),
        new(FolderCompareMode.SizeAndDate, "Size and date only"),
        new(FolderCompareMode.Contents, "Contents of all files"),
    ];

    public override TabKind Kind => TabKind.Folders;

    public override bool HasSession => Browser is not null;

    public override string StartHint => "Choose both sides above, or drop two folders here. ZIP and 7z archives and snapshots open like folders. The network button finds folders on servers."
        + (OffersSynchronizing ? " Then you choose how to synchronise, and see everything that will be copied or deleted before it happens." : "");

    /// <summary>True if the user came here to synchronise, and is asked how as soon as the folders are compared.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StartHint))]
    public partial bool OffersSynchronizing { get; set; }

    /// <summary>Raised when it is time to choose how to synchronise.</summary>
    public event EventHandler? SynchronizingOffered;

    /// <summary>The side with the selected items. What the user does applies to it.</summary>
    public CompareSide ActiveSide => Browser?.Side ?? CompareSide.Left;

    /// <summary>What kind of archive or snapshot the left side is. Empty if it is a folder.</summary>
    public string LeftDescription => Describe(CompareSide.Left);

    public string RightDescription => Describe(CompareSide.Right);

    public string SummaryText
    {
        get
        {
            if (Browser is null) return "";
            var root = Browser.Session.Root;
            int different = root.GetCount(ItemStatus.Different) + root.GetCount(ItemStatus.LeftNewer) + root.GetCount(ItemStatus.RightNewer);
            var parts = new List<string>();
            Add(different, "different");
            Add(root.GetCount(ItemStatus.LeftOnly), "only on the left");
            Add(root.GetCount(ItemStatus.RightOnly), "only on the right");
            Add(root.GetCount(ItemStatus.Unreadable), "could not be read");
            Add(root.GetCount(ItemStatus.Same), "the same");
            Add(root.GetCount(ItemStatus.Ignored), "ignored");
            if (!IsComparing) Add(root.GetCount(ItemStatus.Pending), "not compared");
            string text = parts.Count == 0 ? "Nothing to compare" : string.Join(", ", parts);
            return IsComparing ? $"Reading files… {ComparingProgress:P0}   {text}" : text;

            void Add(int count, string description)
            {
                if (count > 0) parts.Add($"{count:N0} {description}");
            }
        }
    }

    public string SelectionText => Browser switch
    {
        { SelectedCount: > 1 } browser => $"{browser.SelectedCount:N0} selected on the {Name(browser.Side)}",
        { SelectedCount: 1, Current: { } item } browser when browser.IsSelected(item, browser.Side) => FolderTexts.Describe(item),
        _ => "",
    };

    protected override (string Left, string Right)? Folders => Browser is { Session.Root: var root } ? (root.LeftName!, root.RightName!) : null;

    protected override bool CanChangeFiles => base.CanChangeFiles && !IsComparing;

    private bool HasSelection => !IsBusy && !IsComparing && Browser is { SelectedCount: > 0 };

    /// <summary>True if the selected items can be copied to a side, which must not be the one that they are on. Archives can only be read.</summary>
    private bool CanCopyTo(CompareSide side) => HasReadableSelection && side != ActiveSide && Browser!.Session.CanChange(side);

    /// <summary>True if the selected items are more than what a snapshot remembers of them.</summary>
    private bool HasReadableSelection => HasSelection && Browser!.Session.CanOpen(ActiveSide);

    /// <summary>False if one of the sides is a snapshot.</summary>
    private bool HasContents => Browser is { Session: var session } && session.CanOpen(CompareSide.Left) && session.CanOpen(CompareSide.Right);

    private string Describe(CompareSide side) =>
        Browser?.Session is not { } session || session.GetDescription(side) is not { Length: > 0 } kind ? "" : session.CanOpen(side) ? $"{kind}, read-only" : kind;

    public override void Dispose()
    {
        base.Dispose();
        _settings.Changed -= OnSettingsChanged;
        _comparing?.Cancel();
        Browser?.Versions.Stop();
    }

    /// <summary>Looks again at the files and folders that were opened from here.</summary>
    public override async Task CheckForExternalChangesAsync()
    {
        FindLastAction(); // Another window can have done something.
        if (Browser is not { } browser || IsBusy || IsComparing || _opened.Count == 0) return;
        await RunAsync((_, cancellationToken) => browser.Session.RefreshAsync([.. _opened], cancellationToken));
    }

    protected override Task RescanAsync(IReadOnlyList<string> paths) => Browser!.Session.RescanPathsAsync(paths, CancellationToken.None);

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName == nameof(IsSelected) && IsSelected) _ = CheckForExternalChangesAsync();
        if (e.PropertyName is nameof(LeftPath) or nameof(RightPath)) TakeSnapshotCommand.NotifyCanExecuteChanged();
    }

    protected override async Task OpenAsync(string left, string right)
    {
        _comparing?.Cancel();
        bool isFirst = true;
        FolderBrowser? opened = null;
        string? problem = null;
        await RunAsync(async (progress, cancellationToken) =>
        {
            bool areFiles = await Task.Run(() => IsFile(left) && IsFile(right), cancellationToken);
            FolderCompareSession session;
            try
            {
                session = await FolderCompareSession.OpenAsync(left, right, GetOptions(left, right), progress, cancellationToken);
            }
            catch (NotSupportedException e) when (areFiles)
            {
                problem = e.Message;
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var browser = new FolderBrowser(session) { Filter = Shown, Sort = Browser?.Sort ?? _start.Sort };
            KeepOrderVisible(browser);
            isFirst = Browser?.Session.Root.LeftName != session.Root.LeftName || Browser?.Session.Root.RightName != session.Root.RightName;
            if (isFirst) browser.ExpandDifferences(MaxRowsToOpen);
            else browser.Restore(Browser!);

            browser.Changed += (_, _) => OnBrowserChanged();
            (LeftPath, RightPath) = (session.Root.LeftName!, session.Root.RightName!);
            _opened.Clear();
            CancelPickingCommand.Execute(null);
            ComparesFiles = areFiles;
            Browser?.Versions.Stop();
            Browser = opened = browser;
            FindLastAction();
            OnBrowserChanged();
        });
        if (problem is not null) await ReplaceAsync(problem);
        if (opened is null) return;

        await CompareContentsAsync(opened);
        if (isFirst && opened == Browser && opened is { SelectedCount: 0, CurrentRow: 0 }) opened.ExpandDifferences(MaxRowsToOpen);
        if (opened == Browser && !IsComparing) await UpdateAsync();
        if (!OffersSynchronizing || opened != Browser || IsComparing || IsBusy) return;
        OffersSynchronizing = false;
        SynchronizingOffered?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>What the user ignored or aligned stays that way as long as the folders are the same ones.</summary>
    private FolderCompareOptions GetOptions(string left, string right)
    {
        var options = Browser is null ? _start.ToCompareOptions() : FolderCompareOptions.Default;
        if (Browser is { Session: { Root: var root, Options: var current } })
        {
            if (IsSame(root.LeftName!, left) && IsSame(root.RightName!, right)) options = current;
            else if (IsSame(root.LeftName!, right) && IsSame(root.RightName!, left)) options = current.Swap();
        }

        return options with { Mode = Mode, Filter = Filter.Trim(), Details = Details };

        static bool IsSame(string path, string other) => string.Equals(path, other, StringComparison.OrdinalIgnoreCase);
    }

    protected override void UseOptions(SavedComparison saved)
    {
        if (saved.Folders is not { } options) return;
        _start = options;
        (Mode, Filter, Details, Shown) = (options.Mode, options.Filter, options.Details ?? DetailFilter.None, options.Shown);
    }

    protected override SavedComparison AddOptions(SavedComparison comparison)
    {
        var options = Browser?.Session.Options ?? _start.ToCompareOptions();
        return comparison with { Folders = SavedFolderOptions.Create(options with { Mode = Mode, Filter = Filter.Trim(), Details = Details }, Shown, Browser?.Sort ?? _start.Sort) };
    }

    protected override bool CanReport => Browser is not null && !IsComparing;

    protected override string? ReportScope => ShowsDifferences && Shown != ItemFilter.Differences ? $"Only the differences that the list shows ({ShownText})" : base.ReportScope;

    protected override ReportDraft CreateReport(bool showsAll)
    {
        var browser = Browser!;
        var (session, sort, shown) = (browser.Session, browser.Sort, showsAll ? ItemFilter.All : ShowsDifferences ? Shown : ItemFilter.Differences);
        var notes = new List<string> { $"Compared by: {Modes.First(mode => mode.Key == session.Options.Mode).Value.ToLowerInvariant()}." };
        if (session.Options.Filter.Length > 0) notes.Add($"Only these names: {session.Options.Filter}");
        if (!session.Options.Details.IsEmpty) notes.Add($"Only these files: {FolderTexts.Describe(session.Options.Details)}");
        if (shown == ItemFilter.Differences) notes.Add("What is the same on both sides is left out.");
        else if (!showsAll) notes.Add($"Only a part of the differences is listed: {ShownText}.");

        // The rows are made right now, because the list can be changed while the report is being written.
        var table = ReportTables.Create(session, shown, sort, browser.Versions);
        var (left, right) = (Describe(CompareSide.Left), Describe(CompareSide.Right));
        return new ReportDraft("Comparison of two folders", SummaryText, notes, (side, _, _) => side == CompareSide.Left ? left : right, _ => [table]);

        ReportSource Describe(CompareSide side)
        {
            var items = FolderCompareSession.WithContents(session.Root.Children).Where(item => item.Exists(side)).ToLookup(item => item is FolderNode);
            var details = new List<string>
            {
                $"{FolderTexts.Count(items[false].Count(), "file")} and {FolderTexts.Count(items[true].Count(), "folder")}, {FolderTexts.FormatSize(session.Root.GetSize(side))}",
            };
            if (session.GetDescription(side) is { Length: > 0 } kind) details.Insert(0, kind);
            return new ReportSource(session.Root.GetName(side)!, details);
        }
    }

    /// <summary>What the list shows if it does not show all differences.</summary>
    private string ShownText => DifferencesText[(DifferencesText.IndexOf(' ') + 1)..];

    /// <summary>Reads the files that have not been compared yet.</summary>
    private Task CompareContentsAsync(FolderBrowser browser) => CompareContentsAsync((progress, cancellationToken) => browser.Session.CompareContentsAsync(progress, cancellationToken));

    /// <summary>Reads files in the background, while the user goes on.</summary>
    /// <returns>False if it was stopped.</returns>
    private async Task<bool> CompareContentsAsync(Func<IProgress<double>, CancellationToken, Task> compare)
    {
        using var comparing = new CancellationTokenSource();
        _comparing = comparing;
        IsComparing = true;
        UpdateCommands();
        try
        {
            var progress = new Progress<double>(value => ComparingProgress = value);
            await compare(progress, comparing.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            // Stopped by the user or replaced by a new comparison. What was not read stays "not compared".
            return false;
        }
        finally
        {
            if (_comparing == comparing)
            {
                _comparing = null;
                IsComparing = false;
                ComparingProgress = 0;
                OnBrowserChanged();
            }
        }
    }

    /// <summary>Stops reading files. The results so far are kept.</summary>
    [RelayCommand]
    private void Stop() => _comparing?.Cancel();

    [RelayCommand]
    private Task ApplyFilterAsync() => UpdateAsync();

    /// <summary>Lets the user choose files by name, size and date.</summary>
    [RelayCommand]
    private Task ChooseFiltersAsync()
    {
        var question = new FilterViewModel(Filter, Details);
        if (!Dialogs.Ask(question)) return Task.CompletedTask;
        (Filter, Details) = (question.Names.Trim(), question.GetDetails());
        return UpdateAsync();
    }

    /// <summary>Compares files of all sizes and dates again.</summary>
    [RelayCommand]
    private Task ClearDetailsAsync()
    {
        Details = DetailFilter.None;
        return UpdateAsync();
    }

    partial void OnModeChanged(FolderCompareMode value) => _ = UpdateAsync();

    /// <summary>Shows only some of the items.</summary>
    [RelayCommand]
    private void Show(ItemFilter filter) => Shown = filter;

    partial void OnShownChanged(ItemFilter value)
    {
        if (ShowsDifferences) Differences = value;
        if (Browser is not null) Browser.Filter = value;
    }

    protected override async Task UpdateAsync()
    {
        // While something is running, the end of it picks up the latest options.
        if (IsBusy || Browser is not { Session: var session }) return;
        string left = session.Root.LeftName!, right = session.Root.RightName!;
        if (session.Options != GetOptions(left, right)) await OpenAsync(left, right);
    }

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private void Next() => Browser!.GoTo(Browser.FindDifference(1)!);

    private bool CanGoNext() => !IsBusy && Browser?.FindDifference(1) is not null;

    [RelayCommand(CanExecute = nameof(CanGoPrevious))]
    private void Previous() => Browser!.GoTo(Browser.FindDifference(-1)!);

    private bool CanGoPrevious() => !IsBusy && Browser?.FindDifference(-1) is not null;

    [RelayCommand]
    private void ExpandAll() => Browser?.ExpandAll();

    [RelayCommand]
    private void CollapseAll() => Browser?.CollapseAll();

    /// <summary>Shows the current file or pair of files in a tab of its own, or opens or closes the current folder.</summary>
    [RelayCommand]
    private void OpenItem()
    {
        if (Browser?.Current is not { } item) return;
        if (item is FolderNode folder)
        {
            Browser.SetExpanded(folder, !Browser.IsExpanded(folder));
        }
        else if (HasContents)
        {
            OpenFile(item, null);
        }
        else
        {
            ShowNotice("A snapshot remembers names, sizes and dates, but not what is in the files");
        }
    }

    [RelayCommand]
    private void BrowseArchive(CompareSide side)
    {
        bool isLeft = side == CompareSide.Left;
        if (Dialogs.PickArchive(GetPathOnDisk(isLeft ? LeftPath : RightPath)) is not { } path) return;
        if (isLeft) LeftPath = path;
        else RightPath = path;
        AddOriginal(path);
    }

    /// <summary>Writes down how a folder looks now, so that it can be compared later.</summary>
    [RelayCommand(CanExecute = nameof(CanTakeSnapshot))]
    private async Task TakeSnapshotAsync(CompareSide side)
    {
        string folder = CleanPath(GetPath(side));
        var question = new SnapshotViewModel(folder, Filter.Trim());
        if (!Dialogs.Ask(question) || Dialogs.PickSnapshotFile($"{GetFileName(folder)} {DateTime.Today:yyyy-MM-dd}") is not { } file) return;
        SnapshotResult? result = null;
        await RunAsync(async (progress, cancellationToken) => result = await Snapshot.CreateAsync(folder, file, question.GetOptions(), progress, cancellationToken));
        if (result is null) return;
        Report($"Snapshot of {FolderTexts.Count(result.Files, "file")} saved{(result.Problems.Count > 0 ? ", but not everything could be read" : "")}", result.Problems);
    }

    private bool CanTakeSnapshot(CompareSide side) =>
        !IsBusy && CleanPath(GetPath(side)) is { Length: > 0 } path && !NoFile.Is(path) && !path.EndsWith(Snapshot.Extension, StringComparison.OrdinalIgnoreCase);

    private string GetPath(CompareSide side) => side == CompareSide.Left ? LeftPath : RightPath;

    [RelayCommand(CanExecute = nameof(CanCopyToLeft))]
    private Task CopyToLeftAsync() => CopyAsync(CompareSide.Left);

    private bool CanCopyToLeft() => CanCopyTo(CompareSide.Left);

    [RelayCommand(CanExecute = nameof(CanCopyToRight))]
    private Task CopyToRightAsync() => CopyAsync(CompareSide.Right);

    private bool CanCopyToRight() => CanCopyTo(CompareSide.Right);

    private Task CopyAsync(CompareSide target) =>
        RunPlanAsync($"Copy to the {Name(target)}", "Copy", "There is nothing to copy. The selected items are the same on both sides.",
            () => FolderPlan.Copy(Browser!.GetSelectedItems(), target, file => Browser.IsShown(file) || file.Status == ItemStatus.Pending));

    [RelayCommand(CanExecute = nameof(CanChangeSelection))]
    private Task DeleteAsync() =>
        RunPlanAsync($"Delete on the {Name(ActiveSide)}", "Delete", "There is nothing to delete.", () => FolderPlan.Delete(Browser!.GetSelectedItems(), ActiveSide));

    /// <summary>True if the selected items can be deleted, renamed and so on.</summary>
    private bool CanChangeSelection() => HasSelection && Browser!.Session.CanChange(ActiveSide);

    [RelayCommand(CanExecute = nameof(CanSynchronize))]
    private Task SynchronizeAsync(SyncMode mode) => SynchronizeAsync(mode, null);

    /// <param name="items">The only items to change, or null for all.</param>
    private Task SynchronizeAsync(SyncMode mode, IReadOnlyList<FolderItem>? items)
    {
        string title = SyncJob.Describe(mode);
        return items is null
            ? RunPlanAsync(title, "Synchronise", "There is nothing to do.", () => FolderPlan.Synchronize(Browser!.Session.Root, mode))
            : RunPlanAsync($"{title}, only the selected items", "Synchronise", "There is nothing to do.", () => FolderPlan.Synchronize(items, mode));
    }

    private bool CanSynchronize(SyncMode mode) => !IsBusy && !IsComparing && Browser is { Session: var session } && HasContents
        && (mode is SyncMode.UpdateRight or SyncMode.MirrorToRight || session.CanChange(CompareSide.Left))
        && (mode is SyncMode.UpdateLeft or SyncMode.MirrorToLeft || session.CanChange(CompareSide.Right));

    /// <summary>Lets the user choose when to synchronise the folders without a window. Afterwards they are on the start page.</summary>
    [RelayCommand(CanExecute = nameof(CanAutomate))]
    private void Automate()
    {
        if (Tabs.SaveJob(CreateSaved() with { Name = Saved?.Name ?? GetTitle() }, isNew: Saved is null) is not { Sync: { } job } saved) return;
        Saved = saved;
        ShowNotice($"“{saved.Name}” is on the start page, and synchronises {SyncTexts.Describe(job.Schedule)}");
    }

    private bool CanAutomate() => CanSaveComparison() && (Browser is null || HasContents);

    [RelayCommand(CanExecute = nameof(CanShowInExplorer))]
    private void ShowInExplorer() => Dialogs.ShowInExplorer(GetPathOnDisk(GetCurrentPath()!));

    private bool CanShowInExplorer() => GetCurrentPath() is { } path && !ServerPath.Is(path);

    private string? GetCurrentPath() => Browser?.Current is { } item && item.Exists(ActiveSide) ? item.GetPath(ActiveSide) : null;

    private static string Name(CompareSide side) => side == CompareSide.Left ? "left" : "right";

    private static CompareSide Opposite(CompareSide side) => side == CompareSide.Left ? CompareSide.Right : CompareSide.Left;

    /// <summary>A plan with the way to carry it out.</summary>
    /// <param name="Hidden">How many of the files are not in the list because of the filter.</param>
    /// <param name="Folder">Where files go if it is not the other side.</param>
    private sealed record PlanJob(FolderPlan Plan, Func<IProgress<double>, CancellationToken, UndoRecorder?, Task<PlanResult>> RunAsync, int Hidden, string? Folder = null);

    /// <summary>Shows a plan for the two sides, and carries it out if the user agrees.</summary>
    private Task RunPlanAsync(string title, string action, string nothingToDo, Func<FolderPlan> create)
    {
        var session = Browser!.Session;
        return RunPlanAsync(title, action, nothingToDo, _ =>
        {
            if (session.IsOverlapping) throw new InvalidOperationException("One of these folders is inside the other one, so files cannot be copied or deleted here.");
            var plan = create();
            int hidden = plan.Actions.Where(step => step.Kind != FileActionKind.CreateFolder).Sum(step => CountHidden([step.Item], step.Kind == FileActionKind.Delete ? step.Target : null));
            return Task.FromResult(new PlanJob(plan, (progress, token, undo) => session.RunAsync(plan, RecycleBin, progress, token, undo), hidden));
        });
    }

    /// <summary>How many files in these items the filter hides.</summary>
    /// <param name="side">Counts only files that exist there.</param>
    private int CountHidden(IEnumerable<FolderItem> items, CompareSide? side) =>
        FolderCompareSession.WithContents(items).Count(item => item is not FolderNode && (side is null || item.Exists(side.Value)) && !Browser!.IsShown(item));

    /// <summary>Shows a plan, carries it out if the user agrees, and tells what could not be done.</summary>
    private async Task RunPlanAsync(string title, string action, string nothingToDo, Func<CancellationToken, Task<PlanJob>> create)
    {
        var session = Browser!.Session;
        PlanResult? result = null;
        await RunAsync(async (progress, cancellationToken) =>
        {
            var job = await create(cancellationToken);
            var plan = job.Plan;
            if (plan.Actions.Count == 0)
            {
                ShowNotice(plan.Skipped.Count > 0 ? $"{FolderTexts.Count(plan.Skipped.Count, "item")} left out: {plan.Skipped[0].Reason}" : nothingToDo);
                return;
            }

            progress.IsWaitingForUser = true;
            var preview = new PlanPreview(title, action, plan, side => RecycleBin.IsAvailable(session.Root.GetPath(side)), job.Hidden, job.Folder, UndoStore);
            bool isConfirmed = Dialogs.ConfirmPlan(preview);
            progress.IsWaitingForUser = false;
            if (!isConfirmed) return;
            result = preview is { HasOldVersions: true, IsUndoable: false }
                ? await job.RunAsync(progress, cancellationToken, null)
                : await RecordAsync(title, undo => job.RunAsync(progress, cancellationToken, undo), job.Folder);
        });

        if (result is not null) Report(result);
        await UpdateAsync();
    }

    protected override void UpdateCommands()
    {
        base.UpdateCommands();
        foreach (var command in new IRelayCommand[]
        {
            NextCommand, PreviousCommand, CopyToLeftCommand, CopyToRightCommand, DeleteCommand, SynchronizeCommand, AutomateCommand, TakeSnapshotCommand,
            ShowInExplorerCommand,
        })
        {
            command.NotifyCanExecuteChanged();
        }

        UpdateMenu();
        foreach (var command in MenuCommands) command.NotifyCanExecuteChanged();
    }

    /// <summary>Adds a column to all lists, or takes it away.</summary>
    internal void ShowColumn(FolderColumn column, bool isShown)
    {
        try
        {
            _settings.Change(settings => settings with
            {
                FolderColumns = [.. settings.FolderColumns.Where(shown => shown != column), .. isShown ? [column] : Array.Empty<FolderColumn>()],
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Dialogs.ShowError($"The columns cannot be changed. {e.Message}");
        }
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        var columns = _settings.Read().FolderColumns;
        if (columns.SequenceEqual(Columns)) return;
        Columns = columns;
        foreach (var choice in ColumnChoices) choice.Refresh();
        if (Browser is { } browser) KeepOrderVisible(browser);
    }

    /// <summary>Goes back to the order of the names if the rows are sorted by something that the list does not show.</summary>
    private void KeepOrderVisible(FolderBrowser browser)
    {
        if (browser.Sort.Column != FolderColumn.Name && !Columns.Contains(browser.Sort.Column)) browser.Sort = default;
    }

    private void OnBrowserChanged()
    {
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(SelectionText));
        UpdateCommands();
    }
}
