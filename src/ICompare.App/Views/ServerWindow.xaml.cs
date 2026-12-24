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
            // Lets the user go on with the arrow keys. The selection follows a moment later.
            if (e.PropertyName == nameof(browser.IsBusy) && browser is { IsBusy: false, Rows.Count: > 0 }) Dispatcher.BeginInvoke(FileList.FocusSelected, DispatcherPriority.Loaded);
        };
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
        if (FileList.HasItemAt(e)) Run(_browser.OpenRowCommand);
    }

    private static bool Run(ICommand command)
    {
        if (command.CanExecute(null)) command.Execute(null);
        return true;
    }
}
