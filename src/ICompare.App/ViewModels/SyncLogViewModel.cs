using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core.Automation;

namespace ICompare.App.ViewModels;

/// <summary>One time that a job was at work.</summary>
public sealed class SyncLogItem(SyncRun run)
{
    public SyncRun Run => run;

    public string Time => FolderTexts.FormatTimeAlone(run.StartedUtc);

    public string Summary => run.Outcome == SyncOutcome.Running ? "Running…" : run.Summary;

    public bool HasProblem => run.HasProblem;

    /// <summary>For screen readers.</summary>
    public override string ToString() => $"{Time}, {Summary}";
}

/// <summary>Shows what a job has done, every time that it was at work.</summary>
public sealed partial class SyncLogViewModel : QuestionViewModel
{
    private readonly SyncLogs _logs;
    private readonly IDialogs _dialogs;

    public SyncLogViewModel(SyncLogs logs, IDialogs dialogs, Guid job, string name) : base($"What “{name}” has done", "", "Close")
    {
        (_logs, _dialogs) = (logs, dialogs);
        Runs = [.. logs.Read().Where(run => run.Job == job).Select(run => new SyncLogItem(run))];
        Selected = Runs.Count > 0 ? Runs[0] : null;
    }

    /// <summary>The latest one comes first.</summary>
    public IReadOnlyList<SyncLogItem> Runs { get; }

    public bool IsEmpty => Runs.Count == 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenFileCommand), nameof(ShowFolderCommand))]
    public partial SyncLogItem? Selected { get; set; }

    /// <summary>The whole log of the selected time.</summary>
    [ObservableProperty]
    public partial string Text { get; private set; } = "";

    partial void OnSelectedChanged(SyncLogItem? value) => Text = value is null ? "" : _logs.ReadText(value.Run);

    /// <summary>Opens the log in the editor of Windows, for example to search in it or to save it somewhere else.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void OpenFile() => _dialogs.OpenFile(_logs.GetPath(Selected!.Run), choosesProgram: false);

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void ShowFolder() => _dialogs.ShowInExplorer(_logs.GetPath(Selected!.Run));

    private bool HasSelection() => Selected is not null;
}
