using System.Windows;
using System.Windows.Input;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            if (DataContext is SettingsViewModel settings) await settings.LoadAsync();
        };
    }

    /// <summary>Keeps the window as large as the largest tab so far, because one that jumps is hard to use.</summary>
    private void OnTabsSizeChanged(object sender, SizeChangedEventArgs e) => Tabs.MinHeight = Math.Max(Tabs.MinHeight, e.NewSize.Height);

    private void OnCredentialKeyDown(object sender, KeyEventArgs e)
    {
        var credentials = ((SettingsViewModel)DataContext).Credentials;
        if (e.Key == Key.Enter) credentials.EditCommand.Execute(null);
        else if (e.Key == Key.Delete) credentials.RemoveCommand.Execute(null);
        else return;
        e.Handled = true; // Otherwise the Enter key would close this window.
    }

    private void OnCredentialDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (CredentialList.HasItemAt(e)) ((SettingsViewModel)DataContext).Credentials.EditCommand.Execute(null);
    }

    private void OnShowLicences(object sender, RoutedEventArgs e) => new LicencesWindow { Owner = this }.ShowDialog();
}
