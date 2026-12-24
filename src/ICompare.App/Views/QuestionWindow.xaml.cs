using System.Windows;
using System.Windows.Controls;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

/// <summary>Asks for a name, a date, attributes or how to compare.</summary>
public partial class QuestionWindow : Window
{
    private bool _hasInput;

    public QuestionWindow() => InitializeComponent();

    // The first of them gets the keyboard.
    private void OnInputLoaded(object sender, RoutedEventArgs e)
    {
        if (_hasInput) return;
        _hasInput = true;
        ((UIElement)sender).Focus();
        if (sender is TextBox box && DataContext is NameViewModel name) box.Select(0, name.SelectionLength);
    }

    private void OnAccept(object sender, RoutedEventArgs e) => DialogResult = true;
}
