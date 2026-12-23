using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using ICompare.App.Controls;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

/// <summary>What the views of tabs with text have in common: where the focus goes, and the clipboard.</summary>
public abstract class TextTabView : UserControl
{
    private TextSurface _surface = null!;
    private FindBar _findBar = null!;

    private TextTabViewModel? ViewModel => DataContext as TextTabViewModel;

    /// <summary>Must be called once the elements of the view exist.</summary>
    protected void Connect(TextSurface surface, FindBar findBar)
    {
        (_surface, _findBar) = (surface, findBar);
        findBar.Closed += (_, _) => surface.Focus();
        surface.HiddenLinesRequested += (_, row) => ViewModel?.ShowHiddenLines(row);
        surface.CommandBindings.Add(new CommandBinding(ApplicationCommands.Cut, (_, _) => ViewModel?.CutSelection()));
        surface.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, (_, _) => ViewModel?.CopySelection()));
        surface.CommandBindings.Add(new CommandBinding(ApplicationCommands.Paste, (_, _) => ViewModel?.Paste()));
        surface.CommandBindings.Add(new CommandBinding(ApplicationCommands.SelectAll, (_, _) => ViewModel?.Editor?.SelectAll()));
        DataContextChanged += OnDataContextChanged;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape) e.Handled = _findBar.Close();
    }

    /// <summary>
    /// Clicking a button must not take the cursor out of the text. Keyboard users stay where they are, and so
    /// does the drop-down list, whose arrow is a button inside another control.
    /// </summary>
    protected void OnToolbarClick(object sender, RoutedEventArgs e)
    {
        if (e.Source is ButtonBase && InputManager.Current.MostRecentInputDevice is MouseDevice) _surface.Focus();
    }

    protected void OnPathSubmitted(object sender, RoutedEventArgs e) => _surface.Focus();

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is TextTabViewModel old) old.PropertyChanged -= OnViewModelChanged;
        if (e.NewValue is TextTabViewModel current) current.PropertyChanged += OnViewModelChanged;
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Let the user type right after a comparison is done. The text is not visible before the next layout.
        if (e.PropertyName != nameof(TextTabViewModel.Editor) || _findBar.IsKeyboardFocusWithin) return;
        Dispatcher.BeginInvoke(() => _surface.Focus(), DispatcherPriority.Loaded);
    }
}
