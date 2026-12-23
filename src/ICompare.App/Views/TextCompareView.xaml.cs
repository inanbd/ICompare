using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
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

    private void OnPathChanged(object sender, TextChangedEventArgs e) => ShowEndOfPath((TextBox)sender);

    private void OnPathResized(object sender, SizeChangedEventArgs e) => ShowEndOfPath((TextBox)sender);

    /// <summary>The file name matters most, so show the end of a path that does not fit.</summary>
    private void ShowEndOfPath(TextBox box)
    {
        if (box.IsKeyboardFocused) return;
        Dispatcher.BeginInvoke(() => box.ScrollToHorizontalOffset(double.MaxValue), DispatcherPriority.Loaded);
    }

    private void OnCopyTextRequested(object? sender, CopyTextEventArgs e) => ViewModel?.CopyText(e.Side, e.FirstRow, e.LastRow);

    private void OnCopyLinesClick(object sender, RoutedEventArgs e) => Surface.RequestCopyText();
}
