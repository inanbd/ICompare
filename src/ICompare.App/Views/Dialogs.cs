using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using ICompare.App.Integration;
using ICompare.App.Reports;
using ICompare.App.ViewModels;
using ICompare.Core.Integration;
using ICompare.Core.Servers;
using ICompare.Core.Settings;
using ICompare.Core.Snapshots;
using Microsoft.Win32;

namespace ICompare.App.Views;

internal sealed class Dialogs : IDialogs
{
    private const string Title = "ICompare";
    private const string ClipboardBusy = "The clipboard is in use by another program. Try again.";

    private BrokenFilesWindow? _brokenFiles;

    public string? PickFile(string? currentPath)
    {
        var dialog = new OpenFileDialog { Title = "Choose a file", Filter = "All files|*.*" };
        return Show(dialog, currentPath);
    }

    public string? PickArchive(string? currentPath) =>
        Show(new OpenFileDialog { Title = "Choose an archive or a snapshot to compare", Filter = "Archives and snapshots|*.zip;*.7z;*.icsnap|All files|*.*" }, currentPath);

    public string? PickSaveFile(string? currentPath)
    {
        // The caller asks before it replaces a file, whether it was picked here or typed.
        var dialog = new SaveFileDialog { Title = "Save the merged file as", Filter = "All files|*.*", OverwritePrompt = false };
        if (currentPath is not null && currentPath.IndexOfAny(Path.GetInvalidPathChars()) < 0) dialog.FileName = Path.GetFileName(currentPath);
        return Show(dialog, currentPath);
    }

    public string? PickReportFile(string name, bool isPdf) => PickNewFile("Save the report", isPdf ? "PDF files|*.pdf" : "Web pages|*.html;*.htm", isPdf ? ".pdf" : ".html", name);

    public string? PickSnapshotFile(string name) => PickNewFile("Save the snapshot", $"Snapshots|*{Snapshot.Extension}", Snapshot.Extension, name);

    private static string? PickNewFile(string title, string filter, string extension, string name)
    {
        var dialog = new SaveFileDialog
        {
            Title = title, Filter = filter, DefaultExt = extension, AddExtension = true,
            FileName = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)),
        };
        return dialog.ShowDialog(Application.Current.MainWindow) == true ? dialog.FileName : null;
    }

    public IReportPrinter? PickPrinter(bool isPortrait)
    {
        try
        {
            return Printer.Pick(isPortrait);
        }
        catch (IOException e)
        {
            ShowError(e.Message);
            return null;
        }
    }

    /// <summary>Starts in the folder of the current path, if there is one.</summary>
    private static string? Show(FileDialog dialog, string? currentPath)
    {
        try
        {
            if (Path.GetDirectoryName(currentPath) is { Length: > 0 } folder && Directory.Exists(folder)) dialog.InitialDirectory = folder;
        }
        catch (ArgumentException)
        {
            // The box may hold anything the user typed.
        }

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public string? PickFolder(string? currentPath, string title)
    {
        var dialog = new OpenFolderDialog { Title = title };
        if (Directory.Exists(currentPath)) dialog.InitialDirectory = currentPath;
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    public ServerItem? PickOnServer(string currentPath)
    {
        using var browser = new ServerBrowserViewModel(currentPath);
        return new ServerWindow(browser) { Owner = Application.Current.MainWindow }.ShowDialog() == true ? browser.Choice : null;
    }

    public bool ConfirmPlan(PlanPreview preview) =>
        new PlanWindow { DataContext = preview, Owner = Application.Current.MainWindow }.ShowDialog() == true;

    public bool Confirm(string message, string action) =>
        MessageBox.Show($"{message}\n\n{action}", Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            == MessageBoxResult.Yes;

    public bool Ask(QuestionViewModel question)
    {
        Window window = question switch
        {
            UndoHistoryViewModel => new UndoWindow(),
            CredentialViewModel => new CredentialWindow(),
            SyncLogViewModel => new SyncLogWindow(),
            _ => new QuestionWindow(),
        };
        window.DataContext = question;
        window.Owner = SignInDialogs.FindOwner();
        return window.ShowDialog() == true;
    }

    public void ShowBrokenFiles(BrokenFilesViewModel files)
    {
        // One list is enough.
        _brokenFiles?.Close();
        _brokenFiles = new BrokenFilesWindow { DataContext = files, Owner = Application.Current.MainWindow };
        _brokenFiles.Closed += (sender, _) => _brokenFiles = _brokenFiles == sender ? null : _brokenFiles;
        _brokenFiles.Show();
    }

    public SaveChoice AskToSave(string message) =>
        MessageBox.Show(message, Title, MessageBoxButton.YesNoCancel, MessageBoxImage.Warning) switch
        {
            MessageBoxResult.Yes => SaveChoice.Save,
            MessageBoxResult.No => SaveChoice.Discard,
            _ => SaveChoice.Cancel,
        };

    public void ShowError(string message) => MessageBox.Show(message, Title, MessageBoxButton.OK, MessageBoxImage.Error);

    public void ShowMessage(string message) => MessageBox.Show(message, Title, MessageBoxButton.OK, MessageBoxImage.Information);

    public void SetClipboardText(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (ExternalException)
        {
            ShowError(ClipboardBusy);
        }
    }

    public string? GetClipboardText()
    {
        try
        {
            return Clipboard.ContainsText() ? Clipboard.GetText() : null;
        }
        catch (ExternalException)
        {
            ShowError(ClipboardBusy);
            return null;
        }
    }

    // File names cannot contain quotes, so nothing can break out of them.
    public void ShowInExplorer(string path) => Process.Start("explorer.exe", Directory.Exists(path) ? $"\"{path}\"" : $"/select,\"{path}\"")?.Dispose();

    public void OpenFile(string path, bool choosesProgram)
    {
        try
        {
            var start = choosesProgram ? new ProcessStartInfo("rundll32.exe", $"shell32.dll,OpenAs_RunDLL {path}") : new ProcessStartInfo(path) { UseShellExecute = true };
            Process.Start(start)?.Dispose();
        }
        catch (Win32Exception e)
        {
            ShowError(e.Message);
        }
    }

    public void OpenPage(Uri page) => OpenFile(page.AbsoluteUri, choosesProgram: false);

    public void ShowSettings(UpdateViewModel update)
    {
        string executable = Environment.ProcessPath!;
        var settings = new SettingsViewModel(this, new Appearance(SettingsFile.Default), new ExplorerMenu(executable), new GitTool(executable), SettingsFile.Default, update);
        new SettingsWindow { DataContext = settings, Owner = Application.Current.MainWindow }.ShowDialog();
    }
}
