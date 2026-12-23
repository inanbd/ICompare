using System.Windows;
using System.Windows.Threading;
using ICompare.App.ViewModels;
using ICompare.App.Views;

namespace ICompare.App;

public partial class App : Application
{
    /// <summary>Opens the main window. Separate from the constructor so that tests can create windows themselves.</summary>
    internal void ShowMainWindow(string[] args)
    {
        DispatcherUnhandledException += OnUnhandledException;

        var viewModel = new MainViewModel(new Dialogs(), new RecycleBin());
        MainWindow = new MainWindow { DataContext = viewModel };
        MainWindow.Show();
        if (args.Length > 0) viewModel.Open(args[0], args.ElementAtOrDefault(1) ?? "");
    }

    private static void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Keep running, so that unsaved changes in other tabs are not lost.
        MessageBox.Show($"Something went wrong:\n\n{e.Exception.Message}", "ICompare", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
