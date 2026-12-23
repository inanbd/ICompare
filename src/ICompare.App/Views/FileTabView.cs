using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

/// <summary>What the views of tabs with files have in common: where the focus goes.</summary>
public abstract class FileTabView : UserControl
{
    private FrameworkElement _content = null!;
    private string _property = "";

    /// <summary>True if the user is doing something that must not be interrupted when a comparison is done.</summary>
    protected virtual bool KeepsFocus => false;

    /// <summary>Must be called once the elements of the view exist.</summary>
    /// <param name="content">The element that shows the files.</param>
    /// <param name="property">The property of the view model that changes when other files are shown.</param>
    protected void Connect(FrameworkElement content, string property)
    {
        (_content, _property) = (content, property);
        DataContextChanged += OnDataContextChanged;
    }

    /// <summary>
    /// Clicking a button must not take the focus away from the files. Keyboard users stay where they are, and so
    /// does the drop-down list, whose arrow is a button inside another control.
    /// </summary>
    protected void OnToolbarClick(object sender, RoutedEventArgs e)
    {
        if (e.Source is ButtonBase && InputManager.Current.MostRecentInputDevice is MouseDevice) _content.Focus();
    }

    protected void OnPathSubmitted(object sender, RoutedEventArgs e) => _content.Focus();

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is ComparisonViewModel old) old.PropertyChanged -= OnViewModelChanged;
        if (e.NewValue is not ComparisonViewModel current) return;
        current.PropertyChanged += OnViewModelChanged;

        // Small files can be open before there is a view for them.
        if (current.HasSession) FocusContent();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == _property) FocusContent();
    }

    /// <summary>Lets the user go on with the keyboard right after a comparison. The files are not visible before the next layout.</summary>
    private void FocusContent()
    {
        if (!KeepsFocus) Dispatcher.BeginInvoke(() => _content.Focus(), DispatcherPriority.Loaded);
    }
}
