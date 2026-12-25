using System.Windows;
using ICompare.App.ViewModels;

namespace ICompare.App.Views;

/// <summary>Shows how to sign in to a server, and lets the user change it.</summary>
public partial class CredentialWindow : Window
{
    public CredentialWindow()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            PasswordBox.Password = Credential.Password;
            AddressBox.Focus();
            AddressBox.SelectAll();
        };
    }

    private CredentialViewModel Credential => (CredentialViewModel)DataContext;

    // Boxes for passwords cannot be bound to anything.
    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (PasswordBox.Password != Credential.Password) Credential.Password = PasswordBox.Password;
    }

    private void OnReveal(object sender, RoutedEventArgs e)
    {
        bool isRevealed = Credential.IsRevealed = !Credential.IsRevealed;
        if (!isRevealed) PasswordBox.Password = Credential.Password;
        PasswordBox.Visibility = isRevealed ? Visibility.Collapsed : Visibility.Visible;
        PlainBox.Visibility = isRevealed ? Visibility.Visible : Visibility.Collapsed;
        RevealButton.Glyph = isRevealed ? "\uED1A" : "\uE7B3";
    }

    private void OnChooseKey(object sender, RoutedEventArgs e)
    {
        if (SignInWindow.PickKeyFile(this) is { } file) Credential.KeyFile = file;
    }

    private void OnAccept(object sender, RoutedEventArgs e) => DialogResult = true;
}
