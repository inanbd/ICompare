namespace ICompare.App.ViewModels;

public enum SaveChoice
{
    Save,
    Discard,
    Cancel,
}

/// <summary>Questions to the user. Replaced by a fake in tests.</summary>
public interface IDialogs
{
    string? PickFile(string? currentPath);

    bool Confirm(string message, string action);

    SaveChoice AskToSave(string message);

    void ShowError(string message);

    void SetClipboardText(string text);

    string? GetClipboardText();
}
