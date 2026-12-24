using System.Windows;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

/// <summary>Lists what was done with files in the last days, to undo some of it or do it again.</summary>
public partial class UndoWindow : Window
{
    public UndoWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => ActionList.Focus();
    }

    private void OnUndo(object sender, RoutedEventArgs e) => Accept(false);

    private void OnRedo(object sender, RoutedEventArgs e) => Accept(true);

    private void Accept(bool isRedo)
    {
        ((UndoHistoryViewModel)DataContext).IsRedo = isRedo;
        DialogResult = true;
    }
}
