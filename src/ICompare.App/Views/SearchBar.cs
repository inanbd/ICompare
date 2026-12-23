using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

/// <summary>What all find bars have in common. They are hidden until the user asks for them.</summary>
public abstract class SearchBar : UserControl
{
    private TextBox _box = null!;

    /// <summary>Raised when the user closed the bar, so that the focus can go somewhere else.</summary>
    public event EventHandler? Closed;

    private ISearch? ViewModel => DataContext as ISearch;

    /// <summary>Must be called once the elements of the bar exist.</summary>
    protected void Connect(TextBox box)
    {
        _box = box;
        box.KeyDown += OnBoxKeyDown;
        DataContextChanged += OnDataContextChanged;
    }

    /// <summary>Closes the bar if it is open. Returns false if there was nothing to do.</summary>
    public bool Close()
    {
        if (ViewModel is not { IsOpen: true } viewModel) return false;
        viewModel.Close.Execute(null);
        Closed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    protected void OnClosed(object sender, RoutedEventArgs e) => Closed?.Invoke(this, EventArgs.Empty);

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is ISearch old) old.FocusRequested -= OnFocusRequested;
        if (e.NewValue is ISearch current) current.FocusRequested += OnFocusRequested;
    }

    private void OnFocusRequested(object? sender, EventArgs e)
    {
        _box.Focus();
        _box.SelectAll();
    }

    private void OnBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || ViewModel is null) return;
        (Keyboard.Modifiers == ModifierKeys.Shift ? ViewModel.FindPrevious : ViewModel.FindNext).Execute(null);
        e.Handled = true;
    }
}
