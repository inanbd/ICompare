using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace ICompare.Core.Servers;

/// <summary>A server, and who signs in there.</summary>
/// <param name="User">Empty if it is not known yet. For S3 this is the access key.</param>
public sealed record ServerAddress(string User, string Host, int Port = ServerAddress.SshPort, ServerProtocol Protocol = ServerProtocol.Sftp)
{
    private const int SshPort = 22;

    /// <summary>The name of the server for people, without the user.</summary>
    public string DisplayName
    {
        get
        {
            string host = Host.Contains(':') ? $"[{Host}]" : Host;
            return Port == Protocol.GetUsualPort() ? host : string.Create(CultureInfo.InvariantCulture, $"{host}:{Port}");
        }
    }

    public override string ToString() => $"{Protocol.GetPrefix()}{(User.Length > 0 ? User + "@" : "")}{DisplayName}";
}

/// <summary>
/// A file or folder on a server: sftp://user@host:port/folder/file. Everything after the host is taken as it is, because
/// names on servers can contain any character except the slash.
/// </summary>
/// <param name="Path">Starts with a slash, or with "~" for the folder where the user starts.</param>
public sealed record ServerPath(ServerAddress Server, string Path)
{
    public const string Home = "~";

    /// <summary>True if a path is meant to lead to a server, even if something is wrong with it.</summary>
    public static bool Is([NotNullWhen(true)] string? path) => path is not null && ServerProtocols.TryParse(path, out _, out _);

    /// <exception cref="IOException">The path is not valid. The message says why.</exception>
    public static ServerPath Parse(string path)
    {
        if (!ServerProtocols.TryParse(path, out var protocol, out int start)) throw new IOException($"'{path}' is not an address of a server.");
        string rest = path[start..];
        int slash = rest.IndexOf('/');
        string server = slash < 0 ? rest : rest[..slash], inside = slash < 0 ? "" : rest[slash..];
        int at = server.LastIndexOf('@');
        string user = at < 0 ? "" : server[..at];

        // Paths are shown and remembered, so a password has no place in them.
        if (user.Contains(':')) throw new IOException("Leave the password out of the address. ICompare asks for it when it is needed.");
        var (host, port) = SplitPort(server[(at + 1)..], protocol);
        if (host.Length == 0 || host.AsSpan().ContainsAny(" \t\\") || port is < 1 or > ushort.MaxValue)
        {
            throw new IOException($"'{path}' is not a valid address. It should look like {protocol.GetPrefix()}name@server/folder.");
        }

        // In web addresses, a space is written as %20.
        if (path.StartsWith("http", StringComparison.OrdinalIgnoreCase)) inside = Uri.UnescapeDataString(inside);

        // Amazon and many others write only the name of the bucket. No server on the internet has a name without a dot.
        if (protocol == ServerProtocol.S3 && port == protocol.GetUsualPort() && !host.Contains('.') && !host.Contains(':') && host != "localhost")
        {
            (host, inside) = (ServerProtocols.AmazonHost, $"/{host}{inside}");
        }

        return new ServerPath(new ServerAddress(user, host.ToLowerInvariant(), port, protocol), Normalize(inside));
    }

    /// <summary>The path of an item in a folder.</summary>
    public static string Join(string folder, string name) => folder.EndsWith('/') ? folder + name : $"{folder}/{name}";

    /// <summary>The name of a file or folder.</summary>
    internal static string GetName(string path) => path[(path.LastIndexOf('/') + 1)..];

    /// <summary>The folder that contains an item, or null if there is none.</summary>
    public ServerPath? GetParent()
    {
        int slash = Path.LastIndexOf('/');
        return slash < 0 || Path.Length == 1 ? null : this with { Path = slash == 0 ? "/" : Path[..slash] };
    }

    public override string ToString() => Path.StartsWith('/') ? Server + Path : $"{Server}/{Path}";

    private static (string Host, int Port) SplitPort(string server, ServerProtocol protocol)
    {
        // IPv6 addresses contain colons themselves: [::1]:22
        int end = server.StartsWith('[') ? server.IndexOf(']') : -1;
        string host = end < 0 ? server : server[1..end], rest = end < 0 ? "" : server[(end + 1)..];
        int colon = end < 0 ? server.IndexOf(':') : -1;
        if (colon >= 0) (host, rest) = (server[..colon], server[colon..]);
        if (rest.Length == 0) return (host, protocol.GetUsualPort());
        return (host, rest[0] == ':' && int.TryParse(rest.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int port) ? port : 0);
    }

    /// <summary>Takes out what does not lead anywhere, like "." and "..".</summary>
    internal static string Normalize(string path)
    {
        var names = new List<string>();
        foreach (string name in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (name == ".") continue;
            if (name != "..") names.Add(name);
            else if (names.Count > 0 && names[^1] != Home) names.RemoveAt(names.Count - 1);
        }

        if (path.Length == 0) return Home;
        return names.Count > 0 && names[0] == Home ? string.Join('/', names) : "/" + string.Join('/', names);
    }
}
