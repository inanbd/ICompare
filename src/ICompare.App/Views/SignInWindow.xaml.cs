using System.IO;
using System.Windows;
using ICompare.App.ViewModels;
using ICompare.Core.Servers;
using Microsoft.Win32;

namespace ICompare.App.Views;

/// <summary>Asks how to sign in to a server.</summary>
public partial class SignInWindow : Window
{
    public SignInWindow()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (((SignInViewModel)DataContext).User.Length == 0) UserBox.Focus();
            else PasswordBox.Focus();
        };
    }

    /// <summary>What the user entered, or null if the user gave up.</summary>
    public ServerLogin? Login { get; private set; }

    private void OnSignIn(object sender, RoutedEventArgs e)
    {
        Login = ((SignInViewModel)DataContext).CreateLogin(PasswordBox.Password);
        DialogResult = true;
    }

    private void OnChooseKey(object sender, RoutedEventArgs e)
    {
        if (PickKeyFile(this) is { } file) ((SignInViewModel)DataContext).KeyFile = file;
    }

    internal static string? PickKeyFile(Window owner)
    {
        // This is where ssh-keygen puts them.
        string usual = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        var dialog = new OpenFileDialog { Title = "Choose a private key", Filter = "All files|*.*" };
        if (Directory.Exists(usual)) dialog.InitialDirectory = usual;
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }
}
