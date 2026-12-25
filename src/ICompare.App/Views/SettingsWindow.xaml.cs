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

    /// <summary>Keeps the window as large as the largest tab so far, because one that jumps is hard to use.</summary>
    private void OnTabsSizeChanged(object sender, SizeChangedEventArgs e) => Tabs.MinHeight = Math.Max(Tabs.MinHeight, e.NewSize.Height);

    private void OnShowLicences(object sender, RoutedEventArgs e) => new LicencesWindow { Owner = this }.ShowDialog();
}
