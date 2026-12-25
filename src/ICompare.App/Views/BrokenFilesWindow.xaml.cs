using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

/// <summary>Lists files with mistakes. It stays open while the user goes through them.</summary>
public partial class BrokenFilesWindow : Window
{
    public BrokenFilesWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => FocusSelected();
    }

    // Focusing the list would not be enough for the arrow keys to start at the selected file.
    private void FocusSelected()
    {
        FileList.UpdateLayout();
        ((UIElement?)FileList.ItemContainerGenerator.ContainerFromItem(FileList.SelectedItem) ?? FileList).Focus();
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem && e.ChangedButton == MouseButton.Left) Open();
    }

    private void OnOpen(object sender, RoutedEventArgs e) => Open();

    private void Open()
    {
        var command = ((BrokenFilesViewModel)DataContext).OpenCommand;
        if (!command.CanExecute(null)) return;
        command.Execute(null);

        // The user will want to correct the mistake at once.
        Owner?.Activate();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
