using System.Windows;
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

    private void OnShowLicences(object sender, RoutedEventArgs e) => new LicencesWindow { Owner = this }.ShowDialog();
}
