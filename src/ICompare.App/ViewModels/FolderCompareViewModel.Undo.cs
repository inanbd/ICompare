using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core.Folders;

namespace ICompare.App.ViewModels;

/// <summary>Taking back what was done with files, and doing it again.</summary>
public sealed partial class FolderCompareViewModel
{
    /// <summary>What Ctrl+Z takes back, or null if there is nothing.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UndoText))]
    [NotifyCanExecuteChangedFor(nameof(UndoCommand))]
    public partial UndoEntry? LastAction { get; private set; }

    /// <summary>What Ctrl+Y does again, or null if there is nothing.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RedoText))]
    [NotifyCanExecuteChangedFor(nameof(RedoCommand))]
    public partial UndoEntry? LastUndone { get; private set; }

    public string UndoText => Describe("Undo", LastAction, "Ctrl+Z");

    public string RedoText => Describe("Redo", LastUndone, "Ctrl+Y");

    private bool CanChangeFiles => !IsBusy && !IsComparing && HasSession;

    private bool CanUndo => CanChangeFiles && LastAction is not null;

    private bool CanRedo => CanChangeFiles && LastUndone is not null;

    private static string Describe(string command, UndoEntry? entry, string key) =>
        entry is null ? $"{command} ({key})" : $"{command}: {entry.Title}, {FolderTexts.FormatTime(entry.TimeUtc)} ({key})";

    /// <summary>Takes back the last action in these two folders.</summary>
    [RelayCommand(CanExecute = nameof(CanUndo))]
    private Task UndoAsync() => ConfirmAsync(LastAction!, false);

    /// <summary>Does again what was undone last in these two folders.</summary>
    [RelayCommand(CanExecute = nameof(CanRedo))]
    private Task RedoAsync() => ConfirmAsync(LastUndone!, true);

    private Task ConfirmAsync(UndoEntry entry, bool isRedo)
    {
        string what = FolderTexts.Describe(entry) is { Length: > 0 } files ? $" ({files})" : "";
        bool isConfirmed = Dialogs.Confirm(
            $"“{entry.Title}”{what}, {FolderTexts.FormatTime(entry.TimeUtc)}.\n\nFiles that were changed since then will be left alone.",
            isRedo ? "Do this again now?" : "Undo this now?");
        return isConfirmed ? UndoAsync(entry, isRedo) : Task.CompletedTask;
    }

    /// <summary>Lists what was done in the last days, in all folders.</summary>
    [RelayCommand(CanExecute = nameof(CanChangeFiles))]
    private async Task ShowUndoHistoryAsync()
    {
        await Task.Run(undoStore.RemoveOld);
        var question = new UndoHistoryViewModel(undoStore, Dialogs, LastAction);
        bool isAccepted = Dialogs.Ask(question);
        FindLastAction();
        if (isAccepted && question.Selected is { } selected) await UndoAsync(selected.Entry, question.IsRedo);
    }

    private async Task UndoAsync(UndoEntry entry, bool isRedo)
    {
        var session = Browser!.Session;
        UndoResult? result = null;
        await RunAsync(async (progress, cancellationToken) =>
        {
            result = isRedo
                ? await undoStore.RedoAsync(entry, recycleBin, progress, cancellationToken)
                : await undoStore.UndoAsync(entry, recycleBin, progress, cancellationToken);
            await session.RescanPathsAsync(result.Paths, CancellationToken.None);
        });
        FindLastAction();
        if (result is null) return;
        string done = isRedo ? "Redone" : "Undone";
        string summary = result.WasCancelled ? $"Stopped. The rest can be {done.ToLowerInvariant()} in the undo history"
            : result.Problems.Count > 0 ? $"{done} as far as possible"
            : $"{done}: {entry.Title}";
        Report(summary, result.Problems);
        await CompareAgainAsync();
    }

    /// <summary>Does something that can be undone later.</summary>
    /// <param name="folder">Where files go if it is not one of the two sides.</param>
    /// <exception cref="IOException">It cannot be written down, so nothing was done.</exception>
    private async Task<T> RecordAsync<T>(string title, Func<UndoRecorder, Task<T>> action, string? folder = null)
    {
        var root = Browser!.Session.Root;
        await Task.Run(undoStore.RemoveOld);
        try
        {
            using var undo = undoStore.Begin(title, root.LeftName!, root.RightName!, folder);
            return await action(undo);
        }
        finally
        {
            FindLastAction();
        }
    }

    private void FindLastAction() => (LastAction, LastUndone) = Browser is { Session.Root: var root }
        ? (undoStore.FindLast(root.LeftName!, root.RightName!), undoStore.FindRedo(root.LeftName!, root.RightName!))
        : (null, null);
}
