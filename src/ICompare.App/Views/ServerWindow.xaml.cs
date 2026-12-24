using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

/// <summary>Lets the user choose a file or folder on a server.</summary>
public partial class ServerWindow : Window
{
    private readonly ServerBrowserViewModel _browser;

    public ServerWindow(ServerBrowserViewModel browser)
    {
        InitializeComponent();
        DataContext = _browser = browser;
        browser.Chosen += (_, _) => DialogResult = true;
        browser.PropertyChanged += (_, e) =>
        {
            // The selection follows a moment later.
            if (e.PropertyName == nameof(browser.IsBusy) && browser is { IsBusy: false, Rows.Count: > 0 }) Dispatcher.BeginInvoke(FocusList, DispatcherPriority.Loaded);
        };
        Loaded += async (_, _) =>
        {
            AddressBox.Focus();
            await browser.StartAsync();
        };
    }

    /// <summary>Lets the user go on with the arrow keys in a folder that was just opened.</summary>
    private void FocusList()
    {
        ListBoxItem? item = null;
        if (FileList.SelectedItem is { } selected)
        {
            FileList.ScrollIntoView(selected);
            FileList.UpdateLayout();
            item = FileList.ItemContainerGenerator.ContainerFromItem(selected) as ListBoxItem;
        }

        ((UIElement?)item ?? FileList).Focus();
    }

    private void OnAddressKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) e.Handled = Run(_browser.ConnectCommand);
    }

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) e.Handled = Run(_browser.OpenRowCommand);
        else if (e.Key == Key.Back) e.Handled = Run(_browser.GoUpCommand);
    }

    private void OnListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Not on the scroll bar or below the last item.
        if (ItemsControl.ContainerFromElement(FileList, (DependencyObject)e.OriginalSource) is ListBoxItem) Run(_browser.OpenRowCommand);
    }

    private static bool Run(ICommand command)
    {
        if (command.CanExecute(null)) command.Execute(null);
        return true;
    }
}
