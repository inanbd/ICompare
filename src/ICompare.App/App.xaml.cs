using System.Windows;
using System.Windows.Threading;
using ICompare.App.Integration;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core.Automation;
using ICompare.Core.Folders;
using ICompare.Core.Integration;
using ICompare.Core.Servers;
using ICompare.Core.Settings;
using ICompare.Core.Updates;

namespace ICompare.App;

public partial class App : Application
{
    internal Installation Installation { get; } = new(Environment.ProcessPath!);

    /// <summary>Opens the main window. Separate from the constructor so that tests can create windows themselves.</summary>
    /// <param name="channel">Brings further comparisons to this window, or null if it stands alone.</param>
    internal void ShowMainWindow(StartRequest request, WindowChannel? channel)
    {
        DispatcherUnhandledException += OnUnhandledException;

        new Appearance(SettingsFile.Default).Apply();
        ServerPool.Book = new ServerBook(SettingsFile.Default, new WindowsPasswords());
        ServerPool.SignIn = new SignInDialogs(Dispatcher);
        var dialogs = new Dialogs();
        var version = UpdateViewModel.RunningVersion;
        var source = ReleaseSource.Create(version);
        var update = new UpdateViewModel(dialogs, source, new UpdateCheck(source, version, SettingsFile.Default), Installation);
        var jobs = new SyncJobs(SavedComparisons.Default, new WindowsTasks(Environment.ProcessPath!), SyncLogs.Default);
        var viewModel = new MainViewModel(dialogs, new RecycleBin(), History.Default, jobs, UndoStore.Default, SettingsFile.Default, update);
        MainWindow = new MainWindow { DataContext = viewModel };

        // It has to fit on small screens.
        MainWindow.Width = Math.Min(MainWindow.Width, SystemParameters.WorkArea.Width);
        MainWindow.Height = Math.Min(MainWindow.Height, SystemParameters.WorkArea.Height);
        MainWindow.Show();
        viewModel.Start(request);
        Exit += (_, e) => e.ApplicationExitCode = viewModel.IsFinished ? 0 : 1;
        if (channel is null) return;
        Receive(channel, viewModel);

        // Windows that Git or a script waits for are not the place to ask about updates.
        var closing = new CancellationTokenSource();
        MainWindow.Closed += (_, _) => closing.Cancel();
        update.Watch(closing.Token);
        Installation.CleanUp();
        _ = Task.Run(UndoStore.Default.RemoveOld);
        _ = Task.Run(jobs.Repair);
        _ = Task.Run(new ExplorerMenu(Environment.ProcessPath!).Repair);
    }

    private async void Receive(WindowChannel channel, MainViewModel viewModel) => await channel.ReceiveAsync(request =>
    {
        viewModel.Start(request);
        if (MainWindow is not { } window) return;
        if (window.WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(window);
        window.Activate();
    });

    private static void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Keep running, so that unsaved changes in other tabs are not lost.
        MessageBox.Show($"Something went wrong:\n\n{e.Exception.Message}", "ICompare", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
