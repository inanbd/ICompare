using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

/// <summary>Finds text in all files of a tab. Hidden until the user asks for it.</summary>
public partial class FindBar : UserControl
{
    public FindBar() => InitializeComponent();

    /// <summary>Raised when the user closed the bar, so that the focus can go somewhere else.</summary>
    public event EventHandler? Closed;

    private SearchViewModel? ViewModel => DataContext as SearchViewModel;

    /// <summary>Closes the bar if it is open. Returns false if there was nothing to do.</summary>
    public bool Close()
    {
        if (ViewModel is not { IsOpen: true } viewModel) return false;
        viewModel.CloseCommand.Execute(null);
        Closed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is SearchViewModel old) old.FocusRequested -= OnFocusRequested;
        if (e.NewValue is SearchViewModel current) current.FocusRequested += OnFocusRequested;
    }

    private void OnFocusRequested(object? sender, EventArgs e)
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

    private void OnClosed(object sender, RoutedEventArgs e) => Closed?.Invoke(this, EventArgs.Empty);
}
