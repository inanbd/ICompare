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
/// <param name="Folder">The folder that the user wants to start in, or empty if that is up to the server.</param>
public sealed record SavedServer(string Address, string User, string KeyFile = "", string Folder = "");

/// <summary>Remembers servers in the settings, and passwords only in a place that is made for them.</summary>
/// <param name="passwords">Null to remember no passwords.</param>
public sealed class ServerBook(SettingsFile settings, IPasswordStore? passwords)
{
    /// <summary>False if passwords can only be used until the program ends.</summary>
    public bool CanKeepPasswords => passwords is not null;

    /// <summary>The latest one comes first.</summary>
    public IReadOnlyList<SavedServer> Servers => settings.Read().Servers;

    internal KnownServers KnownServers { get; } = new(settings.GetPath("known_hosts"));

    internal KnownCertificates KnownCertificates { get; } = new(settings.GetPath("known_certificates"));

    /// <summary>The real dates of files that were uploaded to a server.</summary>
    internal ServerDates GetDates(ServerAddress server) => ServerDates.For(server, settings.GetPath("server-dates"));

    /// <summary>The folder that the user wants to start in, or empty if there is none.</summary>
    internal string FindFolder(string address) => Find(address)?.Folder ?? "";

    /// <summary>What is known about how to sign in to a server.</summary>
    internal ServerLogin? FindLogin(string address)
    {
        if (Find(address) is not { } saved) return null;
        string? password = passwords?.Read(saved.Address);
        return new ServerLogin(saved.User, password ?? "", saved.KeyFile, IsRemembered: password is not null);
    }

    /// <summary>Remembers a server that was used without a question, and puts it at the front.</summary>
    internal void Add(string address, string user)
    {
        try
        {
            var known = Servers;
            var latest = known.FirstOrDefault(server => IsSame(server.Address, address)) ?? new SavedServer(address, user);
            if (known.Count == 0 || known[0] != latest) PutFirst(latest);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not worth to interrupt what the user is doing.
        }
    }

    /// <summary>Remembers a server, and the password only if the user wants that.</summary>
    internal void Remember(string address, ServerLogin login)
    {
        try
        {
            PutFirst(new SavedServer(address, login.User, login.KeyFile, FindFolder(address)));
            if (login.IsRemembered && login.Password.Length > 0) passwords?.Write(address, login.User, login.Password);
            else passwords?.Delete(address);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not worth to interrupt what the user is doing. The password will be asked for again.
        }
    }

    /// <summary>The password that is remembered for a server, or null if there is none.</summary>
    public string? FindPassword(SavedServer server) => passwords?.Read(server.Address);

    /// <summary>Adds a server that the user has filled in, or changes one. New connections use it at once.</summary>
    /// <param name="old">What is replaced, or null to add a server.</param>
    /// <param name="password">Empty to ask for it with every start of the program.</param>
    /// <exception cref="IOException">The settings or the password cannot be saved.</exception>
    public void Save(SavedServer? old, SavedServer server, string password)
    {
        if (password.Length == 0) passwords?.Delete(server.Address);
        else (passwords ?? throw new IOException("There is no safe place for passwords.")).Write(server.Address, server.User, password);
        settings.Change(current =>
        {
            var servers = current.Servers.ToList();
            int place = Math.Max(old is null ? -1 : servers.FindIndex(other => IsSame(other.Address, old.Address)), 0);
            place -= servers.Take(place).Count(other => IsSame(other.Address, server.Address));
            servers.RemoveAll(other => IsSame(other.Address, server.Address) || (old is not null && IsSame(other.Address, old.Address)));
            servers.Insert(Math.Min(place, servers.Count), server);
            return current with { Servers = servers };
        });
        ServerPool.Renew(server);
        if (old is null || IsSame(old.Address, server.Address)) return;
        passwords?.Delete(old.Address);
        ServerPool.Renew(old);
    }

    /// <summary>Forgets a server together with its password.</summary>
    /// <exception cref="IOException">The settings cannot be saved.</exception>
    public void Forget(SavedServer server)
    {
        passwords?.Delete(server.Address);
        settings.Change(current => current with { Servers = [.. current.Servers.Where(other => other != server)] });
        ServerPool.Renew(server);
    }

    private void PutFirst(SavedServer latest) => settings.Change(
        current => current with { Servers = [latest, .. current.Servers.Where(server => !IsSame(server.Address, latest.Address))] });

    private SavedServer? Find(string address) => Servers.FirstOrDefault(server => IsSame(server.Address, address));

    private static bool IsSame(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
}
