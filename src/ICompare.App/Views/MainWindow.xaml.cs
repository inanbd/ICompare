using System.ComponentModel;
using System.IO;
using System.Windows;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

public partial class MainWindow : Window
{
    private bool _closeConfirmed;

    public MainWindow()
    {
        InitializeComponent();
        Activated += async (_, _) =>
        {
            if (ViewModel?.SelectedTab is { } tab) await tab.CheckForExternalChangesAsync();
        };
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closeConfirmed || ViewModel is null || ViewModel.Tabs.All(tab => !tab.HasUnsavedChanges)) return;

        // Saving takes time, so stay open now and close again once it is done.
        e.Cancel = true;
        await System.Windows.Threading.Dispatcher.Yield();
        if (!await ViewModel.ConfirmCloseAllAsync()) return;
        _closeConfirmed = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        foreach (var tab in ViewModel?.Tabs ?? []) tab.Dispose();
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = GetFiles(e).Length > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        var files = GetFiles(e);
        if (files.Length == 0 || ViewModel?.SelectedTab is not { } tab) return;
        e.Handled = true;
        if (files.Length >= 2)
        {
            ViewModel.Open(files[0], files[1]);
            return;
        }

        // One file goes to the side it was dropped on.
        if (e.GetPosition(this).X < ActualWidth / 2) tab.LeftPath = files[0];
        else tab.RightPath = files[0];
        if (tab.CompareCommand.CanExecute(null)) tab.CompareCommand.Execute(null);
    }

    private static string[] GetFiles(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] paths ? [.. paths.Where(File.Exists)] : [];
}
