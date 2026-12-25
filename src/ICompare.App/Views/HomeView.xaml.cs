using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

/// <summary>The page of a new tab.</summary>
public partial class HomeView : UserControl
{
    public HomeView()
    {
        InitializeComponent();

        // The latest comparison is one key away.
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) Dispatcher.BeginInvoke(HistoryList.FocusSelected, DispatcherPriority.Loaded);
        };
    }

    private HomeViewModel? ViewModel => DataContext as HomeViewModel;

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.F || Keyboard.Modifiers != ModifierKeys.Control) return;
        SearchBox.Focus();
        SearchBox.SelectAll();
        e.Handled = true;
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) e.Handled = Run(ViewModel?.OpenCommand);
        else if (e.Key == Key.Escape && SearchBox.Text.Length > 0) SearchBox.Clear();
        else return;
        e.Handled = true;
    }

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) e.Handled = Run(ViewModel?.OpenCommand);
        if (e.Key is not (Key.Delete or Key.F2)) return;
        e.Handled = Run(e.Key == Key.F2 ? ViewModel?.RenameCommand : ViewModel?.RemoveCommand);
        Dispatcher.BeginInvoke(HistoryList.FocusSelected, DispatcherPriority.Loaded);
    }

    private void OnListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (HistoryList.HasItemAt(e)) Run(ViewModel?.OpenCommand);
    }

    private void OnTileDragEnter(object sender, DragEventArgs e) => ((FrameworkElement)sender).Tag = MainWindow.GetPaths(e).Length > 0 ? "Drop" : null;

    private void OnTileDragLeave(object sender, DragEventArgs e) => ((FrameworkElement)sender).Tag = null;

    private void OnTileDrop(object sender, DragEventArgs e)
    {
        var tile = (FrameworkElement)sender;
        tile.Tag = null;
        if (MainWindow.GetPaths(e) is not { Length: > 0 } paths || tile.DataContext is not StartChoice choice) return;
        e.Handled = true;
        ViewModel?.Choose(choice, paths);
    }

    private static bool Run(ICommand? command)
    {
        if (command?.CanExecute(null) == true) command.Execute(null);
        return true;
    }
}
