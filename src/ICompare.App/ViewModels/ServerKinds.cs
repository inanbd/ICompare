using ICompare.Core.Servers;

namespace ICompare.App.ViewModels;

public enum ServerKind
{
    /// <summary>Linux, web servers, and all others that are reached over SSH.</summary>
    Sftp,

    /// <summary>FTP that is encrypted with TLS.</summary>
    Ftps,

    Ftp,

    /// <summary>Nextcloud, network drives, and many companies.</summary>
    WebDav,

    /// <summary>The storage of Amazon and of all others that work the same way.</summary>
    S3,

    /// <summary>Shared folders of Windows computers and network drives (SMB).</summary>
    WindowsShare,
}

/// <summary>What the user sees and types for each kind of server.</summary>
public static class ServerKinds
{
    private const string AmazonHost = "s3.amazonaws.com";

    public static IReadOnlyList<KeyValuePair<ServerKind, string>> All { get; } =
    [
        new(ServerKind.Sftp, "SFTP (SSH)"),
        new(ServerKind.Ftps, "FTPS (encrypted FTP)"),
        new(ServerKind.Ftp, "FTP"),
        new(ServerKind.WebDav, "WebDAV"),
        new(ServerKind.S3, "S3 storage"),
        new(ServerKind.WindowsShare, "Windows share (SMB)"),
    ];

    /// <summary>The kind that an address belongs to.</summary>
    public static ServerKind Find(string address)
    {
        if (WindowsShare.Is(address) || !ServerPath.Is(address)) return WindowsShare.Is(address) ? ServerKind.WindowsShare : ServerKind.Sftp;
        string prefix = address[..(address.IndexOf("://", StringComparison.Ordinal) + 3)];
        return GetProtocol(prefix + "server") switch
        {
            ServerProtocol.Ftp => ServerKind.Ftp,
            ServerProtocol.Ftps => ServerKind.Ftps,
            ServerProtocol.WebDav or ServerProtocol.WebDavs => ServerKind.WebDav,
            ServerProtocol.S3 or ServerProtocol.S3Http => ServerKind.S3,
            _ => ServerKind.Sftp,
        };
    }

    /// <summary>The kind of an address that somebody types, which can change with what is in front of it.</summary>
    public static ServerKind Adjust(ServerKind kind, string address)
    {
        address = address.Trim().Trim('"');
        if (kind == ServerKind.S3 && address.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return kind;
        return WindowsShare.Is(address) || ServerPath.Is(address) ? Find(address) : kind;
    }

    /// <summary>What the server speaks, or null for a Windows share.</summary>
    public static ServerProtocol? GetProtocol(string address) => ServerPath.Is(address) ? ServerPath.Parse(address).Server.Protocol : null;

    /// <summary>Puts in front of a name what is missing for a whole address.</summary>
    public static string Complete(ServerKind kind, string address)
    {
        address = address.Trim().Trim('"');

        // Web addresses mean WebDAV otherwise.
        if (kind == ServerKind.S3 && address.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) address = address["https://".Length..];
        if (kind == ServerKind.S3 && address.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return ServerProtocol.S3Http.GetPrefix() + address["http://".Length..];
        if (address.Contains("://", StringComparison.Ordinal) || address.StartsWith(@"\\", StringComparison.Ordinal)) return address;
        return kind switch
        {
            ServerKind.WindowsShare => @"\\" + address.Replace('/', '\\'),
            ServerKind.Ftp => ServerProtocol.Ftp.GetPrefix() + address,
            ServerKind.Ftps => ServerProtocol.Ftps.GetPrefix() + address,
            ServerKind.WebDav => ServerProtocol.WebDavs.GetPrefix() + address,
            ServerKind.S3 => ServerProtocol.S3.GetPrefix() + address,
            _ => ServerProtocol.Sftp.GetPrefix() + address,
        };
    }

    public static string GetHint(ServerKind kind) => kind switch
    {
        ServerKind.Sftp => "For example server.example.com, or server.example.com:2222/var/www",
        ServerKind.Ftp or ServerKind.Ftps => "For example ftp.example.com, or ftp.example.com/public_html",
        ServerKind.WebDav => "For example https://cloud.example.com/remote.php/webdav",
        ServerKind.S3 => "The name of a bucket at Amazon, or an address like s3.example.com/bucket",
        _ => @"For example fileserver, or \\fileserver\projects",
    };

    /// <summary>A few letters that tell the kind.</summary>
    public static string GetName(ServerKind kind) => kind switch
    {
        ServerKind.Sftp => "SFTP",
        ServerKind.Ftps => "FTPS",
        ServerKind.Ftp => "FTP",
        ServerKind.WebDav => "WebDAV",
        ServerKind.S3 => "S3",
        _ => "Windows share",
    };

    public static string GetGlyph(ServerKind kind) => kind switch
    {
        ServerKind.WindowsShare => "\uE977",
        ServerKind.WebDav or ServerKind.S3 => "\uE753",
        _ => "\uE968",
    };

    /// <summary>The address of a saved server in the shortest form that <see cref="Complete"/> understands, with the folder but without the user.</summary>
    public static string GetText(SavedServer server)
    {
        if (!ServerPath.Is(server.Address)) return server.Folder.Length > 0 ? $@"{server.Address}\{server.Folder}" : server.Address;
        var address = ServerPath.Parse(server.Address).Server with { User = "" };
        string folder = server.Folder.Length == 0 || server.Folder.StartsWith('/') ? server.Folder : "/" + server.Folder;
        return address.Protocol switch
        {
            ServerProtocol.WebDavs => $"https://{address.DisplayName}{folder}",
            ServerProtocol.WebDav or ServerProtocol.S3Http => $"http://{address.DisplayName}{folder}",
            ServerProtocol.S3 when address.DisplayName == AmazonHost && folder.Length > 1 => folder[1..],
            _ => address.DisplayName + folder,
        };
    }
}
