using CommunityToolkit.Mvvm.ComponentModel;
using ICompare.Core.Servers;

namespace ICompare.App.ViewModels;

/// <summary>Asks how to sign in to a server.</summary>
/// <param name="canRemember">False if there is no safe place for passwords.</param>
public sealed partial class SignInViewModel(SignInRequest request, bool canRemember) : ObservableObject
{
    public string Title => $"Sign in to {request.Server}";

    /// <summary>Why the last attempt failed, or null.</summary>
    public string? Problem => request.Problem;

    /// <summary>True if the user can sign in with a file instead of a password.</summary>
    public bool AllowsKeys => request.AllowsKeys;

    /// <summary>Storage has keys instead of names.</summary>
    private bool IsStorage => request.Protocol is ServerProtocol.S3 or ServerProtocol.S3Http;

    public string UserLabel => IsStorage ? "Access key" : "User name";

    public string? UserHint => request switch
    {
        { AllowsGuests: true } => "Leave everything empty if the server lets everybody in.",
        { AllowsKeys: true } => null,
        _ => @"For an account of a company, enter DOMAIN\name.",
    };

    /// <summary>A warning if others can read what is sent, or null.</summary>
    public string? Warning => request.Protocol?.IsEncrypted() == false ? NotEncrypted : null;

    internal const string NotEncrypted = "This connection is not encrypted. Others in the same network, or on the way, could read the password and your files.";

    public bool CanRemember => canRemember;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSignIn))]
    public partial string User { get; set; } = request.Login.User;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSignIn), nameof(PasswordLabel), nameof(RememberLabel))]
    public partial bool UsesKey { get; set; } = request.AllowsKeys && request.Login.KeyFile.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSignIn))]
    public partial string KeyFile { get; set; } = request.Login.KeyFile;

    [ObservableProperty]
    public partial bool IsRemembered { get; set; } = canRemember && request.Login.IsRemembered;

    public string PasswordLabel => UsesKey ? "Passphrase of the key, if it has one" : IsStorage ? "Secret key" : "Password";

    public string RememberLabel => UsesKey ? "Remember the passphrase" : IsStorage ? "Remember the secret key" : "Remember the password";

    /// <summary>An empty password is possible, although it is a bad idea.</summary>
    public bool CanSignIn => (User.Trim().Length > 0 || request.AllowsGuests) && (!UsesKey || KeyFile.Trim().Length > 0);

    /// <param name="password">Comes from the window, because boxes for passwords do not hand them out to anyone else.</param>
    public ServerLogin CreateLogin(string password) => new(User.Trim(), password, UsesKey ? KeyFile.Trim().Trim('"') : "", IsRemembered);
}
