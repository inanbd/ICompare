using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

public partial class FolderMergeView : UserControl
{
    public FolderMergeView() => InitializeComponent();

    private FolderMergeViewModel? ViewModel => DataContext as FolderMergeViewModel;

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is FolderMergeViewModel old)
        {
            old.PropertyChanged -= OnViewModelChanged;
            old.RowRequested -= OnRowRequested;
        }

        if (e.NewValue is FolderMergeViewModel current)
        {
            current.PropertyChanged += OnViewModelChanged;
            current.RowRequested += OnRowRequested;
        }
    }

    // Let the user go on with the keyboard when coming back from another tab, for example after merging a file.
    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ComparisonViewModel.IsSelected) && ViewModel!.IsSelected) FocusCurrent();
    }

    private void OnRowRequested(object? sender, EventArgs e) => FocusCurrent();

    // The rows are not there before the next layout.
    private void FocusCurrent() => Dispatcher.BeginInvoke(() =>
    {
        if (ViewModel?.Current is not { } row || !IsVisible) return;
        List.ScrollIntoView(row);
        List.UpdateLayout();
        if (!FilterBox.IsKeyboardFocused) (List.ItemContainerGenerator.ContainerFromItem(row) as UIElement ?? List).Focus();
    }, DispatcherPriority.Loaded);

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel is { } viewModel) viewModel.Selection = [.. List.SelectedItems.Cast<FolderMergeRow>()];
    }

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None || ViewModel is not { Current: { } row } viewModel) return;
        switch (e.Key)
        {
            case Key.Enter:
                if (viewModel.OpenItemCommand.CanExecute(null)) viewModel.OpenItemCommand.Execute(null);
                break;
            case Key.Right:
                viewModel.SetExpanded(row, true);
                break;
            case Key.Left when row.IsExpanded && row.CanExpand:
                viewModel.SetExpanded(row, false);
                break;
            case Key.Left:
                viewModel.GoToParent();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Two fast clicks on the arrow of a folder are something else.
        if (e.ChangedButton != MouseButton.Left || IsInButton(e.OriginalSource as DependencyObject)) return;
        if (ViewModel is { } viewModel && viewModel.OpenItemCommand.CanExecute(null)) viewModel.OpenItemCommand.Execute(null);
        e.Handled = true;

        static bool IsInButton(DependencyObject? element)
        {
            while (element is Visual and not ListBoxItem and not ButtonBase) element = VisualTreeHelper.GetParent(element);
            return element is ButtonBase;
        }
    }

    /// <summary>Offers what can be decided right where the result stands.</summary>
    private void OnResultClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount > 1 || sender is not FrameworkElement { DataContext: FolderMergeRow { State: not null } }) return;
        var menu = List.ContextMenu!;
        (menu.PlacementTarget, menu.Placement, menu.IsOpen) = (List, PlacementMode.MousePoint, true);
        e.Handled = true;
    }

    private void OnToolbarClick(object sender, RoutedEventArgs e)
    {
        // The same as in other tabs: clicking a button does not take the focus away from the rows.
        if (e.Source is ButtonBase && InputManager.Current.MostRecentInputDevice is MouseDevice) FocusCurrent();
    }

    private void OnPathSubmitted(object sender, RoutedEventArgs e) => FocusCurrent();

    private void OnFilterKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        List.Focus();
        e.Handled = true;
    }

    // Leaving the box applies the filter, also with the Enter key.
    private void OnFilterLostFocus(object sender, KeyboardFocusChangedEventArgs e) => ViewModel?.ApplyFilterCommand.Execute(null);
}
