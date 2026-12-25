using System.Collections.Concurrent;
using ICompare.Core.Folders;
using ICompare.Core.Settings;

namespace ICompare.Core.Servers;

/// <summary>Holds the connections to servers, so that the user has to sign in only once.</summary>
public static class ServerPool
{
    // The latest one comes first.
    private static readonly List<ServerConnection> Connections = [];
    private static readonly ConcurrentDictionary<(string Host, int Port), SemaphoreSlim> Gates = new();

    /// <summary>Asks the user. Without it, only servers that need no questions can be used.</summary>
    public static ISignIn? SignIn { get; set; }

    public static ServerBook Book { get; set; } = new(SettingsFile.Default, null);

    /// <inheritdoc cref="Connect(ServerPath, bool, CancellationToken)" />
    internal static ServerConnection Connect(ServerAddress address, bool asks, CancellationToken cancellationToken) =>
        Connect(new ServerPath(address, ServerPath.Home), asks, cancellationToken);

    /// <summary>Returns a connection to the server of a path, and asks the user to sign in if that is necessary.</summary>
    /// <param name="asks">False to fail instead of asking.</param>
    /// <exception cref="OperationCanceledException">The user does not want to sign in.</exception>
    /// <exception cref="IOException">There is no connection.</exception>
    internal static ServerConnection Connect(ServerPath path, bool asks, CancellationToken cancellationToken)
    {
        var address = path.Server;
        if (Find(address) is { } known) return known;

        // Both sides of a comparison often need the same server at the same time. One question is enough for that.
        var gate = Gates.GetOrAdd((address.Host, address.Port), _ => new SemaphoreSlim(1));
        gate.Wait(cancellationToken);
        try
        {
            if (Find(address) is { } other) return other;
            var connection = Open(path, asks ? SignIn : null, cancellationToken);
            List<ServerConnection> refused;
            lock (Connections)
            {
                refused = Connections.Where(old => old.IsRefused && old.Address == connection.Address).ToList();
                Connections.RemoveAll(refused.Contains);
                Connections.Insert(0, connection);
            }

            foreach (var old in refused) old.Dispose();
            return connection;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Closes the connections to a server, so that the user has to sign in again.</summary>
    internal static void Disconnect(ServerAddress address)
    {
        List<ServerConnection> closed;
        lock (Connections)
        {
            closed = Connections.Where(connection => Matches(connection, address)).ToList();
            Connections.RemoveAll(closed.Contains);
        }

        foreach (var connection in closed) connection.Dispose();
    }

    /// <summary>Lets everything new sign in again. What is open keeps its connection, because it would be useless without it.</summary>
    internal static void Renew(SavedServer server)
    {
        if (!ServerPath.Is(server.Address)) return;
        var address = ServerPath.Parse(server.Address).Server;
        lock (Connections) Connections.RemoveAll(connection => Matches(connection, address));
    }

    /// <summary>Finds out if a user can sign in to a server. Remembers nothing except that the server is the right one.</summary>
    /// <exception cref="OperationCanceledException">The user does not trust the server.</exception>
    /// <exception cref="IOException">It does not work. The message says why.</exception>
    public static void Test(SavedServer server, string password, CancellationToken cancellationToken = default)
    {
        var login = new ServerLogin(server.User, password, server.KeyFile);
        if (WindowsShare.Is(server.Address))
        {
            WindowsShare.Test(server.Address, server.Folder, login);
            return;
        }

        var address = ServerPath.Parse(server.Address).Server;

        // Without anything to sign in with, the usual keys on this computer may do.
        bool hasNothing = address.Protocol == ServerProtocol.Sftp ? password.Length + server.KeyFile.Length == 0 : server.User.Length == 0;
        string folder = server.Folder.Length > 0 ? server.Folder : ServerPath.Home;
        using var connection = Try(new ServerPath(address, folder), hasNothing ? null : login, SignIn, server.Folder, cancellationToken);
        if (server.Folder.Length > 0 && connection.ReadDetails(folder, true, cancellationToken)?.IsFolder() != true) throw new DirectoryNotFoundException($"The connection works, but there is no folder '{folder}'.");
    }

    private static ServerConnection? Find(ServerAddress address)
    {
        lock (Connections) return Connections.Find(connection => Matches(connection, address) && !connection.IsRefused);
    }

    /// <summary>True if the server has let somebody in, but then wanted to know more.</summary>
    private static bool WasRefused(ServerAddress address)
    {
        lock (Connections) return Connections.Exists(connection => connection.IsRefused && connection.Address == address);
    }

    /// <summary>Without a user, any connection to the server will do.</summary>
    private static bool Matches(ServerConnection connection, ServerAddress address) =>
        connection.Address == address || (address.User.Length == 0 && connection.Address with { User = "" } == address);

    private static ServerConnection Open(ServerPath path, ISignIn? signIn, CancellationToken cancellationToken)
    {
        var address = path.Server;
        string? saved = address.User.Length == 0 ? FindSaved(address) : null;
        if (saved is not null) address = address with { User = saved };
        var login = address.User.Length == 0 ? null : Book.FindLogin(address.ToString());
        if (login is { Password: "", KeyFile: "" }) login = login with { IsRemembered = false };
        bool isKnown = login is { Password.Length: > 0 } or { KeyFile.Length: > 0 };
        string? problem = null;

        // First whatever works without a question. A key can be protected with a passphrase, which is then asked for below.
        // On this computer there can be keys for SSH, some web servers let everybody in, and others did so the last time.
        bool needsNoLogin = address.User.Length > 0 ? address.Protocol == ServerProtocol.Sftp
            : (saved is not null || address.Protocol is ServerProtocol.WebDav or ServerProtocol.WebDavs) && !WasRefused(address);
        if (isKnown || needsNoLogin)
        {
            try
            {
                return Try(path with { Server = address }, isKnown ? login : null, signIn, Book.FindFolder(address.ToString()), cancellationToken);
            }
            catch (SignInException e)
            {
                if (signIn is null) throw;
                if (login?.IsRemembered == true) problem = e.Message;
            }
        }

        if (signIn is null) throw new SignInException($"You are not signed in to {address.DisplayName}.");
        login ??= new ServerLogin(address.User, "");
        while (true)
        {
            var request = new SignInRequest(address.DisplayName, login, address.Protocol, problem);
            cancellationToken.ThrowIfCancellationRequested();
            login = signIn.GetLogin(request) ?? throw new OperationCanceledException();
            var server = address with { User = login.User };
            try
            {
                var connection = Try(path with { Server = server }, login, signIn, Book.FindFolder(server.ToString()), cancellationToken);
                Book.Remember(server.ToString(), login);
                return connection;
            }
            catch (SignInException e)
            {
                problem = e.Message;
            }
        }
    }

    private static ServerConnection Try(ServerPath path, ServerLogin? login, ISignIn? signIn, string startFolder, CancellationToken cancellationToken)
    {
        var connection = Create(path.Server, login, signIn, startFolder);
        try
        {
            connection.Connect(path.Path, cancellationToken);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static ServerConnection Create(ServerAddress address, ServerLogin? login, ISignIn? signIn, string startFolder)
    {
        if (address.Protocol == ServerProtocol.Sftp) return new SftpConnection(address, login, signIn, Book.KnownServers) { StartFolder = startFolder };
        var certificates = new CertificateCheck(address, Book.KnownCertificates, signIn);
        var dates = Book.GetDates(address);
        return address.Protocol switch
        {
            // Servers that are open for everybody expect this name, and any password.
            ServerProtocol.Ftp or ServerProtocol.Ftps => new FtpConnection(
                address, login is null or { User: "" } ? new ServerLogin("anonymous", "anonymous@") : login, certificates, dates) { StartFolder = startFolder },
            ServerProtocol.WebDav or ServerProtocol.WebDavs => new WebDavConnection(address, login, certificates, dates) { StartFolder = startFolder },
            _ => new S3Connection(address, login ?? new ServerLogin("", ""), certificates, dates) { StartFolder = startFolder },
        };
    }

    /// <summary>The user who signed in to a server the last time.</summary>
    private static string? FindSaved(ServerAddress address)
    {
        foreach (var server in Book.Servers)
        {
            if (server.Address.Equals((address with { User = server.User }).ToString(), StringComparison.OrdinalIgnoreCase)) return server.User;
        }

        return null;
    }
}
