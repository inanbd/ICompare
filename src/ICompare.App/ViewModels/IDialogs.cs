using System.Windows;
using System.Windows.Documents;
using ICompare.Core.Servers;

namespace ICompare.App.ViewModels;

public enum SaveChoice
{
    Save,
    Discard,
    Cancel,
}

/// <summary>A printer that the user has chosen.</summary>
public interface IReportPrinter
{
    /// <summary>The paper, in units of 1/96 inch.</summary>
    Size PageSize { get; }

    /// <summary>Prints on the thread that calls it, which must be made for windows, but does not have to be the one of the app.</summary>
    /// <exception cref="System.IO.IOException">The printer does not work.</exception>
    void Print(DocumentPaginator pages, string title);
}

/// <summary>Everything that opens another window. Replaced by a fake in tests.</summary>
public interface IDialogs
{
    string? PickFile(string? currentPath);

    /// <summary>Asks where to save a file. The file may exist already.</summary>
    string? PickSaveFile(string? currentPath);

    /// <summary>Asks where to save a report. The user has agreed to replace a file that exists already.</summary>
    /// <param name="name">The suggested name, without an ending.</param>
    string? PickReportFile(string name, bool isPdf);

    /// <summary>Asks where to save a snapshot. The user has agreed to replace a file that exists already.</summary>
    /// <param name="name">The suggested name, without an ending.</param>
    string? PickSnapshotFile(string name);

    /// <summary>Asks for a printer and its options.</summary>
    /// <param name="isPortrait">How the paper lies in the beginning.</param>
    IReportPrinter? PickPrinter(bool isPortrait);

    string? PickFolder(string? currentPath, string title = "Choose a folder to compare");

    /// <summary>Asks for an archive or a snapshot.</summary>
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
