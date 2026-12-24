using System.Collections.Concurrent;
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

    /// <summary>Returns a connection to a server, and asks the user to sign in if that is necessary.</summary>
    /// <param name="asks">False to fail instead of asking.</param>
    /// <exception cref="OperationCanceledException">The user does not want to sign in.</exception>
    /// <exception cref="IOException">There is no connection.</exception>
    internal static ServerConnection Connect(ServerAddress address, bool asks, CancellationToken cancellationToken)
    {
        if (Find(address) is { } known) return known;

        // Both sides of a comparison often need the same server at the same time. One question is enough for that.
        var gate = Gates.GetOrAdd((address.Host, address.Port), _ => new SemaphoreSlim(1));
        gate.Wait(cancellationToken);
        try
        {
            if (Find(address) is { } other) return other;
            var connection = Open(address, asks ? SignIn : null, cancellationToken);
            lock (Connections) Connections.Insert(0, connection);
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

    private static ServerConnection? Find(ServerAddress address)
    {
        lock (Connections) return Connections.Find(connection => Matches(connection, address));
    }

    /// <summary>Without a user, any connection to the server will do.</summary>
    private static bool Matches(ServerConnection connection, ServerAddress address) =>
        connection.Address == address || (address.User.Length == 0 && connection.Address with { User = "" } == address);

    private static ServerConnection Open(ServerAddress address, ISignIn? signIn, CancellationToken cancellationToken)
    {
        if (address.User.Length == 0 && FindSaved(address) is { } saved) address = address with { User = saved };
        var login = address.User.Length == 0 ? null : Book.FindLogin(address.ToString());
        string? problem = null;

        // First whatever works without a question. A key can be protected with a passphrase, which is then asked for below.
        if (address.User.Length > 0)
        {
            try
            {
                return login is null || login is { Password: "", KeyFile: "" }
                    ? Try(address, null, signIn, cancellationToken)
                    : Try(address, login, signIn, cancellationToken);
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
            var request = new SignInRequest(address.DisplayName, login, AllowsKeys: true, problem);
            cancellationToken.ThrowIfCancellationRequested();
            login = signIn.GetLogin(request) ?? throw new OperationCanceledException();
            var server = address with { User = login.User };
            try
            {
                var connection = Try(server, login, signIn, cancellationToken);
                Book.Remember(server.ToString(), login);
                return connection;
            }
            catch (SignInException e)
            {
                problem = e.Message;
            }
        }
    }

    private static ServerConnection Try(ServerAddress address, ServerLogin? login, ISignIn? signIn, CancellationToken cancellationToken)
    {
        var connection = new ServerConnection(address, login, signIn, Book.KnownServers);
        connection.Connect(cancellationToken);
        return connection;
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
