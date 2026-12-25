using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ICompare.Core.Servers;

namespace ICompare.App.ViewModels;

/// <summary>Lets the user fill in how to sign in to a server.</summary>
/// <param name="server">What is there now, or null to add a server.</param>
/// <param name="password">The password that is saved, or empty.</param>
/// <param name="canKeepPasswords">False if there is no safe place for passwords.</param>
public sealed partial class CredentialViewModel(SavedServer? server, string password, bool canKeepPasswords) : QuestionViewModel(
    server is null ? "Add a server" : "Edit a server", "", "Save"), IDisposable
{
    private CancellationTokenSource? _test;

    public bool CanKeepPasswords => canKeepPasswords;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept), nameof(AddressHint), nameof(UserLabel), nameof(UserHint), nameof(PasswordLabel), nameof(RevealLabel), nameof(AllowsKeys), nameof(UsesKey), nameof(Problem), nameof(Warning))]
    public partial ServerKind Kind { get; set; } = server is null ? ServerKind.Sftp : ServerKinds.Find(server.Address);

    /// <summary>The name of the server, which can also have a port and the folder to start in.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept), nameof(Problem), nameof(Warning))]
    public partial string Address { get; set; } = server is null ? "" : ServerKinds.GetText(server);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept), nameof(Problem))]
    public partial string User { get; set; } = server?.User ?? "";

    /// <summary>True if the user has chosen a key file, which only some servers know.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept), nameof(UsesKey), nameof(PasswordLabel), nameof(RevealLabel))]
    public partial bool PrefersKey { get; set; } = server?.KeyFile.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAccept))]
    public partial string KeyFile { get; set; } = server?.KeyFile ?? "";

    [ObservableProperty]
    public partial string Password { get; set; } = password;

    /// <summary>True to show the password in plain text.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RevealLabel))]
    public partial bool IsRevealed { get; set; }

    /// <summary>What came out of the test, or empty.</summary>
    [ObservableProperty]
    public partial string Result { get; private set; } = "";

    /// <summary>False if the test has failed.</summary>
    [ObservableProperty]
    public partial bool HasWorked { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestCommand))]
    public partial bool IsTesting { get; private set; }

    public bool AllowsKeys => Kind == ServerKind.Sftp;

    public bool UsesKey => AllowsKeys && PrefersKey;

    public string AddressHint => ServerKinds.GetHint(Kind);

    public string UserLabel => Kind == ServerKind.S3 ? "Access key" : "User name";

    public string UserHint => Kind switch
    {
        ServerKind.Sftp => "",
        ServerKind.WindowsShare => @"For an account of a company, enter DOMAIN\name. Leave it empty to be the user that you are in Windows.",
        _ => "Leave it empty if the server lets everybody in.",
    };

    public string PasswordLabel => UsesKey ? "Passphrase of the key, if it has one" : Kind == ServerKind.S3 ? "Secret key" : "Password";

    public string RevealLabel => $"{(IsRevealed ? "Hide" : "Show")} the {(UsesKey ? "passphrase" : Kind == ServerKind.S3 ? "secret key" : "password")}";

    /// <summary>A warning if others can read what is sent, or empty.</summary>
    public string Warning => TryCreate(out var created, out _) && ServerKinds.GetProtocol(created!.Address)?.IsEncrypted() == false ? SignInViewModel.NotEncrypted : "";

    /// <summary>What is wrong with the address or the name, or empty.</summary>
    public string Problem => Address.Trim().Length == 0 || TryCreate(out _, out string problem) ? "" : problem;

    public override bool CanAccept => TryCreate(out _, out _) && (User.Trim().Length > 0 || !AllowsKeys) && (!UsesKey || KeyFile.Trim().Length > 0);

    /// <summary>What the user has filled in, or null if something is wrong with it.</summary>
    public SavedServer? CreateServer() => TryCreate(out var created, out _) ? created : null;

    public void Dispose() => _test?.Cancel();

    partial void OnAddressChanged(string value)
    {
        Kind = ServerKinds.Adjust(Kind, value);
        Result = "";
    }

    partial void OnKindChanged(ServerKind value)
    {
        Result = "";
        TestCommand.NotifyCanExecuteChanged();
    }

    partial void OnUserChanged(string value) => Result = "";

    partial void OnPasswordChanged(string value) => Result = "";

    partial void OnKeyFileChanged(string value) => Result = "";

    partial void OnPrefersKeyChanged(bool value) => Result = "";

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName == nameof(CanAccept)) TestCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Tries to connect with what is filled in now.</summary>
    [RelayCommand(CanExecute = nameof(CanTest))]
    private async Task TestAsync()
    {
        if (CreateServer() is not { } created) return;
        HasWorked = false;
        if (Password.Length == 0 && created.User.Length > 0 && !AllowsKeys)
        {
            Result = $"Enter the {(Kind == ServerKind.S3 ? "secret key" : "password")} to test the connection.";
            return;
        }

        using var test = _test = new CancellationTokenSource();
        string password = Password;
        IsTesting = true;
        Result = "";
        try
        {
            await Task.Run(() => ServerPool.Test(created, password, test.Token), test.Token);
            HasWorked = true;
            Result = "The connection works.";
        }
        catch (OperationCanceledException)
        {
            // The window was closed, or the user does not trust the server.
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            Result = e.Message;
        }
        finally
        {
            _test = null;
            IsTesting = false;
        }
    }

    private bool CanTest() => CanAccept && !IsTesting;

    private bool TryCreate(out SavedServer? created, out string problem)
    {
        created = null;
        problem = "";
        string user = User.Trim(), text = Address.Trim();
        if (text.Length == 0) return false;
        string address = ServerKinds.Complete(Kind, text), key = UsesKey ? KeyFile.Trim().Trim('"') : "";
        if (Kind == ServerKind.WindowsShare)
        {
            string[] parts = WindowsShare.ToPath(address).Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return false;
            created = new SavedServer(@"\\" + parts[0], user, "", string.Join('\\', parts.Skip(1)));
            return true;
        }

        try
        {
            var path = ServerPath.Parse(address);
            if (user.AsSpan().ContainsAny(":/")) throw new IOException("A user name cannot contain “:” or “/”.");
            if (user.Length == 0) user = path.Server.User;

            // Browsers show a slash after the name of every server. That is not meant as a folder.
            string folder = path.Path == ServerPath.Home || (path.Path == "/" && Kind is ServerKind.WebDav or ServerKind.S3) ? "" : path.Path;
            created = new SavedServer((path.Server with { User = user }).ToString(), user, key, folder);
            return true;
        }
        catch (IOException e)
        {
            problem = e.Message;
            return false;
        }
    }
}
