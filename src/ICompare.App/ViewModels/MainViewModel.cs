using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core;
using ICompare.Core.Automation;
using ICompare.Core.Editing;
using ICompare.Core.Folders;
using ICompare.Core.Integration;
using ICompare.Core.Servers;
using ICompare.Core.Settings;
using ICompare.Core.Snapshots;
using ICompare.Core.Text;

namespace ICompare.App.ViewModels;

/// <summary>The main window: a row of comparison tabs.</summary>
public sealed partial class MainViewModel : ObservableObject, ITabs
{
    /// <summary>Two items that are added within this time belong together. The user can hardly pick two others that fast.</summary>
    private static readonly TimeSpan PairingTime = TimeSpan.FromSeconds(5);

    private readonly IDialogs _dialogs;
    private readonly IRecycleBin _recycleBin;
    private readonly History _history;
    private readonly SyncJobs _saved;
    private readonly UndoStore _undo;
    private readonly SettingsFile _settings;

    // Which tab a tab was opened from, to go back there when it is closed.
    private readonly ConditionalWeakTable<ComparisonViewModel, ComparisonViewModel> _openers = [];

    // The merge that the program was started for, and where its result belongs.
    private (IMergeTab Tab, string Output)? _requestedMerge;

    // The tab that waits for a second item, and since when.
    private (ComparisonViewModel Tab, string Path, long Time)? _added;

    public MainViewModel(IDialogs dialogs, IRecycleBin recycleBin, History history, SyncJobs saved, UndoStore undo, SettingsFile settings, UpdateViewModel update)
    {
        Update = update;
        update.ConfirmClosing = ConfirmCloseAllAsync;
        _dialogs = dialogs;
        _recycleBin = recycleBin;
        _history = history;
        _saved = saved;
        _undo = undo;
        _settings = settings;
        AddTab();
    }

    /// <summary>Tells about new versions.</summary>
    public UpdateViewModel Update { get; }

    SettingsFile ITabs.Settings => _settings;

    public ObservableCollection<ComparisonViewModel> Tabs { get; } = [];

    [ObservableProperty]
    public partial ComparisonViewModel? SelectedTab { get; set; }

    partial void OnSelectedTabChanged(ComparisonViewModel? oldValue, ComparisonViewModel? newValue)
    {
        if (oldValue is not null) oldValue.IsSelected = false;
        if (newValue is not null) newValue.IsSelected = true;
    }

    /// <summary>False if the program was started for a merge that is not saved, or saved with open conflicts.</summary>
    public bool IsFinished => _requestedMerge is not { } merge || merge.Tab.IsMerged(merge.Output);

    /// <summary>Does what the command line asks for, as far as it concerns the window.</summary>
    public void Start(StartRequest request)
    {
        if (request.Action == StartAction.ShowSyncLog)
        {
            ShowSyncLog(request.Name);
        }
        else if (request.Action == StartAction.Add)
        {
            Add(request.Left);
        }
        else if (request.Action == StartAction.Merge)
        {
            Merge(request);
        }
        else if (request.Action == StartAction.Open && request.Left.Length + request.Right.Length > 0)
        {
            if (request.ReadsContents && IsFolder(request.Left) && SelectedTab is { IsEmpty: true, StartKind: TabKind.Text or TabKind.Home } tab) Replace(tab, TabKind.Folders);
            if (request.ReadsContents && SelectedTab is FolderCompareViewModel { IsEmpty: true } folders) folders.Mode = FolderCompareMode.Contents;

            // That is how Git asks for it, with copies of files that will be gone soon.
            Open(request.Left, request.Right.Length > 0 ? request.Right : Snapshot.FindFolder(request.Left), isRemembered: !request.ReadsContents);
        }
    }

    // Asking a server takes a while and can need the user, so a wrong guess is put right later.
    private static bool IsFolder(string path) => ServerPath.Is(path) || AnyPath.IsFolder(path) || AnyPath.IsArchive(path);

    /// <summary>
    /// Compares two items that come one after the other. That is how Explorer passes on what is selected, in no
    /// useful order, so the names decide which one is on the left.
    /// </summary>
    private void Add(string path)
    {
        if (_added is { } first && Stopwatch.GetElapsedTime(first.Time) < PairingTime && SelectedTab == first.Tab
            && (first.Tab.LeftPath, first.Tab.RightPath) == (first.Path, ""))
        {
            _added = null;
            bool isInOrder = ServerListing.NameOrder.Compare(first.Path, path) <= 0;
            first.Tab.LeftPath = isInOrder ? first.Path : path;
            first.Tab.RightPath = isInOrder ? path : first.Path;
            first.Tab.CompareCommand.Execute(null);
            return;
        }

        Open(path, "");
        _added = (SelectedTab!, path, Stopwatch.GetTimestamp());
    }

    private void Merge(StartRequest request)
    {
        if (SelectedTab is not { IsEmpty: true }) AddTab();
        var tab = SelectedTab as MergeViewModel ?? (MergeViewModel)Replace(SelectedTab!, TabKind.Merge)!;
        (tab.LeftPath, tab.RightPath, tab.OutputPath) = (request.Left, request.Right, request.Output);
        tab.IsRemembered = false;
        if (!NoFile.Is(request.Base)) tab.BasePath = request.Base;
        _requestedMerge = (tab, request.Output);
        if (tab.CompareCommand.CanExecute(null)) tab.CompareCommand.Execute(null);
    }

    public void Merge(FolderMergePart part)
    {
        if (Tabs.OfType<MergeViewModel>().FirstOrDefault(other => other.Part?.IsSame(part) == true) is { } open)
        {
            SelectedTab = open;
            return;
        }

        var tab = (MergeViewModel)CreateTab(TabKind.Merge);
        (tab.LeftPath, tab.BasePath, tab.RightPath) = (part.GetPath(CompareSide.Left), part.GetPath(CompareSide.Base), part.GetPath(CompareSide.Right));
        (tab.OutputPath, tab.Part, tab.IsRemembered) = (part.Output, part, false);
        Insert(tab);
        tab.CompareCommand.Execute(null);
    }

    /// <summary>Starts a comparison in the current tab if it is empty, or else in a new one.</summary>
    public void Open(string left, string right, bool isRemembered = true, TabKind? kind = null)
    {
        if (kind is { } chosen) Insert(CreateTab(chosen, isChosen: true));
        else if (SelectedTab is HomeViewModel home) Replace(home, TabKind.Text);
        else if (SelectedTab is not { IsEmpty: true } or IMergeTab) Insert(CreateTab(TabKind.Text));
        SelectedTab!.IsRemembered = isRemembered;
        SelectedTab.LeftPath = left;
        SelectedTab.RightPath = right;
        if (left.Length > 0 && right.Length > 0) SelectedTab.CompareCommand.Execute(null);
    }

    public void Open(string left, string right, CompareSide side, TextPosition place)
    {
        var tab = (TextCompareViewModel)CreateTab(TabKind.Text, isChosen: true);
        (tab.LeftPath, tab.RightPath, tab.IsRemembered, tab.Start) = (left, right, false, (side, place));
        Insert(tab);
        tab.CompareCommand.Execute(null);
    }

    public void Remember(HistoryEntry comparison) => _history.Add(comparison);

    public SavedComparison? Save(SavedComparison comparison, bool isNew)
    {
        var question = new SaveComparisonViewModel(comparison.Name, [.. _saved.Read().Select(other => other.Name)], isNew);
        if (!_dialogs.Ask(question)) return null;
        var named = comparison with { Name = question.Name.Trim() };
        try
        {
            _saved.Save(named);
            return named;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _dialogs.ShowError(e.Message);
            return null;
        }
    }

    public SavedComparison? SaveJob(SavedComparison comparison, bool isNew)
    {
        var all = _saved.Read();
        var job = isNew ? null : all.FirstOrDefault(other => SavedComparisons.AreEqual(other.Name, comparison.Name))?.Sync;
        var question = new SyncViewModel(_dialogs, comparison with { Sync = job }, [.. all.Select(other => other.Name)], isNew, CanChange, _saved.GetCommandLine);
        if (!_dialogs.Ask(question)) return null;
        var named = comparison with { Name = question.Name.Trim(), Sync = question.GetJob() };
        try
        {
            _saved.Save(named);
            return named;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _dialogs.ShowError(e.Message);
            return null;
        }

        // Asking a server can take a while, and it has no archives most of the time.
        bool CanChange(CompareSide side) => (side == CompareSide.Left ? comparison.Comparison.Left : comparison.Comparison.Right) is var path && (ServerPath.Is(path) || !File.Exists(path));
    }

    /// <summary>Shows what a job has done, because the user has clicked on a message about it.</summary>
    private void ShowSyncLog(string job)
    {
        if (!Guid.TryParse(job, out var id)) return;
        var run = _saved.Logs.Read().FirstOrDefault(run => run.Job == id);
        if (run is not null) _dialogs.Ask(new SyncLogViewModel(_saved.Logs, _dialogs, id, _saved.Read().FirstOrDefault(saved => saved.Sync?.Id == id)?.Name ?? run.Name));
    }

    public ComparisonViewModel? Replace(ComparisonViewModel tab, TabKind kind, bool isChosen = false)
    {
        int index = Tabs.IndexOf(tab);
        if (index < 0) return null;
        var other = CreateTab(kind, isChosen);
        other.IsRemembered = tab.IsRemembered;
        if (kind != TabKind.Home) (other.LeftPath, other.RightPath, other.Saved) = (tab.LeftPath, tab.RightPath, tab.Saved);
        if (tab is IMergeTab merge && other is IMergeTab otherMerge)
        {
            // Whether files or folders are merged is found out later than what the user or Git wants.
            (otherMerge.BasePath, otherMerge.OutputPath) = (merge.BasePath, merge.OutputPath);
            if (_requestedMerge is { } requested && requested.Tab == merge) _requestedMerge = (otherMerge, requested.Output);
        }

        bool wasSelected = SelectedTab == tab;
        if (_openers.TryGetValue(tab, out var opener)) _openers.Add(other, opener);
        Tabs[index] = other;
        tab.Dispose();
        if (wasSelected) SelectedTab = other;
        return other;
    }

    /// <summary>Adds a tab with the start page.</summary>
    [RelayCommand]
    private void AddTab() => Insert(CreateTab(TabKind.Home));

    private ComparisonViewModel CreateTab(TabKind kind, bool isChosen = false) => kind switch
    {
        TabKind.Home => new HomeViewModel(_dialogs, this, _history, _saved),
        TabKind.Folders => new FolderCompareViewModel(_dialogs, this, _recycleBin, _undo, _settings) { IsKindChosen = isChosen },
        TabKind.Merge => new MergeViewModel(_dialogs, this, _settings),
        TabKind.FolderMerge => new FolderMergeViewModel(_dialogs, this, _recycleBin, _undo),
        TabKind.Hex => new HexCompareViewModel(_dialogs, this) { IsKindChosen = isChosen },
        TabKind.Image => new ImageCompareViewModel(_dialogs, this) { IsKindChosen = isChosen },
        TabKind.Table => new TableCompareViewModel(_dialogs, this) { IsKindChosen = isChosen },
        TabKind.Document => new DocumentCompareViewModel(_dialogs, this, _settings) { IsKindChosen = isChosen },
        _ => new TextCompareViewModel(_dialogs, this, _settings) { IsKindChosen = isChosen },
    };

    [RelayCommand]
    private void ShowSettings() => _dialogs.ShowSettings(Update);

    /// <summary>Puts a tab right after the current one and shows it.</summary>
    private void Insert(ComparisonViewModel tab)
    {
        if (SelectedTab is not null) _openers.Add(tab, SelectedTab);
        Tabs.Insert(SelectedTab is null ? Tabs.Count : Tabs.IndexOf(SelectedTab) + 1, tab);
        SelectedTab = tab;
    }

    [RelayCommand]
    private async Task CloseTabAsync(ComparisonViewModel? tab)
    {
        tab ??= SelectedTab;
        if (tab is null || !await tab.ConfirmCloseAsync()) return;

        int index = Tabs.IndexOf(tab);
        if (index < 0) return;
        bool wasSelected = SelectedTab == tab;
        Tabs.RemoveAt(index);
        tab.Dispose();
        if (Tabs.Count == 0) AddTab();
        else if (wasSelected) SelectedTab = _openers.TryGetValue(tab, out var opener) && Tabs.Contains(opener) ? opener : Tabs[Math.Min(index, Tabs.Count - 1)];
    }

    /// <summary>Offers to save every modified tab. Returns false if the user wants to stay.</summary>
    public async Task<bool> ConfirmCloseAllAsync()
    {
        foreach (var tab in Tabs.ToList())
        {
            if (tab.HasUnsavedChanges) SelectedTab = tab;
            if (!await tab.ConfirmCloseAsync()) return false;
        }

        return true;
    }
}
