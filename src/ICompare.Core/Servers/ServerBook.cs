using ICompare.Core.Settings;

namespace ICompare.Core.Servers;

/// <summary>Keeps passwords safe between two runs of the program.</summary>
public interface IPasswordStore
{
    /// <summary>Returns null if there is none.</summary>
    string? Read(string server);

    /// <exception cref="IOException">The password cannot be saved.</exception>
    void Write(string server, string user, string password);

    void Delete(string server);
}

/// <summary>A server that the user has signed in to before.</summary>
/// <param name="Address">sftp://user@host:port or \\server.</param>
/// <param name="KeyFile">The key that was used, or empty.</param>
public sealed record SavedServer(string Address, string User, string KeyFile = "");

/// <summary>Remembers servers in the settings, and passwords only in a place that is made for them.</summary>
/// <param name="passwords">Null to remember no passwords.</param>
public sealed class ServerBook(SettingsFile settings, IPasswordStore? passwords)
{
    private const int MaxServers = 20;

    /// <summary>False if passwords can only be used until the program ends.</summary>
    public bool CanKeepPasswords => passwords is not null;

    /// <summary>The latest one comes first.</summary>
    public IReadOnlyList<SavedServer> Servers => settings.Read().Servers;

    internal KnownServers KnownServers { get; } = new(settings.GetPath("known_hosts"));

    /// <summary>What is known about how to sign in to a server.</summary>
    internal ServerLogin? FindLogin(string address)
    {
        if (Servers.FirstOrDefault(server => IsSame(server.Address, address)) is not { } saved) return null;
        string? password = passwords?.Read(saved.Address);
        return new ServerLogin(saved.User, password ?? "", saved.KeyFile, IsRemembered: password is not null);
    }

    /// <summary>Remembers a server, and the password only if the user wants that.</summary>
    internal void Remember(string address, ServerLogin login)
    {
        try
        {
            var latest = new SavedServer(address, login.User, login.KeyFile);
            settings.Change(current => current with { Servers = [latest, .. current.Servers.Where(server => !IsSame(server.Address, address)).Take(MaxServers - 1)] });
            if (login.IsRemembered && login.Password.Length > 0) passwords?.Write(address, login.User, login.Password);
            else passwords?.Delete(address);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not worth to interrupt what the user is doing. The password will be asked for again.
        }
    }

    /// <summary>Forgets a server together with its password.</summary>
    /// <exception cref="IOException">The settings cannot be saved.</exception>
    public void Forget(SavedServer server)
    {
        passwords?.Delete(server.Address);
        settings.Change(current => current with { Servers = [.. current.Servers.Where(other => other != server)] });
    }

    private static bool IsSame(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
}
