using System.Windows;
using System.Windows.Threading;
using ICompare.App.Integration;
using ICompare.App.ViewModels;
using ICompare.App.Views;
using ICompare.Core.Integration;
using ICompare.Core.Servers;
using ICompare.Core.Settings;

namespace ICompare.App;

public partial class App : Application
{
    /// <summary>Opens the main window. Separate from the constructor so that tests can create windows themselves.</summary>
    /// <param name="channel">Brings further comparisons to this window, or null if it stands alone.</param>
    internal void ShowMainWindow(StartRequest request, WindowChannel? channel)
    {
        DispatcherUnhandledException += OnUnhandledException;

        new Appearance(SettingsFile.Default).Apply();
        ServerPool.Book = new ServerBook(SettingsFile.Default, new WindowsPasswords());
        ServerPool.SignIn = new SignInDialogs(Dispatcher);
        var viewModel = new MainViewModel(new Dialogs(), new RecycleBin(), History.Default);
        MainWindow = new MainWindow { DataContext = viewModel };
        MainWindow.Show();
        viewModel.Start(request);
        Exit += (_, e) => e.ApplicationExitCode = viewModel.IsFinished ? 0 : 1;
        if (channel is not null) Receive(channel, viewModel);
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
