using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core;
using ICompare.Core.Folders;
using ICompare.Core.Merge;
using ICompare.Core.Servers;
using ICompare.Core.Settings;
using ICompare.Core.Text;

namespace ICompare.App.ViewModels;

/// <summary>One tab that merges two versions of a whole folder.</summary>
public sealed partial class FolderMergeViewModel(IDialogs dialogs, ITabs tabs, IRecycleBin recycleBin, UndoStore undoStore)
    : FolderTabViewModel(dialogs, tabs, recycleBin, undoStore), IMergeTab
{
    private const int MaxRowsToOpen = 2000;

    private readonly Dictionary<FolderMergeItem, FolderMergeRow> _rows = [];
    private readonly List<string> _mergedFolders = [];

    // The paths and the filter that the list was made with.
    private (string Left, string Base, string Right) _opened;
    private string _openedFilter = "";

    // True if closing the tab would lose what the user has decided.
    private bool _hasUnwritten;

    /// <summary>The folder that both sides started from. May be empty if there is none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty), nameof(Title))]
    public partial string BasePath { get; set; } = "";

    /// <summary>The folder for the result. The user is asked for it if it is empty.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty), nameof(Title))]
    public partial string OutputPath { get; set; } = "";

    /// <summary>Which names to merge. Takes effect with <see cref="ApplyFilterCommand"/>.</summary>
    [ObservableProperty]
    public partial string Filter { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSession), nameof(LeftDescription), nameof(BaseDescription), nameof(RightDescription))]
    public partial FolderMergeBrowser? Browser { get; private set; }

    /// <summary>Which items are in the list.</summary>
    [ObservableProperty]
    public partial FolderMergeFilter Shown { get; set; }

    /// <summary>The item with the cursor. It is the first one if several are selected.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectionText), nameof(OpenText))]
    public partial FolderMergeRow? Current { get; set; }

    /// <summary>All selected items. Set by the list.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectionText))]
    public partial IReadOnlyList<FolderMergeRow> Selection { get; set; } = [];

    /// <summary>What is visible at the moment.</summary>
    public ObservableList<FolderMergeRow> Rows { get; } = [];

    public override TabKind Kind => TabKind.FolderMerge;

    public override bool HasSession => Browser is not null;

    public override bool IsEmpty => base.IsEmpty && BasePath.Length == 0 && OutputPath.Length == 0;

    public override string StartHint =>
        "Choose the two versions above and the folder that both started from. Without that one, you decide about every file that differs. ZIP and 7z archives open like folders, and the base can be a snapshot too. "
        + "Nothing is changed before you have seen and written the result.";

    public override string StartLabel => "Merge";

    /// <summary>What was found without asking can be found again, so only decisions count.</summary>
    public override bool HasUnsavedChanges => Browser is not null && _hasUnwritten;

    public string LeftDescription => Describe(CompareSide.Left);

    public string BaseDescription => Describe(CompareSide.Base);

    public string RightDescription => Describe(CompareSide.Right);

    public string SummaryText
    {
        get
        {
            if (Session?.Root is not { } root) return "";
            if (root.ChangeCount == 0) return root.ProblemCount > 0 ? $"No changes, {root.ProblemCount:N0} could not be read" : "No changes";
            int all = root.ConflictCount, open = root.OpenCount, others = root.ChangeCount - all;
            string text = all == 0 ? "No conflicts"
                : open == 0 ? (all == 1 ? "The conflict is decided" : $"All {all:N0} conflicts are decided")
                : open == all ? $"{FolderTexts.Count(all, "conflict")} to decide"
                : $"{open:N0} of {all:N0} conflicts left to decide";
            if (others > 0) text += $", {FolderTexts.Count(others, all > 0 ? "other change" : "change")}";
            return root.ProblemCount > 0 ? $"{text}, {root.ProblemCount:N0} could not be read" : text;
        }
    }

    /// <summary>Says why the list is empty.</summary>
    public string EmptyText => Browser is null || Rows.Count > 0 ? ""
        : Shown == FolderMergeFilter.Conflicts && Session!.Root.ChangeCount > 0 ? "There are no conflicts"
        : Shown == FolderMergeFilter.All ? "The folders are empty"
        : "None of the versions has changed anything";

    public string SelectionText => Selection.Count > 1 ? $"{Selection.Count:N0} selected" : Current?.Describe() ?? "";

    /// <summary>What a double click does.</summary>
    public string OpenText => Current is not { Item: var item } ? "Open"
        : item.IsFolder ? Current.IsExpanded ? "Close the folder" : "Open the folder"
        : Session!.CanMerge(item) ? "Merge line by line…"
        : "Show what was changed";

    /// <summary>Raised when the list should show the current row, and take the keyboard.</summary>
    public event EventHandler? RowRequested;

    // The window's shortcuts call the commands of all tabs by the same names.
    public IRelayCommand CopyToLeftCommand => TakeLeftCommand;

    public IRelayCommand CopyToRightCommand => TakeRightCommand;

    public IRelayCommand SaveCommand => WriteCommand;

    protected override (string Left, string Right)? Folders => Browser is null ? null : (_opened.Left, _opened.Right);

    private FolderMergeSession? Session => Browser?.Session;

    private IEnumerable<FolderMergeItem> SelectedItems => Selection.Select(row => row.Item);

    public bool IsMerged(string path) => path.Length == 0 ? _mergedFolders.Count > 0 : _mergedFolders.Exists(folder => AnyPath.AreEqual(folder, path));

    public override void Dispose()
    {
        base.Dispose();
        Session?.Dispose();
        Browser = null;
    }

    public override void Drop(IReadOnlyList<string> paths, double position)
    {
        if (paths.Count == 1)
        {
            if (position < 1.0 / 3) LeftPath = paths[0];
            else if (position < 2.0 / 3) BasePath = paths[0];
            else RightPath = paths[0];
            return;
        }

        // The base is the odd one out, so only three folders can be told apart from two.
        (LeftPath, RightPath) = (paths[0], paths[^1]);
        if (paths.Count > 2) BasePath = paths[1];
    }

    public override Task CheckForExternalChangesAsync()
    {
        FindLastAction(); // Another window can have done something.
        return Task.CompletedTask;
    }

    protected override string GetTitle() => IsEmpty ? "New folder merge" : Describe(Kind, LeftPath, RightPath, OutputPath);

    protected override HistoryEntry CreateHistoryEntry() => base.CreateHistoryEntry() with { Base = CleanPath(BasePath), Output = CleanPath(OutputPath) };

    protected override void UseOptions(SavedComparison saved) => Filter = saved.Folders?.Filter ?? "";

    protected override SavedComparison AddOptions(SavedComparison comparison) => comparison with { Folders = new SavedFolderOptions { Filter = Filter.Trim() } };

    /// <summary>Reading the same folders again keeps the decisions.</summary>
    protected override Task<bool> ConfirmReplaceAsync() =>
        Browser is not null && _opened == (CleanPath(LeftPath), CleanPath(BasePath), CleanPath(RightPath)) ? Task.FromResult(true) : ConfirmCloseAsync();

    protected override async Task OpenAsync(string left, string right)
    {
        var paths = (left, CleanPath(BasePath), right);
        string filter = Filter.Trim();
        await RunAsync(async (progress, cancellationToken) =>
        {
            string basis = paths.Item2.Length == 0 ? NoFile.Path : paths.Item2;
            var session = await FolderMergeSession.OpenAsync(left, basis, right, filter, found: progress, progress: progress, cancellationToken: cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                session.Dispose();
                return;
            }

            _openedFilter = filter;
            Show(session, paths);
        });

        // While the folders were read, the user can have typed another one.
        await UpdateAsync();
    }

    private void Show(FolderMergeSession session, (string Left, string Base, string Right) paths)
    {
        var browser = new FolderMergeBrowser(session) { Filter = Shown };
        string? current = null;
        if (Browser is { } old && _opened == paths)
        {
            current = Current?.Item.GetRelativePath();
            session.Restore(old.Session);
            browser.Restore(old);
        }
        else
        {
            browser.ExpandAll(MaxRowsToOpen);
            _hasUnwritten = false;
        }

        Session?.Dispose();
        _opened = paths;
        _rows.Clear();
        Browser = browser;
        FindLastAction();
        session.Changed += (_, _) => OnDecided();
        ShowRows();

        // The first conflict is what the user came for.
        var start = current is null ? session.FindOpen(null, 1) : session.Root.Enumerate().FirstOrDefault(item => item.GetRelativePath() == current);
        if (start is not null && _rows.TryGetValue(start, out var row) && Rows.Contains(row)) Current = row;
        else Current = Rows.FirstOrDefault();
        RowRequested?.Invoke(this, EventArgs.Empty);
        OnListChanged();
    }

    private void ShowRows()
    {
        var browser = Browser!;
        var item = Current?.Item;
        var visible = new HashSet<FolderMergeItem>();
        var rows = new List<FolderMergeRow>();
        foreach (var (child, depth) in browser.GetRows(browser.Session.Root))
        {
            if (!_rows.TryGetValue(child, out var row)) _rows.Add(child, row = new FolderMergeRow(child, depth, browser));
            rows.Add(row);
            visible.Add(child);
        }

        Rows.Update(rows);
        foreach (var row in Rows) row.Refresh();

        // If the cursor was in a folder that is closed now, it goes to that folder.
        while (item is not null && !visible.Contains(item)) item = item.Parent;
        Current = item is null ? Rows.FirstOrDefault() : _rows[item];
        RowRequested?.Invoke(this, EventArgs.Empty);
        OnListChanged();
    }

    private void OnDecided()
    {
        _hasUnwritten = Session!.HasDecisions;
        foreach (var row in Rows) row.Refresh();
        OnListChanged();
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(Title));
    }

    private void OnListChanged()
    {
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(SelectionText));
        OnPropertyChanged(nameof(OpenText));
        OnPropertyChanged(nameof(EmptyText));
        UpdateCommands();
    }

    partial void OnShownChanged(FolderMergeFilter value)
    {
        if (Browser is null) return;
        Browser.Filter = value;
        ShowRows();
    }

    partial void OnSelectionChanged(IReadOnlyList<FolderMergeRow> value) => UpdateCommands();

    private string Describe(CompareSide side) => Session?.GetDescription(side) ?? "";

    /// <summary>Uses the filter that the user has typed.</summary>
    [RelayCommand]
    private Task ApplyFilterAsync() => UpdateAsync();

    protected override async Task UpdateAsync()
    {
        // While something is running, the end of it picks up the latest filter.
        if (!IsBusy && Browser is not null && _openedFilter != Filter.Trim()) await OpenAsync(_opened.Left, _opened.Right);
    }

    /// <summary>Asks for an archive or a snapshot. Only the base can be a snapshot, because the versions need their contents.</summary>
    [RelayCommand]
    private void BrowseArchive(CompareSide side)
    {
        if (Dialogs.PickArchive(GetPathOnDisk(side switch { CompareSide.Left => LeftPath, CompareSide.Right => RightPath, _ => BasePath })) is not { } archive) return;
        if (side == CompareSide.Left) LeftPath = archive;
        else if (side == CompareSide.Right) RightPath = archive;
        else BasePath = archive;
    }

    [RelayCommand]
    private void BrowseBase() => BasePath = Dialogs.PickFolder(BasePath, "Choose the folder that both versions started from") ?? BasePath;

    [RelayCommand]
    private void BrowseBaseServer()
    {
        if (PickOnServer(BasePath, LeftPath) is { } item) BasePath = item.Path;
    }

    [RelayCommand]
    private void BrowseOutput() => OutputPath = PickOutput() ?? OutputPath;

    [RelayCommand]
    private void BrowseOutputServer()
    {
        if (PickOnServer(OutputPath, LeftPath) is not { } item) return;
        if (item.IsFolder) OutputPath = item.Path;
        else Dialogs.ShowError("Choose a folder for the result, and not a file.");
    }

    private string? PickOutput() => Dialogs.PickFolder(OutputPath, "Choose a folder for the result");

    /// <summary>Goes to the next conflict to decide.</summary>
    [RelayCommand(CanExecute = nameof(CanGoToOpen))]
    private void Next() => GoTo(Session!.FindOpen(Current?.Item, 1));

    [RelayCommand(CanExecute = nameof(CanGoToOpen))]
    private void Previous() => GoTo(Session!.FindOpen(Current?.Item, -1));

    private bool CanGoToOpen() => !IsBusy && Session?.Root.OpenCount is > 0;

    private void GoTo(FolderMergeItem? item)
    {
        if (item is null) return;
        if (Browser!.Reveal(item) || !_rows.ContainsKey(item)) ShowRows();
        Current = _rows[item];
        RowRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Opens or closes a folder.</summary>
    public void SetExpanded(FolderMergeRow row, bool isExpanded)
    {
        if (!row.CanExpand || row.IsExpanded == isExpanded) return;
        Current = row;
        Browser!.SetExpanded(row.Item, isExpanded);
        ShowRows();
    }

    /// <summary>Goes to the folder that contains the current item.</summary>
    public void GoToParent()
    {
        if (Current?.Item.Parent is { Parent: not null } parent) GoTo(parent);
    }

    [RelayCommand]
    private void Toggle(FolderMergeRow row) => SetExpanded(row, !row.IsExpanded);

    private bool HasList() => HasSession;

    [RelayCommand(CanExecute = nameof(HasList))]
    private void ExpandAll()
    {
        Browser!.ExpandAll();
        ShowRows();
    }

    [RelayCommand(CanExecute = nameof(HasList))]
    private void CollapseAll()
    {
        Browser!.CollapseAll();
        ShowRows();
    }

    [RelayCommand(CanExecute = nameof(CanTakeLeft))]
    private void TakeLeft() => Take(FolderMergeChoice.Left);

    [RelayCommand(CanExecute = nameof(CanTakeBase))]
    private void TakeBase() => Take(FolderMergeChoice.Base);

    [RelayCommand(CanExecute = nameof(CanTakeRight))]
    private void TakeRight() => Take(FolderMergeChoice.Right);

    /// <summary>Takes the file with the changes of both sides again, after another version was tried.</summary>
    [RelayCommand(CanExecute = nameof(CanTakeMerged))]
    private void TakeMerged() => Take(FolderMergeChoice.Merged);

    private bool CanTakeLeft() => CanTake(FolderMergeChoice.Left);

    private bool CanTakeBase() => CanTake(FolderMergeChoice.Base);

    private bool CanTakeRight() => CanTake(FolderMergeChoice.Right);

    private bool CanTakeMerged() => CanTake(FolderMergeChoice.Merged);

    private bool CanTake(FolderMergeChoice choice) => !IsBusy && Session is { } session && SelectedItems.Any(item => session.CanTake(item, choice));

    private void Take(FolderMergeChoice choice) => Session!.Take([.. SelectedItems], choice);

    /// <summary>Goes back to what was found without asking. Conflicts are open again.</summary>
    [RelayCommand(CanExecute = nameof(CanReset))]
    private void Reset() => Session!.Reset([.. SelectedItems]);

    private bool CanReset() => !IsBusy && Session is { } session && SelectedItems.Any(session.CanReset);

    [RelayCommand(CanExecute = nameof(CanGoToOpen))]
    private void TakeLeftForOpen() => Session!.TakeForOpen(FolderMergeChoice.Left);

    [RelayCommand(CanExecute = nameof(CanGoToOpen))]
    private void TakeRightForOpen() => Session!.TakeForOpen(FolderMergeChoice.Right);

    /// <summary>Merges a file line by line, or shows what was changed in it.</summary>
    [RelayCommand(CanExecute = nameof(CanOpenItem))]
    private async Task OpenItemAsync()
    {
        var (session, row) = (Session!, Current!);
        var item = row.Item;
        if (item.IsFolder)
        {
            Toggle(row);
            return;
        }

        if (item.Problem is not null) return;
        string left = item.GetPath(CompareSide.Left), basis = item.GetPath(CompareSide.Base), right = item.GetPath(CompareSide.Right);
        if (!session.CanMerge(item))
        {
            // Of what only one side has changed, the other version is the same as the base.
            if (!session.HasBase || item.Kind == MergeKind.Unchanged) Compare(left, right);
            else if (item.LeftChange is VersionChange.None or VersionChange.Deleted) Compare(basis, right);
            else Compare(left, basis);
            return;
        }

        // Pictures and other files without lines can only be looked at.
        bool isBinary = false;
        if (!await RunAsync((_, cancellationToken) => Task.Run(() => isBinary = FileKinds.IsAnyBinary(left, right), cancellationToken))) return;
        if (isBinary) Compare(left, right);
        else Tabs.Merge(new FolderMergePart(this, item, session.GetMergePath(item)));
    }

    private bool CanOpenItem() => !IsBusy && Current is not null;

    /// <summary>Takes the result of a file that was merged in another tab.</summary>
    /// <returns>False if its versions have been changed since then.</returns>
    internal bool TakeMerged(FolderMergeItem item, string path)
    {
        if (Session?.FindSame(item) is not { } same) return false;
        Session.TakeMerged(same, path);
        return true;
    }

    [RelayCommand(CanExecute = nameof(CanCompareLeftWithBase))]
    private void CompareLeftWithBase() => Compare(Current!.Item.GetPath(CompareSide.Left), Current.Item.GetPath(CompareSide.Base));

    private bool CanCompareLeftWithBase() => CanCompareVersions(CompareSide.Left, CompareSide.Base);

    [RelayCommand(CanExecute = nameof(CanCompareBaseWithRight))]
    private void CompareBaseWithRight() => Compare(Current!.Item.GetPath(CompareSide.Base), Current.Item.GetPath(CompareSide.Right));

    private bool CanCompareBaseWithRight() => CanCompareVersions(CompareSide.Base, CompareSide.Right);

    [RelayCommand(CanExecute = nameof(CanCompareLeftWithRight))]
    private void CompareLeftWithRight() => Compare(Current!.Item.GetPath(CompareSide.Left), Current.Item.GetPath(CompareSide.Right));

    private bool CanCompareLeftWithRight() => CanCompareVersions(CompareSide.Left, CompareSide.Right);

    private bool CanCompareVersions(CompareSide one, CompareSide other) =>
        !IsBusy && Current is { Item: { IsFolder: false } item } && item.Exists(one) && item.Exists(other) && (Session!.HasBase || (one != CompareSide.Base && other != CompareSide.Base));

    private void Compare(string left, string right) => Tabs.Open(left, right, isRemembered: false);

    /// <summary>Shows what would be copied and deleted, and writes the merged folder if the user agrees. Returns false if it is not written.</summary>
    [RelayCommand(CanExecute = nameof(CanWrite))]
    private async Task<bool> WriteAsync()
    {
        var session = Session!;
        if (session.Root.OpenCount > 0)
        {
            GoTo(Current is { Item.IsOpen: true } ? Current.Item : session.FindOpen(Current?.Item, 1));
            Dialogs.ShowError($"{(session.Root.OpenCount == 1 ? "One conflict is" : $"{session.Root.OpenCount:N0} conflicts are")} not decided yet. Take one of the versions, or merge the file with a double click.");
            return false;
        }

        if (CleanPath(OutputPath).Length == 0)
        {
            if (PickOutput() is not { } picked) return false;
            OutputPath = picked;
        }

        string output = CleanPath(OutputPath);
        const string Title = "Write the merged folder";
        bool isWritten = false;
        PlanResult? result = null;
        await RunAsync(async (progress, cancellationToken) =>
        {
            if (!await CreateOutputAsync(output, progress, cancellationToken)) return;
            var transfer = await session.PrepareAsync(output, progress, cancellationToken);
            if (transfer.Plan.Actions.Count == 0 && transfer.Plan.Skipped.Count == 0)
            {
                isWritten = true;
                ShowNotice("The folder for the result is already like that");
                return;
            }

            progress.IsWaitingForUser = true;
            var preview = new PlanPreview(Title, "Write", transfer.Plan, _ => RecycleBin.IsAvailable(output), folder: output, undo: UndoStore);
            bool isConfirmed = Dialogs.ConfirmPlan(preview);
            progress.IsWaitingForUser = false;
            if (!isConfirmed) return;
            result = preview is { HasOldVersions: true, IsUndoable: false }
                ? await session.RunAsync(transfer, RecycleBin, progress, cancellationToken)
                : await RecordAsync(Title, undo => session.RunAsync(transfer, RecycleBin, progress, cancellationToken, undo), output);
        });

        if (result is not null)
        {
            isWritten = !result.WasCancelled && result.Problems.Count == 0;
            Report(result);
        }

        if (!isWritten) return false;
        _mergedFolders.Add(output);
        _hasUnwritten = false;
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(Title));
        return true;
    }

    private bool CanWrite() => !IsBusy && HasSession;

    /// <summary>Makes a new folder for the result if the user wants to. Returns false if there is none.</summary>
    private async Task<bool> CreateOutputAsync(string path, OperationProgress progress, CancellationToken cancellationToken)
    {
        // Whatever is wrong with a server or a file with this name is found out later.
        if (ServerPath.Is(path) || await Task.Run(() => Path.Exists(path), cancellationToken)) return true;
        progress.IsWaitingForUser = true;
        bool isConfirmed = Dialogs.Confirm($"The folder “{path}” does not exist yet.", "Create it for the result?");
        progress.IsWaitingForUser = false;
        if (isConfirmed) await Task.Run(() => Directory.CreateDirectory(path), cancellationToken);
        return isConfirmed;
    }

    /// <summary>Offers to write the result. Returns false if the tab must stay open.</summary>
    public override async Task<bool> ConfirmCloseAsync()
    {
        if (!HasUnsavedChanges) return true;
        return Dialogs.AskToSave("Write the merged folder with what you have decided?") switch
        {
            SaveChoice.Save => await WriteAsync(),
            SaveChoice.Discard => true,
            _ => false,
        };
    }

    protected override void UpdateCommands()
    {
        base.UpdateCommands();
        foreach (var command in new IRelayCommand[]
        {
            NextCommand, PreviousCommand, ExpandAllCommand, CollapseAllCommand, TakeLeftCommand, TakeBaseCommand, TakeRightCommand, TakeMergedCommand, ResetCommand,
            TakeLeftForOpenCommand, TakeRightForOpenCommand, OpenItemCommand, CompareLeftWithBaseCommand, CompareBaseWithRightCommand, CompareLeftWithRightCommand, WriteCommand,
        })
        {
            command.NotifyCanExecuteChanged();
        }
    }
}
