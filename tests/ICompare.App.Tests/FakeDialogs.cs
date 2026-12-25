using ICompare.App.ViewModels;
using ICompare.Core.Servers;

namespace ICompare.App.Tests;

internal sealed class FakeDialogs : IDialogs
{
    public List<string> Errors { get; } = [];
    public List<string> Questions { get; } = [];
    public bool Confirms { get; set; } = true;
    public SaveChoice SaveChoice { get; set; } = SaveChoice.Discard;
    public string? Clipboard { get; set; }

    /// <summary>Every plan that was shown to the user.</summary>
    public List<PlanPreview> Plans { get; } = [];

    /// <summary>What the list of the last plan showed, because it describes the items as they are now.</summary>
    public IReadOnlyList<string> Steps { get; private set; } = [];
    public string? Folder { get; set; }

    public string? Archive { get; set; }

    /// <summary>The answer when asked where to save a file.</summary>
    public string? SaveFile { get; set; }

    public string? PickFile(string? currentPath) => null;

    public string? PickSaveFile(string? currentPath) => SaveFile;

    /// <summary>The folder for reports. Without it, the user gives up.</summary>
    public string? ReportFolder { get; set; }

    public string? PickReportFile(string name, bool isPdf) => ReportFolder is null ? null : System.IO.Path.Combine(ReportFolder, $"{name}.{(isPdf ? "pdf" : "html")}");

    /// <summary>The name that was suggested for the last snapshot.</summary>
    public string? SnapshotName { get; private set; }

    public string? PickSnapshotFile(string name)
    {
        SnapshotName = name;
        return SaveFile;
    }

    public IReportPrinter? Printer { get; set; }

    public IReportPrinter? PickPrinter(bool isPortrait) => Printer;

    public string? PickFolder(string? currentPath, string title) => Folder;

    public string? PickArchive(string? currentPath) => Archive;

    /// <summary>The answer when asked for something on a server, and where the search for it started.</summary>
    public ServerItem? ServerItem { get; set; }

    public string? ServerStart { get; private set; }

    public ServerItem? PickOnServer(string currentPath)
    {
        ServerStart = currentPath;
        return ServerItem;
    }

    public bool ConfirmPlan(PlanPreview preview)
    {
        Plans.Add(preview);
        Steps = [.. preview.Steps.Select(step => $"{step.Action}: {step.Path}")];
        return Confirms;
    }

    public bool Confirm(string message, string action)
    {
        Questions.Add(action);
        return Confirms;
    }

    /// <summary>Fills in what the user is asked for. Without it, the user gives up.</summary>
    public Action<QuestionViewModel>? Answer { get; set; }

    public bool Ask(QuestionViewModel question)
    {
        Questions.Add(question.Description);
        Answer?.Invoke(question);
        return Answer is not null && question.CanAccept;
    }

    public SaveChoice AskToSave(string message)
    {
        Questions.Add(message);
        return SaveChoice;
    }

    public void ShowError(string message) => Errors.Add(message);

    public List<string> Messages { get; } = [];

    public void ShowMessage(string message) => Messages.Add(message);

    /// <summary>The last list of files with mistakes.</summary>
    public BrokenFilesViewModel? BrokenFiles { get; private set; }

    public void ShowBrokenFiles(BrokenFilesViewModel files) => BrokenFiles = files;

    public void SetClipboardText(string text) => Clipboard = text;

    public string? GetClipboardText() => Clipboard;

    public void ShowInExplorer(string path) => Questions.Add(path);

    public void OpenFile(string path, bool choosesProgram) => Questions.Add($"{(choosesProgram ? "Choose a program for" : "Open")} {path}");

    public void OpenPage(Uri page) => Questions.Add(page.AbsoluteUri);

    public void ShowSettings(UpdateViewModel update) => Questions.Add("Settings");
}
