using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core.Folders;

namespace ICompare.App.ViewModels;

/// <summary>Taking back what was done with files.</summary>
public sealed partial class FolderCompareViewModel
{
    /// <summary>What Ctrl+Z takes back, or null if there is nothing.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UndoText))]
    [NotifyCanExecuteChangedFor(nameof(UndoCommand))]
    public partial UndoEntry? LastAction { get; private set; }

    public string UndoText => LastAction is { } last ? $"Undo: {last.Title}, {FolderTexts.FormatTime(last.TimeUtc)} (Ctrl+Z)" : "Undo (Ctrl+Z)";

    private bool CanChangeFiles => !IsBusy && !IsComparing && HasSession;

    private bool CanUndo => CanChangeFiles && LastAction is not null;

    /// <summary>Takes back the last action in these two folders.</summary>
    [RelayCommand(CanExecute = nameof(CanUndo))]
    private Task UndoAsync()
    {
        var last = LastAction!;
        string what = FolderTexts.Describe(last) is { Length: > 0 } files ? $" ({files})" : "";
        bool isConfirmed = Dialogs.Confirm(
            $"“{last.Title}”{what}, {FolderTexts.FormatTime(last.TimeUtc)}.\n\nFiles that were changed since then will be left alone.", "Undo this now?");
        return isConfirmed ? UndoAsync(last) : Task.CompletedTask;
    }

    /// <summary>Lists what was done in the last days, in all folders.</summary>
    [RelayCommand(CanExecute = nameof(CanChangeFiles))]
    private async Task ShowUndoHistoryAsync()
    {
        await Task.Run(undoStore.RemoveOld);
        var question = new UndoHistoryViewModel(undoStore, Dialogs, LastAction);
        bool isAccepted = Dialogs.Ask(question);
        FindLastAction();
        if (isAccepted && question.Selected is { } selected) await UndoAsync(selected.Entry);
    }

    private async Task UndoAsync(UndoEntry entry)
    {
        var session = Browser!.Session;
        UndoResult? result = null;
        await RunAsync(async (progress, cancellationToken) =>
        {
            result = await undoStore.UndoAsync(entry, recycleBin, progress, cancellationToken);
            await session.RescanPathsAsync(result.Paths, CancellationToken.None);
        });
        FindLastAction();
        if (result is null) return;
        Report(result.WasCancelled ? "Stopped. The rest can be undone in the undo history" : result.Problems.Count > 0 ? "Undone as far as possible" : $"Undone: {entry.Title}", result.Problems);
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

    private void FindLastAction() => LastAction = Browser is { Session.Root: var root } ? undoStore.FindLast(root.LeftName!, root.RightName!) : null;
}
