using ICompare.Core.Servers;

namespace ICompare.App.ViewModels;

public enum SaveChoice
{
    Save,
    Discard,
    Cancel,
}

/// <summary>Everything that opens another window. Replaced by a fake in tests.</summary>
public interface IDialogs
{
    string? PickFile(string? currentPath);

    /// <summary>Asks where to save a file. The file may exist already.</summary>
    string? PickSaveFile(string? currentPath);

    string? PickFolder(string? currentPath, string title = "Choose a folder to compare");

    string? PickArchive(string? currentPath);

    /// <summary>Lets the user choose a file or folder on a server.</summary>
    /// <param name="currentPath">Where to start, if this is on a server.</param>
    ServerItem? PickOnServer(string currentPath);

    /// <summary>Shows what is about to happen to the user's files. Returns true if it should be done.</summary>
    bool ConfirmPlan(PlanPreview preview);

    bool Confirm(string message, string action);

    /// <summary>Lets the user fill something in. Returns false if the user gave up.</summary>
    bool Ask(QuestionViewModel question);

    SaveChoice AskToSave(string message);

    void ShowError(string message);

    void ShowMessage(string message);

    /// <summary>Lists files with mistakes in a window that stays open while the user goes through them.</summary>
    void ShowBrokenFiles(BrokenFilesViewModel files);

    void SetClipboardText(string text);

    string? GetClipboardText();

    /// <summary>Opens a folder in Explorer, or the folder around a file.</summary>
    void ShowInExplorer(string path);

    /// <summary>Opens a file in the program that belongs to it.</summary>
    /// <param name="choosesProgram">True to let Windows ask which program to use.</param>
    void OpenFile(string path, bool choosesProgram);

    /// <summary>Opens a page in the browser.</summary>
    void OpenPage(Uri page);

    void ShowSettings(UpdateViewModel update);
}
