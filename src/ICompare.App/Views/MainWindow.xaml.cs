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
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is MainViewModel old) old.Update.Closing -= OnUpdateClosing;
            if (e.NewValue is MainViewModel current) current.Update.Closing += OnUpdateClosing;
        };
        Activated += async (_, _) =>
        {
            if (ViewModel?.SelectedTab is { } tab) await tab.CheckForExternalChangesAsync();
        };
    }

    // The user has already been asked about unsaved changes.
    private void OnUpdateClosing(object? sender, EventArgs e)
    {
        _closeConfirmed = true;
        Close();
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
