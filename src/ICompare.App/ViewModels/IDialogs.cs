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

    string? PickFolder(string? currentPath);

    string? PickArchive(string? currentPath);

    /// <summary>Lets the user choose a file or folder on a server.</summary>
    /// <param name="currentPath">Where to start, if this is on a server.</param>
    ServerItem? PickOnServer(string currentPath);

    /// <summary>Shows what is about to happen to the user's files. Returns true if it should be done.</summary>
    bool ConfirmPlan(PlanPreview preview);

    bool Confirm(string message, string action);

    SaveChoice AskToSave(string message);

    void ShowError(string message);

    void SetClipboardText(string text);

    string? GetClipboardText();

    void ShowInExplorer(string path);

    void ShowSettings();
}
