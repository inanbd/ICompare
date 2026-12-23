using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

public partial class TextCompareView : UserControl
{
    public TextCompareView() => InitializeComponent();

    private TextCompareViewModel? ViewModel => DataContext as TextCompareViewModel;

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is TextCompareViewModel old)
        {
            old.PropertyChanged -= OnViewModelChanged;
            old.SearchFocusRequested -= OnSearchFocusRequested;
        }

        if (e.NewValue is TextCompareViewModel current)
        {
            current.PropertyChanged += OnViewModelChanged;
            current.SearchFocusRequested += OnSearchFocusRequested;
        }
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Let the user type right after a comparison is done. The text is not visible before the next layout.
        if (e.PropertyName != nameof(TextCompareViewModel.Editor) || FindBox.IsKeyboardFocused) return;
        Dispatcher.BeginInvoke(() => Surface.Focus(), DispatcherPriority.Loaded);
    }

    private void OnSearchFocusRequested(object? sender, EventArgs e)
    {
        FindBox.Focus();
        FindBox.SelectAll();
    }

    private void OnFindKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || ViewModel is null) return;
        (Keyboard.Modifiers == ModifierKeys.Shift ? ViewModel.FindPreviousCommand : ViewModel.FindNextCommand).Execute(null);
        e.Handled = true;
    }

    private void OnViewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || ViewModel is not { IsSearchOpen: true }) return;
        ViewModel.CloseSearchCommand.Execute(null);
        Surface.Focus();
        e.Handled = true;
    }

    private void OnSearchClosed(object sender, RoutedEventArgs e) => Surface.Focus();

    private void OnToolbarClick(object sender, RoutedEventArgs e)
    {
        // Clicking a button must not take the cursor out of the text. Keyboard users stay where they are, and
        // so does the drop-down list, whose arrow is a button inside another control.
        if (e.Source is ButtonBase && InputManager.Current.MostRecentInputDevice is MouseDevice) Surface.Focus();
    }

    private void OnPathKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || ViewModel?.CompareCommand.CanExecute(null) != true) return;
        ViewModel.CompareCommand.Execute(null);
        Surface.Focus();
        e.Handled = true;
    }

    private void OnPathChanged(object sender, TextChangedEventArgs e) => ShowEndOfPath((TextBox)sender);

    private void OnPathResized(object sender, SizeChangedEventArgs e) => ShowEndOfPath((TextBox)sender);

    /// <summary>The file name matters most, so show the end of a path that does not fit.</summary>
    private void ShowEndOfPath(TextBox box)
    {
        if (box.IsKeyboardFocused) return;
        Dispatcher.BeginInvoke(() => box.ScrollToHorizontalOffset(double.MaxValue), DispatcherPriority.Loaded);
    }

    private void OnHiddenLinesRequested(object? sender, long row) => ViewModel?.ShowHiddenLines(row);

    private void OnCut(object sender, ExecutedRoutedEventArgs e) => ViewModel?.CutSelection();

    private void OnCopy(object sender, ExecutedRoutedEventArgs e) => ViewModel?.CopySelection();

    private void OnPaste(object sender, ExecutedRoutedEventArgs e) => ViewModel?.Paste();

    private void OnSelectAll(object sender, ExecutedRoutedEventArgs e) => ViewModel?.Editor?.SelectAll();
}
