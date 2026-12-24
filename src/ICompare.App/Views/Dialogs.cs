using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using ICompare.App.Integration;
using ICompare.App.ViewModels;
using ICompare.Core.Integration;
using ICompare.Core.Servers;
using ICompare.Core.Settings;
using Microsoft.Win32;

namespace ICompare.App.Views;

internal sealed class Dialogs : IDialogs
{
    private const string Title = "ICompare";
    private const string ClipboardBusy = "The clipboard is in use by another program. Try again.";

    public string? PickFile(string? currentPath)
    {
        var dialog = new OpenFileDialog { Title = "Choose a file", Filter = "All files|*.*" };
        return Show(dialog, currentPath);
    }

    public string? PickArchive(string? currentPath) =>
        Show(new OpenFileDialog { Title = "Choose an archive to compare", Filter = "ZIP and 7z archives|*.zip;*.7z|All files|*.*" }, currentPath);

    public string? PickSaveFile(string? currentPath)
    {
        // The caller asks before it replaces a file, whether it was picked here or typed.
        var dialog = new SaveFileDialog { Title = "Save the merged file as", Filter = "All files|*.*", OverwritePrompt = false };
        if (currentPath is not null && currentPath.IndexOfAny(Path.GetInvalidPathChars()) < 0) dialog.FileName = Path.GetFileName(currentPath);
        return Show(dialog, currentPath);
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

    public string? PickFolder(string? currentPath)
    {
        var dialog = new OpenFolderDialog { Title = "Choose a folder to compare" };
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

    public SaveChoice AskToSave(string message) =>
        MessageBox.Show(message, Title, MessageBoxButton.YesNoCancel, MessageBoxImage.Warning) switch
        {
            MessageBoxResult.Yes => SaveChoice.Save,
            MessageBoxResult.No => SaveChoice.Discard,
            _ => SaveChoice.Cancel,
        };

    public void ShowError(string message) => MessageBox.Show(message, Title, MessageBoxButton.OK, MessageBoxImage.Error);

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
    public void ShowInExplorer(string path) => Process.Start("explorer.exe", $"/select,\"{path}\"")?.Dispose();

    public void ShowSettings()
    {
        string executable = Environment.ProcessPath!;
        var settings = new SettingsViewModel(this, new Appearance(SettingsFile.Default), new ExplorerMenu(executable), new GitTool(executable));
        new SettingsWindow { DataContext = settings, Owner = Application.Current.MainWindow }.ShowDialog();
    }
}
