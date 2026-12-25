using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core.Folders;

namespace ICompare.App.ViewModels;

/// <summary>What tabs with folders have in common: taking back what was done with files, and doing it again.</summary>
public abstract partial class FolderTabViewModel(IDialogs dialogs, ITabs tabs, IRecycleBin recycleBin, UndoStore undoStore) : ComparisonViewModel(dialogs, tabs)
{
    private const int MaxListedProblems = 10;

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

    protected IRecycleBin RecycleBin => recycleBin;

    protected UndoStore UndoStore => undoStore;

    /// <summary>The two folders that actions are remembered for, or null as long as there are none.</summary>
    protected abstract (string Left, string Right)? Folders { get; }

    protected virtual bool CanChangeFiles => !IsBusy && HasSession;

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
        UndoResult? result = null;
        await RunAsync(async (progress, cancellationToken) =>
        {
            result = isRedo
                ? await undoStore.RedoAsync(entry, recycleBin, progress, cancellationToken)
                : await undoStore.UndoAsync(entry, recycleBin, progress, cancellationToken);
            await RescanAsync(result.Paths);
        });
        FindLastAction();
        if (result is null) return;
        string done = isRedo ? "Redone" : "Undone";
        string summary = result.WasCancelled ? $"Stopped. The rest can be {done.ToLowerInvariant()} in the undo history"
            : result.Problems.Count > 0 ? $"{done} as far as possible"
            : $"{done}: {entry.Title}";
        Report(summary, result.Problems);
        await UpdateAsync();
    }

    /// <summary>Looks again at files and folders that were changed from here.</summary>
    protected virtual Task RescanAsync(IReadOnlyList<string> paths) => Task.CompletedTask;

    /// <summary>Compares what has been read again.</summary>
    protected virtual Task UpdateAsync() => Task.CompletedTask;

    /// <summary>Does something that can be undone later.</summary>
    /// <param name="folder">Where files go if it is not one of the two sides.</param>
    /// <exception cref="IOException">It cannot be written down, so nothing was done.</exception>
    protected async Task<T> RecordAsync<T>(string title, Func<UndoRecorder, Task<T>> action, string? folder = null)
    {
        var (left, right) = Folders!.Value;
        await Task.Run(undoStore.RemoveOld);
        try
        {
            using var undo = undoStore.Begin(title, left, right, folder);
            return await action(undo);
        }
        finally
        {
            FindLastAction();
        }
    }

    protected void FindLastAction() =>
        (LastAction, LastUndone) = Folders is var (left, right) ? (undoStore.FindLast(left, right), undoStore.FindRedo(left, right)) : (null, null);

    protected void Report(PlanResult result)
    {
        var done = new List<string>();
        if (result.Moved > 0) done.Add($"{FolderTexts.Count(result.Moved, "file")} moved");
        if (result.Copied > 0) done.Add($"{FolderTexts.Count(result.Copied, "file")} copied");
        if (result.Deleted > 0) done.Add($"{FolderTexts.Count(result.Deleted, "file")} deleted");
        Report((result.WasCancelled ? "Stopped. " : "") + (done.Count == 0 ? "Done" : string.Join(", ", done)), result.Problems);
    }

    /// <summary>Tells what was done, and shows the first problems.</summary>
    protected void Report(string summary, IReadOnlyList<PlanProblem> problems)
    {
        ShowNotice(summary);
        if (problems.Count == 0) return;

        var lines = problems.Take(MaxListedProblems).Select(problem => problem.Path.Length == 0 ? problem.Message : $"{problem.Path}\n{problem.Message}");
        string more = problems.Count > MaxListedProblems ? $"\n\n…and {problems.Count - MaxListedProblems:N0} more." : "";
        Dialogs.ShowError($"{summary}. {FolderTexts.Count(problems.Count, "problem")}:\n\n{string.Join("\n\n", lines)}{more}");
    }

    protected override void UpdateCommands()
    {
        base.UpdateCommands();
        foreach (var command in new IRelayCommand[] { UndoCommand, RedoCommand, ShowUndoHistoryCommand }) command.NotifyCanExecuteChanged();
    }
}
