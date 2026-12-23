using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ICompare.App.Controls;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

public partial class TextCompareView : UserControl
{
    public TextCompareView() => InitializeComponent();

    private TextCompareViewModel? ViewModel => DataContext as TextCompareViewModel;

    private void OnPathKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || ViewModel?.CompareCommand.CanExecute(null) != true) return;
        ViewModel.CompareCommand.Execute(null);
        Surface.Focus();
        e.Handled = true;
    }

    private void OnCopyTextRequested(object? sender, CopyTextEventArgs e) => ViewModel?.CopyText(e.Side, e.FirstRow, e.LastRow);

    private void OnCopyLinesClick(object sender, RoutedEventArgs e) => Surface.RequestCopyText();
}
