using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core.Automation;
using ICompare.Core.Settings;
using ICompare.Core.Snapshots;

namespace ICompare.App.ViewModels;

/// <summary>What happens after a choice on the start page, apart from opening a tab.</summary>
public enum StartStep
{
    None,

    /// <summary>Offer the ways to synchronise once the folders are compared.</summary>
    Synchronize,

    /// <summary>Ask for an archive first.</summary>
    PickArchive,

    /// <summary>Ask for a file or folder on a server first.</summary>
    PickOnServer,
}

/// <summary>One of the kinds of comparisons on the start page.</summary>
/// <param name="Detail">What it is for, in a few words.</param>
public sealed record StartChoice(string Name, string Detail, string Glyph, TabKind Kind, StartStep Step = StartStep.None)
{
    /// <summary>True if files are shown in this way whatever they contain. For text, the best way is picked instead.</summary>
    public bool IsKindChosen => Kind is TabKind.Hex or TabKind.Image or TabKind.Table or TabKind.Document;
}

/// <summary>A comparison in the list of the start page.</summary>
/// <param name="Group">The heading that it is under.</param>
/// <param name="Saved">What the user has saved with a name, or null for what was only opened before.</param>
/// <param name="LastRun">The last time that it was synchronised without a window, or null.</param>
public sealed record HistoryItem(HistoryEntry Entry, string Group, SavedComparison? Saved = null, SyncRun? LastRun = null)
{
    // The list can come from another version, with kinds that this one does not know.
    public TabKind Kind { get; } = Enum.TryParse(Entry.Kind, out TabKind kind) && Enum.IsDefined(kind) && kind != TabKind.Home ? kind : TabKind.Text;

    public string Title => Saved?.Name ?? ComparisonViewModel.Describe(Kind, Entry.Left, Entry.Right, Entry.Output);

    public string Glyph => HomeViewModel.MainChoices.Concat(HomeViewModel.OtherChoices).First(choice => choice.Kind == Kind).Glyph;

    public bool HasJob => Saved?.Sync is not null;

    /// <summary>True if the user should look at what has happened.</summary>
    public bool HasSyncProblem => HasJob && LastRun?.HasProblem == true;

    /// <summary>What is done without a window, and when.</summary>
    public string SyncText => Saved?.Sync is { } job ? $"{SyncJob.Describe(job.Mode)}, {SyncTexts.Describe(job.Schedule)}" : "";

    public string LastRunText => HasJob ? SyncTexts.Describe(LastRun) : "";

    public string LastUsed => Entry.LastUsedUtc == default ? "Not opened yet" : $"Last opened {Entry.LastUsedUtc.ToLocalTime():g}";

    /// <summary>True if the names or paths contain every word of a text.</summary>
    public bool Matches(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word =>
        new[] { Saved?.Name ?? "", Entry.Left, Entry.Right, Entry.Base, Entry.Output }.Any(path => path.Contains(word, StringComparison.CurrentCultureIgnoreCase)));

    /// <summary>True if this is the same line of the list, perhaps with a new date or with other options.</summary>
    public bool IsSame(HistoryItem other) => Saved is null || other.Saved is null ? Saved == other.Saved && Entry.IsSame(other.Entry) : SavedComparisons.AreEqual(Saved.Name, other.Saved.Name);
}

/// <summary>The page of a new tab: what was saved or compared before, and all that can be compared.</summary>
public sealed partial class HomeViewModel(IDialogs dialogs, ITabs tabs, History history, SyncJobs savedComparisons) : ComparisonViewModel(dialogs, tabs)
{
    /// <summary>How often to look what a job is doing.</summary>
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(500);

    public static IReadOnlyList<StartChoice> MainChoices { get; } =
    [
        new("Folder compare", "What differs in two folders", "\uE8B7", TabKind.Folders),
        new("Folder merge", "Two versions and their base", "\uE81E", TabKind.FolderMerge),
        new("Folder sync", "Make two folders the same", "\uE895", TabKind.Folders, StartStep.Synchronize),
        new("Text compare", "Two files side by side", "\uE8A5", TabKind.Text),
        new("Text merge", "Two versions and their base", "\uEA3C", TabKind.Merge),
    ];

    public static IReadOnlyList<StartChoice> OtherChoices { get; } =
    [
        new("Table compare", "CSV, Excel", "\uF0E2", TabKind.Table),
        new("Picture compare", "PNG, JPEG and others", "\uE8B9", TabKind.Image),
        new("Document compare", "Word, PDF", "\uEA90", TabKind.Document),
        new("Hex compare", "The bytes of any file", "\uE943", TabKind.Hex),
        new("Archive compare", "ZIP, 7z", "\uF012", TabKind.Folders, StartStep.PickArchive),
        new("Server compare", "SFTP, FTP, S3 and others", "\uE968", TabKind.Folders, StartStep.PickOnServer),
    ];

    /// <summary>What was saved or compared before, as far as it fits to the search.</summary>
    public ObservableCollection<HistoryItem> Items { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(HasSavedSelection), nameof(HasRecentSelection), nameof(HasSavedFolders), nameof(HasJob))]
    [NotifyCanExecuteChangedFor(nameof(OpenCommand), nameof(EditCommand), nameof(RemoveCommand), nameof(NameCommand), nameof(RenameCommand),
        nameof(AutomateCommand), nameof(StopAutomationCommand), nameof(RunJobCommand), nameof(ShowLogCommand))]
    public partial HistoryItem? Selected { get; set; }

    [ObservableProperty]
    public partial string SearchText { get; set; } = "";

    /// <summary>Says why the list is empty.</summary>
    [ObservableProperty]
    public partial string EmptyText { get; private set; } = "";

    public override TabKind Kind => TabKind.Home;

    public override bool HasSession => false;

    public bool HasSelection => Selected is not null;

    /// <summary>True if a comparison with a name is selected.</summary>
    public bool HasSavedSelection => Selected is { Saved: not null };

    /// <summary>True if folders with a name are selected, so that they can be synchronised without a window.</summary>
    public bool HasSavedFolders => Selected is { Saved: not null, Kind: TabKind.Folders };

    /// <summary>True if that is already the case.</summary>
    public bool HasJob => Selected?.HasJob == true;

    public bool HasRecentSelection => Selected is { Saved: null };

    /// <summary>Reads the list again, because other windows add to it too.</summary>
    public override Task CheckForExternalChangesAsync()
    {
        Refresh();
        return Task.CompletedTask;
    }

    public override void Drop(IReadOnlyList<string> paths, double position) =>
        Choose(Directory.Exists(paths[0]) ? MainChoices.First(choice => choice.Kind == TabKind.Folders) : MainChoices.First(choice => choice.Kind == TabKind.Text), paths);

    /// <summary>Starts a kind of comparison in this tab.</summary>
    /// <param name="paths">What was dropped on the choice, if anything.</param>
    public void Choose(StartChoice choice, IReadOnlyList<string> paths)
    {
        var kind = choice.Kind;
        string left = paths.Count > 0 ? paths[0] : "", right = "";
        if (choice.Step == StartStep.PickArchive && paths.Count == 0)
        {
            if (Dialogs.PickArchive("") is not { } archive) return;
            left = archive;
        }
        else if (choice.Step == StartStep.PickOnServer && paths.Count < 2)
        {
            // Most of the time the other side is on this computer, and that is what people expect on the left.
            if (PickOnServer("", "") is not { } item) return;
            right = item.Path;
            if (!item.IsFolder) kind = TabKind.Text;
        }

        if (Tabs.Replace(this, kind, choice.IsKindChosen) is not { } tab) return;
        if (tab is FolderCompareViewModel folders) folders.OffersSynchronizing = choice.Step == StartStep.Synchronize;
        if (paths.Count > 1)
        {
            tab.Drop(paths, 0);
            return;
        }

        (tab.LeftPath, tab.RightPath) = (left, right.Length > 0 ? right : Snapshot.FindFolder(left));
        if (tab.CompareCommand.CanExecute(null)) tab.CompareCommand.Execute(null);
    }

    protected override string GetTitle() => "Home";

    protected override Task OpenAsync(string left, string right) => Task.CompletedTask;

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName == nameof(IsSelected) && IsSelected) Refresh();
    }

    partial void OnSearchTextChanged(string value) => Refresh();

    [RelayCommand]
    private void Choose(StartChoice choice) => Choose(choice, []);

    /// <summary>Compares the same files or folders again.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Open()
    {
        if (Show(Selected!) is { } tab && tab.CompareCommand.CanExecute(null)) tab.CompareCommand.Execute(null);
    }

    /// <summary>Only fills in the paths, so that the user can change them first.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Edit() => Show(Selected!);

    private ComparisonViewModel? Show(HistoryItem item)
    {
        if (Tabs.Replace(this, item.Kind, item.Entry.IsKindChosen) is not { } tab) return null;
        (tab.LeftPath, tab.RightPath) = (item.Entry.Left, item.Entry.Right);
        if (tab is IMergeTab merge) (merge.BasePath, merge.OutputPath) = (item.Entry.Base, item.Entry.Output);
        if (item.Saved is not null) tab.Use(item.Saved);
        return tab;
    }

    /// <summary>Gives a comparison of the last days a name, so that it stays.</summary>
    [RelayCommand(CanExecute = nameof(HasRecentSelection))]
    private void Name()
    {
        if (Tabs.Save(new SavedComparison(Selected!.Title, Selected.Entry), isNew: true) is not { } saved) return;
        Refresh();
        Selected = Items.FirstOrDefault(item => item.Saved?.Name == saved.Name) ?? Selected;
    }

    [RelayCommand(CanExecute = nameof(HasSavedSelection))]
    private void Rename()
    {
        string name = Selected!.Saved!.Name;
        var question = new NameViewModel("Rename", $"Another name for “{name}”", "Rename", name, isFile: false);
        if (!Dialogs.Ask(question)) return;
        string newName = question.Name.Trim();
        if (savedComparisons.Read().Any(other => SavedComparisons.AreEqual(other.Name, newName)) && !SavedComparisons.AreEqual(name, newName))
        {
            Dialogs.ShowError($"There is already a comparison with the name “{newName}”.");
            return;
        }

        if (Change(() => savedComparisons.Rename(name, newName))) Selected = Items.FirstOrDefault(item => item.Saved?.Name == newName) ?? Selected;
    }

    /// <summary>Lets the user choose how and when to synchronise the folders without a window.</summary>
    [RelayCommand(CanExecute = nameof(HasSavedFolders))]
    private void Automate()
    {
        if (Tabs.SaveJob(Selected!.Saved!, isNew: false) is not null) Refresh();
    }

    /// <summary>Only compares the folders again, when somebody opens them.</summary>
    [RelayCommand(CanExecute = nameof(HasJob))]
    private void StopAutomation()
    {
        var saved = Selected!.Saved!;
        if (Dialogs.Confirm($"“{saved.Name}” stays on the start page, but does nothing on its own any more. Its logs are deleted.", "Stop synchronising automatically?")) Change(() => savedComparisons.SetJob(saved, null));
    }

    /// <summary>Does what is done at the right time already now, in the same way.</summary>
    [RelayCommand(CanExecute = nameof(HasJob))]
    private async Task RunJobAsync()
    {
        try
        {
            var work = savedComparisons.RunAsync(Selected!.Saved!.Sync!);
            while (await Task.WhenAny(work, Task.Delay(RefreshInterval)) != work) Refresh();
            await work;
        }
        catch (IOException e)
        {
            Dialogs.ShowError(e.Message);
        }

        Refresh();
    }

    [RelayCommand(CanExecute = nameof(HasJob))]
    private void ShowLog()
    {
        Dialogs.Ask(new SyncLogViewModel(savedComparisons.Logs, Dialogs, Selected!.Saved!.Sync!.Id, Selected.Saved.Name));
        Refresh();
    }

    /// <summary>Takes the selected comparison off the list. The files stay as they are.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Remove()
    {
        int index = Items.IndexOf(Selected!);
        if (Selected!.Saved is { } saved && !Dialogs.Confirm($"Delete the saved comparison “{saved.Name}”?{(saved.Sync is null ? "" : " It will not be synchronised any more.")} Your files and folders are not touched.", "Delete")) return;
        if (!Change(() =>
        {
            if (Selected.Saved is null) history.Remove(Selected.Entry);
            else savedComparisons.Remove(Selected.Saved.Name);
        }) || Items.Count == 0) return;
        Selected = Items[Math.Clamp(index, 0, Items.Count - 1)];
    }

    [RelayCommand]
    private void Clear()
    {
        if (Dialogs.Confirm("Take all recent comparisons off this list? What you have saved with a name stays, and your files and folders are not touched.", "Clear the list")) Change(history.Clear);
    }

    private bool Change(Action change)
    {
        try
        {
            change();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Dialogs.ShowError(e.Message);
            return false;
        }

        Refresh();
        return true;
    }

    private void Refresh()
    {
        var today = DateTime.Now.Date;
        var recent = history.Read();
        var comparisons = savedComparisons.Read();
        var runs = comparisons.Any(comparison => comparison.Sync is not null) ? savedComparisons.Logs.Read().DistinctBy(run => run.Job).ToDictionary(run => run.Job) : [];
        List<HistoryItem> saved =
        [
            .. comparisons.Select(comparison => new HistoryItem(
                GetLastUse(comparison.Comparison, recent), "Saved", comparison, comparison.Sync is null ? null : runs.GetValueOrDefault(comparison.Sync.Id))),
        ];

        // What has a name is not listed twice.
        List<HistoryItem> all = [.. saved, .. recent.Where(entry => !saved.Exists(item => item.Entry.IsSame(entry))).Select(entry => new HistoryItem(entry, GetGroup(entry, today)))];
        List<HistoryItem> items = [.. all.Where(item => item.Matches(SearchText))];
        EmptyText = items.Count > 0 ? "" : all.Count > 0 ? "Nothing found." : "What you compare will be listed here.";
        if (items.SequenceEqual(Items)) return;

        // The latest one is selected in the beginning, so that Enter opens it.
        var selected = Selected;
        Items.Clear();
        foreach (var item in items) Items.Add(item);
        Selected = items.Find(item => selected is not null && item.IsSame(selected)) ?? items.MaxBy(item => item.Entry.LastUsedUtc);
    }

    private static HistoryEntry GetLastUse(HistoryEntry comparison, IReadOnlyList<HistoryEntry> recent) =>
        recent.FirstOrDefault(comparison.IsSame) is { } last && last.LastUsedUtc > comparison.LastUsedUtc ? comparison with { LastUsedUtc = last.LastUsedUtc } : comparison;

    private static string GetGroup(HistoryEntry entry, DateTime today) => (today - entry.LastUsedUtc.ToLocalTime().Date).Days switch
    {
        <= 0 => "Today",
        1 => "Yesterday",
        < 7 => "In the last 7 days",
        _ => "Earlier",
    };
}
