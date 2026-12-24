using System.Windows;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

/// <summary>Shows the key of a server, and asks whether to trust it.</summary>
public partial class ServerIdentityWindow : Window
{
    public ServerIdentityWindow()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            // Pressing Enter without reading must not hand the password to somebody else.
            bool isDangerous = DataContext is ServerIdentityViewModel { HasChanged: true };
            if (!isDangerous) AcceptButton.SetResourceReference(StyleProperty, "AccentButtonStyle");
            (isDangerous ? CancelButton : AcceptButton).Focus();
        };
    }

    private void OnAccept(object sender, RoutedEventArgs e) => DialogResult = true;
}
