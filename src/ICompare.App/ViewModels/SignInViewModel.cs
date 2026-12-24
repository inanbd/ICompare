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

    public string? UserHint => AllowsKeys ? null : @"For an account of a company, enter DOMAIN\name.";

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

    public string PasswordLabel => UsesKey ? "Passphrase of the key, if it has one" : "Password";

    public string RememberLabel => UsesKey ? "Remember the passphrase" : "Remember the password";

    /// <summary>An empty password is possible, although it is a bad idea.</summary>
    public bool CanSignIn => User.Trim().Length > 0 && (!UsesKey || KeyFile.Trim().Length > 0);

    /// <param name="password">Comes from the window, because boxes for passwords do not hand them out to anyone else.</param>
    public ServerLogin CreateLogin(string password) => new(User.Trim(), password, UsesKey ? KeyFile.Trim().Trim('"') : "", IsRemembered);
}
