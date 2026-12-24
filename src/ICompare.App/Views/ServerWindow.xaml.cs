using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
        Loaded += async (_, _) =>
        {
            AddressBox.Focus();
            await browser.StartAsync();
        };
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
