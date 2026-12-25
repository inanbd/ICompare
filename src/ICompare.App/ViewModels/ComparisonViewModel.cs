using System.ComponentModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core;
using ICompare.Core.Editing;
using ICompare.Core.Servers;
using ICompare.Core.Settings;
using ICompare.Core.Snapshots;
using ICompare.Core.Text;

namespace ICompare.App.ViewModels;

public enum TabKind
{
    Text,

    /// <summary>Two files, byte by byte.</summary>
    Hex,

    /// <summary>Two pictures.</summary>
    Image,

    /// <summary>Two CSV or Excel files.</summary>
    Table,

    /// <summary>The text of two Word or PDF files.</summary>
    Document,

    /// <summary>Two folders or archives.</summary>
    Folders,

    /// <summary>Two versions of a file and the base they started from.</summary>
    Merge,

    /// <summary>Two versions of a folder and the base they started from.</summary>
    FolderMerge,

    /// <summary>The page of a new tab, where the user chooses one of the others.</summary>
    Home,
}

/// <summary>What a tab can ask of the window it is in.</summary>
public interface ITabs
{
    /// <summary>Starts a comparison in a new tab, or in the current one if that is empty.</summary>
    /// <param name="isRemembered">False if the user will not look for it on the start page.</param>
    /// <param name="kind">How to show files, or null to find out what suits them.</param>
    void Open(string left, string right, bool isRemembered = true, TabKind? kind = null);

    /// <summary>Shows two files as text in a new tab, with the cursor at a place in one of them.</summary>
    void Open(string left, string right, CompareSide side, TextPosition place);

    /// <summary>Merges a file that belongs to a folder merge in a tab of its own, or shows that tab again.</summary>
    void Merge(FolderMergePart part);

    /// <summary>Lists a comparison on the start page.</summary>
    void Remember(HistoryEntry comparison);

    SettingsFile Settings { get; }

    /// <summary>Asks for a name and keeps a comparison on the start page.</summary>
    /// <param name="comparison">Its name is only a suggestion.</param>
    /// <param name="isNew">False if it has been saved with this name before.</param>
    /// <returns>What is saved now, or null if the user does not want to.</returns>
    SavedComparison? Save(SavedComparison comparison, bool isNew);

    /// <summary>Asks how and when to synchronise folders without a window, and saves the comparison with it.</summary>
    /// <param name="isNew">True if the name is only a suggestion.</param>
    /// <returns>What was saved, or null if the user gave up.</returns>
    SavedComparison? SaveJob(SavedComparison comparison, bool isNew);

    /// <summary>Puts a tab of another kind in the place of this one. Keeps the paths.</summary>
    /// <param name="isChosen">True if the user wants this kind, whatever the files contain.</param>
    /// <returns>The new tab, or null if the old one has been closed.</returns>
    ComparisonViewModel? Replace(ComparisonViewModel tab, TabKind kind, bool isChosen = false);
}

/// <summary>What all kinds of comparisons have in common: two paths, one long operation at a time, and messages.</summary>
public abstract partial class ComparisonViewModel(IDialogs dialogs, ITabs tabs) : ObservableObject, IDisposable
{
    private static readonly TimeSpan ProgressDelay = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan NoticeDuration = TimeSpan.FromSeconds(6);

    private CancellationTokenSource? _running;
    private CancellationTokenSource? _notice;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(IsEmpty))]
    [NotifyCanExecuteChangedFor(nameof(CompareCommand), nameof(SwapCommand), nameof(SaveComparisonCommand))]
    public partial string LeftPath { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(IsEmpty))]
    [NotifyCanExecuteChangedFor(nameof(CompareCommand), nameof(SwapCommand), nameof(SaveComparisonCommand))]
    public partial string RightPath { get; set; } = "";

    /// <summary>The saved comparison that this tab shows, as it was when it was opened or saved. Null if there is none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(SaveLabel))]
    public partial SavedComparison? Saved { get; set; }

    /// <summary>True if there is nothing new to save, neither other paths nor other options.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SaveLabel))]
    public partial bool IsSaved { get; private set; }

    /// <summary>What saving this comparison would do.</summary>
    public string SaveLabel => Saved is null ? "Save this comparison with a name" : IsSaved ? $"Saved as “{Saved.Name}”" : $"Save the changes to “{Saved.Name}”";

    /// <summary>True if this is the visible tab. Set by <see cref="MainViewModel"/>.</summary>
    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; private set; }

    /// <summary>Like <see cref="IsBusy"/>, but only once the wait is long enough to notice.</summary>
    [ObservableProperty]
    public partial bool ShowsProgress { get; private set; }

    [ObservableProperty]
    public partial double Progress { get; private set; }

    /// <summary>True if it is not known how much there is to do.</summary>
    [ObservableProperty]
    public partial bool IsProgressUnknown { get; private set; }

    [ObservableProperty]
    public partial string ProgressText { get; private set; } = "";

    /// <summary>A short message in the status bar that goes away by itself.</summary>
    [ObservableProperty]
    public partial string Notice { get; private set; } = "";

    public abstract TabKind Kind { get; }

    /// <summary>The kinds of tabs for files. One of them is picked by what the files contain, unless the user does.</summary>
    public static IReadOnlyList<KeyValuePair<TabKind, string>> FileViews { get; } =
    [
        new(TabKind.Text, "Text"),
        new(TabKind.Hex, "Hex"),
        new(TabKind.Image, "Picture"),
        new(TabKind.Table, "Table"),
        new(TabKind.Document, "Document"),
        new(TabKind.Folders, "Archive"),
    ];

    /// <summary>The kind of tab, without the difference between ways to show files.</summary>
    public TabKind StartKind => Kind is TabKind.Folders or TabKind.Merge or TabKind.FolderMerge or TabKind.Home ? Kind : TabKind.Text;

    /// <summary>True if the user wants this kind of tab, whatever the files contain.</summary>
    public bool IsKindChosen { get; init; }

    /// <summary>False if the comparison will not be listed on the start page.</summary>
    public bool IsRemembered { get; set; } = true;

    /// <summary>The same as <see cref="Kind"/>. Setting it shows the files in another way.</summary>
    public TabKind FileView
    {
        get => Kind;
        set
        {
            if (value != Kind) ShowAs(value);
        }
    }

    public virtual bool IsEmpty => LeftPath.Length == 0 && RightPath.Length == 0;

    /// <summary>What this tab is for, on the page that is shown before there is something to compare.</summary>
    public string StartTitle => Kind switch
    {
        TabKind.Folders => "Compare two folders",
        TabKind.Merge => "Merge two versions of a file",
        TabKind.FolderMerge => "Merge two versions of a folder",
        TabKind.Table => "Compare two tables",
        TabKind.Image => "Compare two pictures",
        TabKind.Document => "Compare two documents",
        TabKind.Hex => "Compare the bytes of two files",
        _ => "Compare two files",
    };

    /// <summary>What to do, on the same page.</summary>
    public virtual string StartHint => "Choose both sides above, or drop two files here. The network button finds files on servers.";

    public virtual string StartLabel => "Compare";

    public virtual bool HasUnsavedChanges => false;

    /// <summary>True once there is something to show instead of the start page.</summary>
    public abstract bool HasSession { get; }

    public string Title
    {
        get
        {
            string name = GetName();
            return HasUnsavedChanges ? "• " + name : name;
        }
    }

    /// <summary>Other files are something else, even if they come from the saved comparison.</summary>
    private string GetName() => Saved is not null && Saved.Comparison.IsSame(CreateHistoryEntry()) ? Saved.Name : GetTitle();

    protected IDialogs Dialogs => dialogs;

    protected ITabs Tabs => tabs;

    public virtual void Dispose()
    {
        _running?.Cancel();
        _notice?.Cancel();
        GC.SuppressFinalize(this);
    }

    /// <summary>Offers to save changes. Returns false if the tab must stay open.</summary>
    public virtual Task<bool> ConfirmCloseAsync() => Task.FromResult(true);

    /// <summary>Notices edits made by other programs. Called when the window becomes active.</summary>
    public virtual Task CheckForExternalChangesAsync() => Task.CompletedTask;

    /// <summary>Uses files or folders that were dropped on the tab.</summary>
    /// <param name="position">Where they were dropped, from 0 at the left edge of the window to 1 at the right.</param>
    public virtual void Drop(IReadOnlyList<string> paths, double position)
    {
        if (paths.Count >= 2)
        {
            tabs.Open(paths[0], paths[1]);
            return;
        }

        // One file or folder goes to the side it was dropped on.
        if (position < 0.5) LeftPath = paths[0];
        else RightPath = paths[0];
        AddOriginal(paths[0]);
        if (CompareCommand.CanExecute(null)) CompareCommand.Execute(null);
    }

    /// <summary>Compares a snapshot with the folder that it was made of, if there is nothing else to compare it with.</summary>
    /// <param name="path">What was just chosen for one of the sides.</param>
    protected void AddOriginal(string path)
    {
        if (LeftPath.Length > 0 && RightPath.Length > 0) return;
        string folder = Snapshot.FindFolder(path);
        if (LeftPath.Length == 0) LeftPath = folder;
        else RightPath = folder;
    }

    /// <summary>Compares two paths of the right kind and shows the result.</summary>
    protected abstract Task OpenAsync(string left, string right);

    protected virtual string GetTitle() => IsEmpty ? "New comparison" : Describe(Kind, LeftPath, RightPath, "");

    /// <summary>A short name for a comparison.</summary>
    /// <param name="output">Where the result of a merge goes, or empty.</param>
    internal static string Describe(TabKind kind, string leftPath, string rightPath, string output)
    {
        string left = GetFileName(leftPath), right = GetFileName(rightPath);
        if (kind is TabKind.Merge or TabKind.FolderMerge) return $"Merge: {(output.Length > 0 ? GetFileName(output) : leftPath.Length > 0 ? left : right)}";
        return left == right ? left : $"{left} ↔ {right}";
    }

    /// <summary>What is needed to open the same comparison again.</summary>
    protected virtual HistoryEntry CreateHistoryEntry() => new(Kind.ToString(), CleanPath(LeftPath), CleanPath(RightPath), IsKindChosen: IsKindChosen);

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);

        // Nearly everything can be an option. While files are being opened, it is not settled yet what this tab shows.
        if (Saved is not null && !IsBusy) IsSaved = Saved.IsSame(CreateSaved());

        // Every kind of tab announces it when files or folders have been opened. The paths are known by then.
        if (e.PropertyName != nameof(HasSession) || !HasSession || !IsRemembered || NoFile.Is(LeftPath) || NoFile.Is(RightPath)) return;
        tabs.Remember(CreateHistoryEntry() with { LastUsedUtc = DateTime.UtcNow });
    }

    /// <summary>Uses the options of a saved comparison. The paths must be there already.</summary>
    public void Use(SavedComparison saved)
    {
        Saved = saved;
        UseOptions(saved);

        // What was never chosen, or is not known to the version that saved it, is the same as usual.
        Saved = CreateSaved() with { Name = saved.Name };
    }

    /// <summary>Called for a saved comparison that is shown in this tab from now on.</summary>
    protected virtual void UseOptions(SavedComparison saved)
    {
    }

    /// <summary>Adds the options of this tab to a comparison that will be saved.</summary>
    protected virtual SavedComparison AddOptions(SavedComparison comparison) => comparison;

    protected SavedComparison CreateSaved() => AddOptions(new SavedComparison("", CreateHistoryEntry() with { LastUsedUtc = DateTime.UtcNow }));

    /// <summary>Keeps the paths and options on the start page. What the user changes later is only kept when they save again.</summary>
    [RelayCommand(CanExecute = nameof(CanSaveComparison))]
    private void SaveComparison()
    {
        if (tabs.Save(CreateSaved() with { Name = Saved?.Name ?? GetTitle() }, isNew: Saved is null) is not { } saved) return;
        Saved = saved;
        ShowNotice($"Saved as “{saved.Name}”");
    }

    protected virtual bool CanSaveComparison() => LeftPath.Length > 0 && RightPath.Length > 0 && !NoFile.Is(LeftPath) && !NoFile.Is(RightPath);

    /// <summary>Checks again which commands are possible.</summary>
    protected virtual void UpdateCommands()
    {
        CompareCommand.NotifyCanExecuteChanged();
        SwapCommand.NotifyCanExecuteChanged();
        CreateReportCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Called when a long operation starts or ends.</summary>
    /// <param name="locksEditor">False if the user can go on working meanwhile.</param>
    protected virtual void OnBusyChanged(bool locksEditor) => UpdateCommands();

    [RelayCommand]
    private void BrowseLeft() => LeftPath = Pick(LeftPath, RightPath) ?? LeftPath;

    [RelayCommand]
    private void BrowseRight() => RightPath = Pick(RightPath, LeftPath) ?? RightPath;

    [RelayCommand]
    private void BrowseLeftServer()
    {
        if (PickOnServer(LeftPath, RightPath) is not { } item) return;
        LeftPath = item.Path;
        UseFolder(item);
    }

    [RelayCommand]
    private void BrowseRightServer()
    {
        if (PickOnServer(RightPath, LeftPath) is not { } item) return;
        RightPath = item.Path;
        UseFolder(item);
    }

    /// <summary>Starts at the current path, or at another one if that is on a server.</summary>
    protected ServerItem? PickOnServer(string current, string other)
    {
        current = CleanPath(current);
        return dialogs.PickOnServer(ServerBrowserViewModel.IsOnServer(current) ? current : CleanPath(other));
    }

    /// <summary>After the first folder, the user will want to choose another one, and not a file.</summary>
    private void UseFolder(ServerItem item)
    {
        if (item.IsFolder && StartKind == TabKind.Text && !HasSession && !IsBusy) tabs.Replace(this, TabKind.Folders);
    }

    private string? Pick(string current, string other) =>
        Kind is TabKind.Folders or TabKind.FolderMerge || (StartKind == TabKind.Text && Directory.Exists(CleanPath(other))) ? dialogs.PickFolder(current) : dialogs.PickFile(GetPathOnDisk(current));

    // Comparing again must be possible while files are still being read in the background.
    [RelayCommand(CanExecute = nameof(CanCompare), AllowConcurrentExecutions = true)]
    private async Task CompareAsync()
    {
        if (!await ConfirmReplaceAsync()) return;
        string left = CleanPath(LeftPath), right = CleanPath(RightPath);

        // Asking a network drive that is gone can take seconds, and so can unpacking files from an archive to look at them.
        var kind = Kind;
        if (!await RunAsync((_, cancellationToken) => Task.Run(() => kind = FindKind(left, right, cancellationToken), cancellationToken))) return;
        if (kind == Kind) await OpenAsync(left, right);
        else if (tabs.Replace(this, kind) is { } other) await other.CompareCommand.ExecuteAsync(null);
    }

    /// <summary>Offers to save changes before something else is shown. Returns false if it should stay.</summary>
    protected virtual Task<bool> ConfirmReplaceAsync() => ConfirmCloseAsync();

    /// <summary>True if there is a file, or if it is known that there is none.</summary>
    protected static bool IsFile(string path, CancellationToken cancellationToken = default) => NoFile.Is(path) || AnyPath.IsFile(path, cancellationToken);

    /// <summary>The kind of tab that suits two paths.</summary>
    /// <exception cref="NotSupportedException">They cannot be compared with each other.</exception>
    private TabKind FindKind(string left, string right, CancellationToken cancellationToken)
    {
        bool leftIsFolder = AnyPath.IsFolder(left, cancellationToken), rightIsFolder = AnyPath.IsFolder(right, cancellationToken);
        bool isMerge = this is IMergeTab;
        var folders = isMerge ? TabKind.FolderMerge : TabKind.Folders;
        if (leftIsFolder && rightIsFolder) return folders;
        if (leftIsFolder || rightIsFolder)
        {
            string file = leftIsFolder ? right : left;
            if (!AnyPath.IsFile(file, cancellationToken) || AnyPath.IsArchive(file, cancellationToken)) return folders;
            throw new NotSupportedException("Choose two files or two folders, not one of each. Only archives and snapshots can be compared with a folder.");
        }

        // Without a file, trying to open it tells what is wrong.
        if (isMerge && IsFile(left, cancellationToken) && IsFile(right, cancellationToken))
            return AnyPath.IsArchive(left, cancellationToken) && AnyPath.IsArchive(right, cancellationToken) ? TabKind.FolderMerge : TabKind.Merge;
        if (isMerge || IsKindChosen || !IsFile(left, cancellationToken) || !IsFile(right, cancellationToken)) return Kind;
        return FileKinds.Detect(left, right, cancellationToken) switch
        {
            FileKind.Image => TabKind.Image,
            FileKind.Table => TabKind.Table,
            FileKind.Document => TabKind.Document,
            FileKind.Archive => TabKind.Folders,
            FileKind.Binary => TabKind.Hex,
            _ => TabKind.Text,
        };
    }

    /// <summary>Shows the files in a way that always works, because this one does not.</summary>
    /// <param name="problem">A sentence that says why.</param>
    protected async Task ReplaceAsync(string problem)
    {
        var (left, right) = (CleanPath(LeftPath), CleanPath(RightPath));
        bool areBinary = await Task.Run(() => FileKinds.IsAnyBinary(left, right));
        if (tabs.Replace(this, areBinary ? TabKind.Hex : TabKind.Text, isChosen: true) is not { } other) return;
        await other.CompareCommand.ExecuteAsync(null);
        other.ShowNotice($"{problem} The {(areBinary ? "bytes are" : "text is")} shown instead.");
    }

    private async void ShowAs(TabKind kind)
    {
        // The drop-down list that this comes from must not disappear before it is closed.
        await Task.Yield();
        if (IsBusy || !await ConfirmCloseAsync())
        {
            OnPropertyChanged(nameof(FileView));
            return;
        }

        if (tabs.Replace(this, kind, isChosen: true) is { } other && other.CompareCommand.CanExecute(null)) await other.CompareCommand.ExecuteAsync(null);
    }

    private bool CanCompare() => !IsBusy && LeftPath.Length > 0 && RightPath.Length > 0;

    [RelayCommand(CanExecute = nameof(CanSwap), AllowConcurrentExecutions = true)]
    private async Task SwapAsync()
    {
        if (!await ConfirmCloseAsync()) return;
        (LeftPath, RightPath) = (RightPath, LeftPath);
        if (HasSession && CanCompare()) await OpenAsync(CleanPath(LeftPath), CleanPath(RightPath));
    }

    private bool CanSwap() => !IsBusy && !IsEmpty;

    /// <summary>Uses a tab without a comparison for something else.</summary>
    [RelayCommand]
    private void ChangeKind(TabKind kind)
    {
        if (kind != StartKind && !IsBusy) tabs.Replace(this, kind);
    }

    [RelayCommand]
    private void Cancel() => _running?.Cancel();

    /// <summary>Runs one operation at a time and reports errors. Returns true if it succeeded.</summary>
    protected async Task<bool> RunAsync(Func<OperationProgress, CancellationToken, Task> operation, bool locksEditor = true)
    {
        if (IsBusy) return false;
        using var running = new CancellationTokenSource();
        var progress = new OperationProgress();
        _running = running;
        IsBusy = true;
        OnBusyChanged(locksEditor);
        ShowProgressAsync(running, progress);
        try
        {
            await operation(progress, running.Token);
            return true;
        }
        catch (Exception) when (running.IsCancellationRequested)
        {
            // Includes read errors caused by closing the files of a tab that was still busy.
            return false;
        }
        catch (OperationCanceledException)
        {
            // The user does not want to sign in to a server.
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            dialogs.ShowError(e.Message);
            return false;
        }
        finally
        {
            _running = null;
            IsBusy = false;
            ShowsProgress = false;
            OnBusyChanged(locksEditor: false);
        }
    }

    internal async void ShowNotice(string text)
    {
        _notice?.Cancel();
        var notice = _notice = new CancellationTokenSource();
        Notice = text;
        try
        {
            await Task.Delay(NoticeDuration, notice.Token);
            Notice = "";
        }
        catch (OperationCanceledException)
        {
            // Replaced by a newer message.
        }
    }

    private async void ShowProgressAsync(CancellationTokenSource running, OperationProgress progress)
    {
        // Progress is looked at now and then, because it can be reported thousands of times a second.
        await Task.Delay(ProgressDelay);
        while (_running == running)
        {
            // Downloads happen inside of other steps, which do not know about them.
            var transfer = progress.Count == 0 ? Transfer.Current : null;
            Progress = transfer?.Fraction ?? progress.Fraction;
            IsProgressUnknown = Progress == 0;
            ProgressText = transfer?.Text ?? (progress.Count > 0 ? $"{progress.Count:N0} items found…" : "Working…");
            ShowsProgress = !progress.IsWaitingForUser;
            await Task.Delay(ProgressInterval);
        }
    }

    /// <summary>The file or archive on disk that a path leads to. Does not ask servers, because the window would have to wait for them.</summary>
    protected static string GetPathOnDisk(string path) => ServerPath.Is(CleanPath(path)) ? "" : AnyPath.GetOuterPath(CleanPath(path));

    /// <summary>Accepts paths pasted from Explorer's "Copy as path", which adds quotes, and the smb:// addresses of other systems.</summary>
    protected static string CleanPath(string path) => WindowsShare.ToPath(path.Trim().Trim('"'));

    protected static string GetFileName(string path)
    {
        if (NoFile.Is(path)) return "(no file)";
        string trimmed = CleanPath(path).TrimEnd('\\', '/');
        string name = trimmed[(trimmed.LastIndexOfAny(['\\', '/']) + 1)..];
        return name.Length == 0 ? "?" : name;
    }
}

/// <summary>Holds the latest progress until the window looks at it. Can be reported to from any thread.</summary>
public sealed class OperationProgress : IProgress<double>, IProgress<int>
{
    private double _fraction;
    private int _count;

    /// <summary>The finished part, from 0 to 1.</summary>
    public double Fraction => Volatile.Read(ref _fraction);

    /// <summary>How many items were found so far.</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>True while a question is open, when there is no progress to show.</summary>
    public bool IsWaitingForUser { get; set; }

    void IProgress<double>.Report(double value) => Volatile.Write(ref _fraction, value);

    void IProgress<int>.Report(int value) => Volatile.Write(ref _count, value);
}
