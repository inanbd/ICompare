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
        e.Effects = GetPaths(e).Length > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        var paths = GetPaths(e);
        if (paths.Length == 0 || ViewModel?.SelectedTab is not { } tab) return;
        e.Handled = true;
        tab.Drop(paths, e.GetPosition(this).X / ActualWidth);
    }

    /// <summary>The files and folders that are dragged.</summary>
    internal static string[] GetPaths(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] paths ? [.. paths.Where(Path.Exists)] : [];
}
