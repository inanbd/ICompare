using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

/// <summary>Asks for a name, a date or attributes.</summary>
public partial class QuestionWindow : Window
{
    public QuestionWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => Question.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    private void OnNameLoaded(object sender, RoutedEventArgs e) => ((TextBox)sender).Select(0, ((NameViewModel)DataContext).SelectionLength);

    private void OnAccept(object sender, RoutedEventArgs e) => DialogResult = true;
}
