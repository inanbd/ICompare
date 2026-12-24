using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

public partial class FolderCompareView : UserControl
{
    public FolderCompareView() => InitializeComponent();

    private FolderCompareViewModel? ViewModel => DataContext as FolderCompareViewModel;

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is FolderCompareViewModel old)
        {
            old.PropertyChanged -= OnViewModelChanged;
            old.SynchronizingOffered -= OnSynchronizingOffered;
        }

        if (e.NewValue is FolderCompareViewModel current)
        {
            current.PropertyChanged += OnViewModelChanged;
            current.SynchronizingOffered += OnSynchronizingOffered;
        }
    }

    // After the rows have got the focus, or the menu would close again.
    private void OnSynchronizingOffered(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        if (IsVisible) SynchronizeMenu.IsSubmenuOpen = true;
    }, DispatcherPriority.Input);

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Let the user move with the keyboard right after a comparison and when coming back from another tab.
        // The rows are not visible before the next layout.
        bool isShown = e.PropertyName == nameof(FolderCompareViewModel.Browser) || (e.PropertyName == nameof(ComparisonViewModel.IsSelected) && ViewModel!.IsSelected);
        if (isShown && !FilterBox.IsKeyboardFocused) Dispatcher.BeginInvoke(() => Surface.Focus(), DispatcherPriority.Loaded);
    }

    private void OnToolbarClick(object sender, RoutedEventArgs e)
    {
        // The same as in text tabs: clicking a button does not take the focus away from the rows.
        if (e.Source is ButtonBase && InputManager.Current.MostRecentInputDevice is MouseDevice) Surface.Focus();
    }

    private void OnPathSubmitted(object sender, RoutedEventArgs e) => Surface.Focus();

    private void OnFilterKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        Surface.Focus();
        e.Handled = true;
    }

    // Leaving the box applies the filter, also with the Enter key.
    private void OnFilterLostFocus(object sender, KeyboardFocusChangedEventArgs e) => ViewModel?.ApplyFilterCommand.Execute(null);
}
