using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core;
using ICompare.Core.Editing;
using ICompare.Core.Merge;
using ICompare.Core.Servers;
using ICompare.Core.Settings;
using ICompare.Core.Text;

namespace ICompare.App.ViewModels;

/// <summary>One tab that merges two versions of a file.</summary>
public sealed partial class MergeViewModel(IDialogs dialogs, ITabs tabs, SettingsFile settings) : TextTabViewModel(dialogs, tabs, settings), IMergeTab
{
    private readonly HashSet<string> _mergedFiles = new(StringComparer.OrdinalIgnoreCase);
    private bool _wasSaved;

    /// <summary>The file that both sides started from. May be empty if there is none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty), nameof(Title))]
    public partial string BasePath { get; set; } = "";

    /// <summary>Where the result goes. The user is asked for it if it is empty.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty), nameof(Title), nameof(HasUnsavedChanges))]
    public partial string OutputPath { get; set; } = "";

    /// <summary>The folder merge that the result goes back to. Null if this file is merged on its own.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPart), nameof(HasUnsavedChanges), nameof(Title))]
    [NotifyCanExecuteChangedFor(nameof(SaveComparisonCommand))]
    public partial FolderMergePart? Part { get; set; }

    public bool IsPart => Part is not null;

    public MergeSession? Session => (MergeSession?)Editor?.Session;

    public override TabKind Kind => TabKind.Merge;

    /// <summary>The result is a file already.</summary>
    protected override bool CanReport => false;

    public override bool IsEmpty => base.IsEmpty && BasePath.Length == 0 && OutputPath.Length == 0;

    public override string StartHint =>
        "Choose the two versions above and the file that both started from. Changes that fit together are merged, and you decide about the rest.";

    public override string StartLabel => "Merge";

    /// <summary>A finished merge that nobody has saved counts too, unless nobody said where to save it.</summary>
    public override bool HasUnsavedChanges => Session is not null
        && (Session.IsModified || (!_wasSaved && Part is null && Session.OutputPath is not null && Session.OpenCount == 0));

    /// <summary>The encoding and line ending of the result.</summary>
    public string OutputFormat => Session is null ? "" : DescribeFormat(Session.Format, Session.Result);

    public override string SummaryText
    {
        get
        {
            if (Session is null) return "";
            int all = Session.ConflictCount, open = Session.OpenCount;
            string conflicts = all == 0 ? "No conflicts"
                : open == 0 ? (all == 1 ? "The conflict is decided" : $"All {all:N0} conflicts are decided")
                : open == all ? (all == 1 ? "1 conflict to decide" : $"{all:N0} conflicts to decide")
                : $"{open:N0} of {all:N0} conflicts left to decide";
            int automatic = Session.Hunks.Count(hunk => hunk.State == MergeState.Automatic);
            return automatic == 0 ? conflicts : $"{conflicts}, {(automatic == 1 ? "1 change" : $"{automatic:N0} changes")} merged automatically";
        }
    }

    public override string PositionText
    {
        get
        {
            if (Editor is null) return "";
            var caret = Editor.Selection.Caret;
            return $"{Editor.Side}   Line {caret.Line + 1:N0}   Column {caret.Column + 1:N0}";
        }
    }

    /// <summary>Describes the change with the cursor, above the result.</summary>
    public string ResultCaption
    {
        get
        {
            if (Session is null) return "";
            int index = CurrentHunk;
            if (index < 0) return "Result";
            var hunk = Session.Hunks[index];
            string what = hunk.Kind switch
            {
                MergeKind.Conflict => $"conflict {Session.Hunks.Take(index).Count(other => other.Kind == MergeKind.Conflict) + 1:N0} of {Session.ConflictCount:N0}",
                MergeKind.Left => "changed on the left",
                MergeKind.Right => "changed on the right",
                MergeKind.Both => "changed on both sides",
                _ => "changed here",
            };
            string how = (hunk.State, hunk.Choice) switch
            {
                (MergeState.Open, _) => ". Take a version from above, or type here",
                (MergeState.Automatic, _) => ", merged automatically",
                (_, MergeChoice.Left) => ", left version taken",
                (_, MergeChoice.Right) => ", right version taken",
                (_, MergeChoice.Base) => ", base version taken",
                (_, MergeChoice.LeftThenRight or MergeChoice.RightThenLeft) => ", both versions taken",
                _ => hunk.Kind == MergeKind.Unchanged ? "" : ", edited here",
            };
            return $"Result: {what}{how}";
        }
    }

    /// <summary>True once the result was saved in this file, or in any if the path is empty, with every conflict decided.</summary>
    public bool IsMerged(string path) => path.Length == 0 ? _mergedFiles.Count > 0 : _mergedFiles.Contains(path);

    // The window's shortcuts call the commands of all tabs by the same names.
    public IRelayCommand CopyToLeftCommand => TakeLeftCommand;

    public IRelayCommand CopyToRightCommand => TakeRightCommand;

    public override void Dispose()
    {
        base.Dispose();
        Session?.Dispose();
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

        // The base is the odd one out, so only three files can be told apart from two.
        (LeftPath, RightPath) = (paths[0], paths[^1]);
        if (paths.Count > 2) BasePath = paths[1];
    }

    /// <summary>The result of a part is only a temporary file.</summary>
    protected override bool CanSaveComparison() => Part is null && base.CanSaveComparison();

    protected override string GetTitle() => IsEmpty ? "New merge" : Describe(Kind, LeftPath, RightPath, OutputPath);

    protected override HistoryEntry CreateHistoryEntry() =>
        base.CreateHistoryEntry() with { Base = NoFile.Is(BasePath) ? "" : CleanPath(BasePath), Output = CleanPath(OutputPath) };

    protected override async Task OpenAsync(string left, string right)
    {
        string middle = CleanPath(BasePath), output = CleanPath(OutputPath);
        await RunAsync(async (progress, cancellationToken) =>
        {
            MergeSession session;
            try
            {
                session = await MergeSession.OpenAsync(
                    left, middle.Length == 0 ? NoFile.Path : middle, right, output.Length == 0 ? null : output, progress, cancellationToken);
            }
            catch (NotTextException e)
            {
                throw new NotSupportedException(
                    $"“{GetFileName(e.Path)}” is not a text file, so its changes cannot be merged. Choose one of the versions instead.", e);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                session.Dispose();
                return;
            }

            var editor = new TextEditor(session);
            session.ShowsOnlyDifferences = ShowOnlyDifferences;
            int first = session.FindOpen(-1, 1);
            if (session.Hunks.Length > 0) editor.GoToRow(session.Rows.GetHunkRow(Math.Max(0, first)));
            _wasSaved = false;
            Show(editor);
        });
    }

    [RelayCommand]
    private void BrowseBase() => BasePath = Dialogs.PickFile(BasePath) ?? BasePath;

    [RelayCommand]
    private void BrowseBaseServer()
    {
        if (PickOnServer(BasePath, LeftPath) is { } item) BasePath = item.Path;
    }

    /// <summary>The result can replace a file, or go to a folder under the name that the versions have.</summary>
    [RelayCommand]
    private void BrowseOutputServer()
    {
        if (PickOnServer(OutputPath, LeftPath) is not { } item) return;
        string name = new[] { LeftPath, RightPath, BasePath }.FirstOrDefault(path => path.Length > 0) is { } version ? GetFileName(version) : "merged.txt";
        OutputPath = !item.IsFolder ? item.Path : ServerPath.Is(item.Path) ? ServerPath.Join(item.Path, name) : Path.Combine(item.Path, name);
    }

    [RelayCommand]
    private void BrowseOutput() => OutputPath = Dialogs.PickSaveFile(OutputPath.Length > 0 ? OutputPath : LeftPath) ?? OutputPath;

    /// <summary>Goes to the next conflict to decide. Once there are none, to the next change of any kind.</summary>
    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private void Next() => GoTo(FindNext(1));

    private bool CanGoNext() => !IsBusy && FindNext(1) >= 0;

    [RelayCommand(CanExecute = nameof(CanGoPrevious))]
    private void Previous() => GoTo(FindNext(-1));

    private bool CanGoPrevious() => !IsBusy && FindNext(-1) >= 0;

    [RelayCommand(CanExecute = nameof(CanGoToNextChange))]
    private void NextChange() => GoTo(Session!.Rows.FindHunkAfter(SelectedRow));

    private bool CanGoToNextChange() => !IsBusy && Session?.Rows.FindHunkAfter(SelectedRow) >= 0;

    [RelayCommand(CanExecute = nameof(CanGoToPreviousChange))]
    private void PreviousChange() => GoTo(Session!.Rows.FindHunkBefore(SelectedRow));

    private bool CanGoToPreviousChange() => !IsBusy && Session?.Rows.FindHunkBefore(SelectedRow) >= 0;

    private int FindNext(int direction)
    {
        if (Session is null) return -1;
        var rows = Session.Rows;
        if (Session.OpenCount == 0) return direction > 0 ? rows.FindHunkAfter(SelectedRow) : rows.FindHunkBefore(SelectedRow);

        // Between two changes, start from the one on the other side.
        int start = CurrentHunk >= 0 ? CurrentHunk : direction > 0 ? rows.FindHunkBefore(SelectedRow) : rows.FindHunkAfter(SelectedRow);
        return Session.FindOpen(start, direction);
    }

    private void GoTo(int hunk) => SelectedRow = Session!.Rows.GetHunkRow(hunk);

    [RelayCommand(CanExecute = nameof(CanTake))]
    private void TakeLeft() => Take(CurrentHunk, MergeChoice.Left);

    [RelayCommand(CanExecute = nameof(CanTake))]
    private void TakeRight() => Take(CurrentHunk, MergeChoice.Right);

    [RelayCommand(CanExecute = nameof(CanTake))]
    private void TakeBase() => Take(CurrentHunk, MergeChoice.Base);

    [RelayCommand(CanExecute = nameof(CanTake))]
    private void TakeLeftThenRight() => Take(CurrentHunk, MergeChoice.LeftThenRight);

    [RelayCommand(CanExecute = nameof(CanTake))]
    private void TakeRightThenLeft() => Take(CurrentHunk, MergeChoice.RightThenLeft);

    private bool CanTake() => !IsBusy && CurrentHunk >= 0;

    /// <summary>Puts one version of a change into the result, and stays there so that the user can check it.</summary>
    public void Take(int hunk, MergeChoice choice)
    {
        if (IsBusy) return;
        long row = Session!.Rows.GetHunkRow(hunk);
        Session.Take(hunk, choice);
        SelectedRow = Math.Min(row, Session.Rows.RowCount - 1);
    }

    [RelayCommand(CanExecute = nameof(CanTakeForOpen))]
    private void TakeLeftForOpen() => Session!.TakeForOpen(MergeChoice.Left);

    [RelayCommand(CanExecute = nameof(CanTakeForOpen))]
    private void TakeRightForOpen() => Session!.TakeForOpen(MergeChoice.Right);

    private bool CanTakeForOpen() => !IsBusy && Session?.OpenCount > 0;

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo() => Session!.Undo();

    private bool CanUndo() => !IsBusy && Session?.CanUndo == true;

    [RelayCommand(CanExecute = nameof(CanRedo))]
    private void Redo() => Session!.Redo();

    private bool CanRedo() => !IsBusy && Session?.CanRedo == true;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task<bool> SaveAsync()
    {
        var session = Session!;
        if (Part is { IsWanted: false }) (Part, OutputPath) = (null, "");
        if (session.OpenCount > 0)
        {
            string message = session.OpenCount == 1 ? "One conflict is not decided yet." : $"{session.OpenCount:N0} conflicts are not decided yet.";
            if (Part is not null)
            {
                Dialogs.ShowError($"{message} The file goes back to the folder merge once nothing is left to decide.");
                return false;
            }

            if (!Dialogs.Confirm(message, "Save anyway, with all versions of these lines between conflict markers?")) return false;
        }

        string path = CleanPath(OutputPath);
        if (path.Length == 0)
        {
            if (Dialogs.PickSaveFile(LeftPath) is not { } picked) return false;
            OutputPath = path = picked;
        }

        // The file that the merge was opened for is meant to be overwritten. Any other one might not be.
        bool isNew = session.OutputPath is null || !path.Equals(session.OutputPath, StringComparison.OrdinalIgnoreCase);
        bool exists = false;
        if (isNew && !await RunAsync((_, cancellationToken) => Task.Run(() => exists = AnyPath.IsFile(path, cancellationToken), cancellationToken))) return false;
        if (exists && !Dialogs.Confirm($"“{path}” exists already.", "Replace it with the merged file?")) return false;

        if (!await SaveAsync((format, overwrite, cancellationToken) => session.SaveAsync(isNew ? path : null, format, overwrite, cancellationToken))) return false;
        _wasSaved = true;
        if (session.IsMerged) _mergedFiles.Add(path);
        else _mergedFiles.Remove(path);
        OnSessionChanged();
        if (Part is not null)
        {
            if (Part.Return()) ShowNotice("The folder merge uses this file now. It is written together with the others.");
            else Dialogs.ShowError("The versions of this file have been changed since the folders were compared, so the folder merge does not use this result. Open the file from the folder merge again.");
            return true;
        }

        ShowNotice(session.IsMerged ? "The merged file is saved" : "Saved with conflict markers");
        return true;
    }

    private bool CanSave() => !IsBusy && Session is not null;

    /// <summary>Offers to save the result. Returns false if the tab must stay open.</summary>
    public override async Task<bool> ConfirmCloseAsync()
    {
        if (!HasUnsavedChanges) return true;
        return Dialogs.AskToSave(OutputPath.Length > 0 ? $"Save the merged file {GetFileName(OutputPath)}?" : "Save the merged file?") switch
        {
            SaveChoice.Save => await SaveAsync(),
            SaveChoice.Discard => true,
            _ => false,
        };
    }

    protected override bool IsChangedOnDisk() => Session!.AreInputsChangedOnDisk;

    protected override void OnShowOnlyDifferencesChanged()
    {
        if (Session is not null) Session.ShowsOnlyDifferences = ShowOnlyDifferences;
    }

    protected override void UpdateCommands()
    {
        base.UpdateCommands();
        foreach (var command in new IRelayCommand[] { TakeLeftForOpenCommand, TakeRightForOpenCommand, UndoCommand, RedoCommand, SaveCommand })
        {
            command.NotifyCanExecuteChanged();
        }

        UpdateCursorCommands();
    }

    private void UpdateCursorCommands()
    {
        foreach (var command in new IRelayCommand[]
        {
            NextCommand, PreviousCommand, NextChangeCommand, PreviousChangeCommand,
            TakeLeftCommand, TakeRightCommand, TakeBaseCommand, TakeLeftThenRightCommand, TakeRightThenLeftCommand,
        })
        {
            command.NotifyCanExecuteChanged();
        }
    }

    protected override void OnCursorMoved()
    {
        base.OnCursorMoved();
        OnPropertyChanged(nameof(ResultCaption));
        UpdateCursorCommands();
    }

    protected override void OnSessionChanged()
    {
        OnPropertyChanged(nameof(OutputFormat));
        OnPropertyChanged(nameof(ResultCaption));
        base.OnSessionChanged();
    }
}
