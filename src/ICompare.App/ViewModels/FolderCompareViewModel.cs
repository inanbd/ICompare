using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core;
using ICompare.Core.Folders;

namespace ICompare.App.ViewModels;

/// <summary>One tab that compares two folders.</summary>
public sealed partial class FolderCompareViewModel(IDialogs dialogs, ITabs tabs, IRecycleBin recycleBin) : ComparisonViewModel(dialogs, tabs)
{
    private const int MaxRowsToOpen = 2000;
    private const int MaxListedProblems = 10;

    // Files that were opened from here may have been edited since.
    private readonly HashSet<FolderItem> _opened = [];
    private CancellationTokenSource? _comparing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSession))]
    public partial FolderBrowser? Browser { get; private set; }

    [ObservableProperty]
    public partial FolderCompareMode Mode { get; set; } = FolderCompareOptions.Default.Mode;

    /// <summary>Which names to compare. Takes effect with <see cref="ApplyFilterCommand"/>.</summary>
    [ObservableProperty]
    public partial string Filter { get; set; } = "";

    [ObservableProperty]
    public partial bool ShowOnlyDifferences { get; set; }

    /// <summary>The side that was clicked last. Deleting with the keyboard applies to it.</summary>
    [ObservableProperty]
    public partial CompareSide ActiveSide { get; set; }

    /// <summary>True while files are read in the background.</summary>
    [ObservableProperty]
    public partial bool IsComparing { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryText))]
    public partial double ComparingProgress { get; private set; }

    public static IReadOnlyList<KeyValuePair<FolderCompareMode, string>> Modes { get; } =
    [
        new(FolderCompareMode.ContentsIfDateDiffers, "Size and date, contents if the date differs"),
        new(FolderCompareMode.SizeAndDate, "Size and date only"),
        new(FolderCompareMode.Contents, "Contents of all files"),
    ];

    public override bool ComparesFolders => true;

    public override bool HasSession => Browser is not null;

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
        { SelectedCount: > 1 } browser => $"{browser.SelectedCount:N0} selected",
        { SelectedCount: 1, Current: { } item } browser when browser.IsSelected(item) => FolderTexts.Describe(item),
        _ => "",
    };

    private bool CanChange => !IsBusy && !IsComparing && Browser?.SelectedCount > 0;

    public override void Dispose()
    {
        base.Dispose();
        _comparing?.Cancel();
    }

    /// <summary>Looks again at the files that were opened from here.</summary>
    public override async Task CheckForExternalChangesAsync()
    {
        if (Browser is not { } browser || IsBusy || IsComparing || _opened.Count == 0) return;
        await RunAsync((_, cancellationToken) => browser.Session.RefreshAsync([.. _opened], cancellationToken));
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName == nameof(IsSelected) && IsSelected) _ = CheckForExternalChangesAsync();
    }

    protected override async Task OpenAsync(string left, string right)
    {
        _comparing?.Cancel();
        bool isFirst = true;
        FolderBrowser? opened = null;
        await RunAsync(async (progress, cancellationToken) =>
        {
            var session = await FolderCompareSession.OpenAsync(left, right, GetOptions(), progress, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var browser = new FolderBrowser(session) { ShowsOnlyDifferences = ShowOnlyDifferences };
            isFirst = Browser?.Session.Root.LeftName != session.Root.LeftName || Browser?.Session.Root.RightName != session.Root.RightName;
            if (isFirst) browser.ExpandDifferences(MaxRowsToOpen);
            else browser.Restore(Browser!);

            browser.Changed += (_, _) => OnBrowserChanged();
            (LeftPath, RightPath) = (session.Root.LeftName!, session.Root.RightName!);
            _opened.Clear();
            Browser = opened = browser;
            OnBrowserChanged();
        });
        if (opened is null) return;

        await CompareContentsAsync(opened);
        if (isFirst && opened == Browser && opened is { SelectedCount: 0, CurrentRow: 0 }) opened.ExpandDifferences(MaxRowsToOpen);
        if (opened == Browser && !IsComparing) await CompareAgainAsync();
    }

    private FolderCompareOptions GetOptions() => new() { Mode = Mode, Filter = Filter.Trim() };

    private async Task CompareContentsAsync(FolderBrowser browser)
    {
        using var comparing = new CancellationTokenSource();
        _comparing = comparing;
        IsComparing = true;
        UpdateCommands();
        try
        {
            await browser.Session.CompareContentsAsync(new Progress<double>(value => ComparingProgress = value), comparing.Token);
        }
        catch (OperationCanceledException)
        {
            // Stopped by the user or replaced by a new comparison. What was not read stays "not compared".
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
    private Task ApplyFilterAsync() => CompareAgainAsync();

    partial void OnModeChanged(FolderCompareMode value) => _ = CompareAgainAsync();

    partial void OnShowOnlyDifferencesChanged(bool value)
    {
        if (Browser is not null) Browser.ShowsOnlyDifferences = value;
    }

    private async Task CompareAgainAsync()
    {
        // While something is running, the end of it picks up the latest options.
        if (IsBusy || Browser is not { } browser || browser.Session.Options == GetOptions()) return;
        await OpenAsync(browser.Session.Root.LeftName!, browser.Session.Root.RightName!);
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

    /// <summary>Compares the current pair of files in a tab of their own, or opens or closes the current folder.</summary>
    [RelayCommand]
    private void OpenItem()
    {
        if (Browser?.Current is not { } item) return;
        if (item is FolderNode folder)
        {
            Browser.SetExpanded(folder, !Browser.IsExpanded(folder));
        }
        else if (item.LeftName is null || item.RightName is null)
        {
            ShowNotice($"This file exists only on the {(item.LeftName is null ? "right" : "left")}, so there is nothing to compare it with.");
        }
        else
        {
            _opened.Add(item);
            Tabs.Open(item.GetPath(CompareSide.Left), item.GetPath(CompareSide.Right));
        }
    }

    [RelayCommand(CanExecute = nameof(CanChange))]
    private Task CopyToLeftAsync() => CopyAsync(CompareSide.Left);

    [RelayCommand(CanExecute = nameof(CanChange))]
    private Task CopyToRightAsync() => CopyAsync(CompareSide.Right);

    private Task CopyAsync(CompareSide target) =>
        RunPlanAsync($"Copy to the {Name(target)}", "Copy", "There is nothing to copy. The selected items are the same or missing on the other side.",
            () => FolderPlan.Copy(Browser!.GetSelectedItems(), target));

    /// <summary>Deletes the selected items on the side that was clicked last.</summary>
    [RelayCommand(CanExecute = nameof(CanChange))]
    private Task DeleteAsync()
    {
        var items = Browser!.GetSelectedItems();
        var side = items.Any(item => item.Exists(ActiveSide)) ? ActiveSide : Opposite(ActiveSide);
        return DeleteOnAsync(side);
    }

    [RelayCommand(CanExecute = nameof(CanChange))]
    private Task DeleteLeftAsync() => DeleteOnAsync(CompareSide.Left);

    [RelayCommand(CanExecute = nameof(CanChange))]
    private Task DeleteRightAsync() => DeleteOnAsync(CompareSide.Right);

    private Task DeleteOnAsync(CompareSide side) =>
        RunPlanAsync($"Delete on the {Name(side)}", "Delete", $"None of the selected items exist on the {Name(side)}.",
            () => FolderPlan.Delete(Browser!.GetSelectedItems(), side));

    [RelayCommand(CanExecute = nameof(CanSynchronize))]
    private Task SynchronizeAsync(SyncMode mode)
    {
        string title = mode switch
        {
            SyncMode.UpdateLeft => "Update the left side",
            SyncMode.UpdateRight => "Update the right side",
            SyncMode.UpdateBoth => "Update both sides",
            SyncMode.MirrorToLeft => "Make the left side like the right side",
            _ => "Make the right side like the left side",
        };
        return RunPlanAsync(title, "Synchronise", "There is nothing to do.", () => FolderPlan.Synchronize(Browser!.Session.Root, mode));
    }

    private bool CanSynchronize(SyncMode mode) => !IsBusy && !IsComparing && Browser is not null;

    [RelayCommand]
    private void ShowInExplorer()
    {
        if (Browser?.Current is not { } item) return;
        var side = item.Exists(ActiveSide) ? ActiveSide : Opposite(ActiveSide);
        Dialogs.ShowInExplorer(item.GetPath(side));
    }

    private static string Name(CompareSide side) => side == CompareSide.Left ? "left" : "right";

    private static CompareSide Opposite(CompareSide side) => side == CompareSide.Left ? CompareSide.Right : CompareSide.Left;

    /// <summary>Shows a plan, carries it out if the user agrees, and tells what could not be done.</summary>
    private async Task RunPlanAsync(string title, string action, string nothingToDo, Func<FolderPlan> create)
    {
        var session = Browser!.Session;
        PlanResult? result = null;
        await RunAsync(async (progress, cancellationToken) =>
        {
            if (session.IsOverlapping)
            {
                Dialogs.ShowError("One of these folders is inside the other one, so files cannot be copied or deleted here.");
                return;
            }

            var plan = create();
            if (plan.Actions.Count == 0)
            {
                ShowNotice(plan.Skipped.Count > 0 ? $"{FolderTexts.Count(plan.Skipped.Count, "item")} left out: {plan.Skipped[0].Reason}" : nothingToDo);
                return;
            }

            progress.IsWaitingForUser = true;
            bool isConfirmed = Dialogs.ConfirmPlan(new PlanPreview(title, action, plan, side => recycleBin.IsAvailable(session.Root.GetPath(side))));
            progress.IsWaitingForUser = false;
            if (isConfirmed) result = await session.RunAsync(plan, recycleBin, progress, cancellationToken);
        });

        if (result is not null) Report(result);
        await CompareAgainAsync();
    }

    private void Report(PlanResult result)
    {
        var done = new List<string>();
        if (result.Copied > 0) done.Add($"{FolderTexts.Count(result.Copied, "file")} copied");
        if (result.Deleted > 0) done.Add($"{FolderTexts.Count(result.Deleted, "file")} deleted");
        string summary = (result.WasCancelled ? "Stopped. " : "") + (done.Count == 0 ? "Done" : string.Join(", ", done));
        ShowNotice(summary);
        if (result.Problems.Count == 0) return;

        var lines = result.Problems.Take(MaxListedProblems).Select(problem => problem.Path.Length == 0 ? problem.Message : $"{problem.Path}\n{problem.Message}");
        string more = result.Problems.Count > MaxListedProblems ? $"\n\n…and {result.Problems.Count - MaxListedProblems:N0} more." : "";
        Dialogs.ShowError($"{summary}. {FolderTexts.Count(result.Problems.Count, "problem")}:\n\n{string.Join("\n\n", lines)}{more}");
    }

    protected override void UpdateCommands()
    {
        base.UpdateCommands();
        foreach (var command in new IRelayCommand[]
        {
            NextCommand, PreviousCommand, CopyToLeftCommand, CopyToRightCommand, DeleteCommand, DeleteLeftCommand, DeleteRightCommand, SynchronizeCommand,
        })
        {
            command.NotifyCanExecuteChanged();
        }
    }

    private void OnBrowserChanged()
    {
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(SelectionText));
        UpdateCommands();
    }
}
