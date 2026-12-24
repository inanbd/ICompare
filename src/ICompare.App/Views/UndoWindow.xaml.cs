using System.Windows;

namespace ICompare.App.Views;

/// <summary>Lists what was done with files in the last days, to undo some of it.</summary>
public partial class UndoWindow : Window
{
    public UndoWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => ActionList.Focus();
    }

    private void OnAccept(object sender, RoutedEventArgs e) => DialogResult = true;
}
