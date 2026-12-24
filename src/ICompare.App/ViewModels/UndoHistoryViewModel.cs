using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core.Folders;

namespace ICompare.App.ViewModels;

/// <summary>One action in the list.</summary>
public sealed class UndoAction(UndoEntry entry)
{
    public UndoEntry Entry => entry;

    public string Title => entry.Title;

    public string Time => FolderTexts.FormatTime(entry.TimeUtc);

    public string Files => FolderTexts.Describe(entry);

    /// <summary>The two folders, and where files went if it was not one of them.</summary>
    public string Folders => Join(path => path);

    public string ShortFolders => Join(path => FolderTexts.Shorten(path));

    public string State => entry.IsUndone ? "Undone" : entry.IsPartlyUndone || entry.IsPartlyRedone ? "Partly undone" : "";

    public bool CanUndo => !entry.IsUndone;

    public bool CanRedo => entry.CanRedo;

    private string Join(Func<string, string> show) => $"{show(entry.Left)}  ↔  {show(entry.Right)}{(entry.Folder is null ? "" : $"  →  {show(entry.Folder)}")}";

    /// <summary>For screen readers.</summary>
    public override string ToString() => string.Join(", ", new[] { Title, Time, Files, State }.Where(text => text.Length > 0));
}

/// <summary>What happened to one file or folder.</summary>
/// <param name="Path">Where it is, seen from the compared folders.</param>
public sealed record UndoDetail(string Action, string Path, string FullPath)
{
    public override string ToString() => $"{Action}: {Path}";
}

/// <summary>Lists what was done with files in the last days, and lets the user choose what to undo or do again.</summary>
public sealed partial class UndoHistoryViewModel : QuestionViewModel
{
    private const int MaxDetails = 5000;

    private readonly UndoStore _store;
    private readonly IDialogs _dialogs;

    /// <param name="start">What is selected in the beginning, or null for the latest.</param>
    public UndoHistoryViewModel(UndoStore store, IDialogs dialogs, UndoEntry? start) : base("Undo history", "", "Undo")
    {
        (_store, _dialogs) = (store, dialogs);
        Load(start);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyCanExecuteChangedFor(nameof(ClearCommand))]
    public partial IReadOnlyList<UndoAction> Actions { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept), nameof(CanUndo), nameof(CanRedo))]
    public partial UndoAction? Selected { get; set; }

    /// <summary>True if the user wants the selected action to be done again.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept))]
    public partial bool IsRedo { get; set; }

    /// <summary>What the selected action did.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<UndoDetail> Details { get; private set; } = [];

    [ObservableProperty]
    public partial string SizeText { get; private set; } = "";

    public bool IsEmpty => Actions.Count == 0;

    public bool CanUndo => Selected?.CanUndo == true;

    public bool CanRedo => Selected?.CanRedo == true;

    public override bool CanAccept => IsRedo ? CanRedo : CanUndo;

    partial void OnSelectedChanged(UndoAction? value)
    {
        var lines = value is null ? [] : _store.ReadLines(value.Entry);
        var details = lines.OrderBy(line => line.Path, StringComparer.CurrentCultureIgnoreCase).Take(MaxDetails).Select(line => Describe(value!.Entry, line));
        Details = [.. lines.Count > MaxDetails ? details.Append(new UndoDetail("", $"…and {lines.Count - MaxDetails:N0} more", "")) : details];
    }

    private static UndoDetail Describe(UndoEntry entry, UndoLine line)
    {
        string action = line.Kind switch
        {
            UndoKind.File when line.Origin is not null => line.HadOldVersion ? "Moved, replaced another" : "Moved",
            UndoKind.File when line.IsGone => "Deleted",
            UndoKind.File => line.HadOldVersion ? "Replaced" : "New file",
            UndoKind.NewFolder => "New folder",
            UndoKind.DeletedFolder => "Deleted folder",
            UndoKind.Recycled => "In the Recycle Bin",
            UndoKind.Renamed => "Renamed",
            UndoKind.Details => "Date or attributes",
            _ => "Deleted link",
        };
        return line.Origin is null
            ? new UndoDetail(action, Locate(entry, line.Path), line.Path)
            : new UndoDetail(action, $"{Locate(entry, line.Origin)}  →  {Locate(entry, line.Path)}", $"{line.Origin}  →  {line.Path}");
    }

    /// <summary>A path without the folder that all of them have in common.</summary>
    private static string Locate(UndoEntry entry, string path)
    {
        // One folder can be inside of the other.
        var (side, folder) = new[] { ("Left", entry.Left), ("Right", entry.Right) }
            .Where(side => FolderItem.Contains(side.Item2, path)).OrderByDescending(side => side.Item2.Length).FirstOrDefault();
        return side is null ? path : $"{side}: {path[folder.Length..].TrimStart('/', '\\')}";
    }

    [RelayCommand(CanExecute = nameof(CanClear))]
    private void Clear()
    {
        if (!_dialogs.Confirm("Nothing in this list can be undone afterwards. Your files stay as they are now.", "Remove the list and all old versions?")) return;
        _store.Clear();
        Load(null);
    }

    private bool CanClear() => !IsEmpty;

    private void Load(UndoEntry? start)
    {
        Actions = [.. _store.Read().Select(entry => new UndoAction(entry))];
        Selected = Actions.FirstOrDefault(action => action.Entry.Id == start?.Id) ?? Actions.FirstOrDefault(action => action.CanUndo) ?? Actions.FirstOrDefault();
        SizeText = $"Everything in this list is removed after {UndoStore.Duration.Days} days. The old versions take {FolderTexts.FormatSize(_store.GetSize())} on this computer.";
    }
}
