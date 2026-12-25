namespace ICompare.Core.Servers;

/// <summary>The language that a server speaks.</summary>
public enum ServerProtocol
{
    /// <summary>Files over SSH.</summary>
    Sftp,

    /// <summary>FTP as it always was, with nothing encrypted.</summary>
    Ftp,

    /// <summary>FTP that is encrypted with TLS, right from the start on port 990 and otherwise after the first words.</summary>
    Ftps,

    /// <summary>WebDAV over HTTP, with nothing encrypted.</summary>
    WebDav,

    /// <summary>WebDAV over HTTPS.</summary>
    WebDavs,

    /// <summary>The storage of Amazon, and of all others that offer the same interface.</summary>
    S3,

    /// <summary>The same over HTTP, with nothing encrypted.</summary>
    S3Http,
}

/// <summary>What the protocols look like in addresses.</summary>
public static class ServerProtocols
{
    /// <summary>The port on which FTP servers expect to encrypt everything from the start.</summary>
    internal const int ImplicitTlsPort = 990;

    /// <summary>The storage of Amazon itself. It knows where every bucket is.</summary>
    internal const string AmazonHost = "s3.amazonaws.com";

    private static readonly (string Prefix, ServerProtocol Protocol)[] Prefixes =
    [
        ("sftp://", ServerProtocol.Sftp),
        ("ftp://", ServerProtocol.Ftp),
        ("ftps://", ServerProtocol.Ftps),
        ("dav://", ServerProtocol.WebDav),
        ("davs://", ServerProtocol.WebDavs),
        ("s3://", ServerProtocol.S3),
        ("s3+http://", ServerProtocol.S3Http),

        // Other names for the same, which other programs use. Web addresses are what most WebDAV servers tell their users.
        ("ftpes://", ServerProtocol.Ftps),
        ("webdav://", ServerProtocol.WebDav),
        ("webdavs://", ServerProtocol.WebDavs),
        ("http://", ServerProtocol.WebDav),
        ("https://", ServerProtocol.WebDavs),
    ];

    /// <summary>How an address with this protocol starts.</summary>
    public static string GetPrefix(this ServerProtocol protocol) => Prefixes[(int)protocol].Prefix;

    public static int GetUsualPort(this ServerProtocol protocol) => protocol switch
    {
        ServerProtocol.Sftp => 22,
        ServerProtocol.Ftp or ServerProtocol.Ftps => 21,
        ServerProtocol.WebDav or ServerProtocol.S3Http => 80,
        _ => 443,
    };

    /// <summary>False if everybody on the way can read the password and the files.</summary>
    public static bool IsEncrypted(this ServerProtocol protocol) => protocol is not (ServerProtocol.Ftp or ServerProtocol.WebDav or ServerProtocol.S3Http);

    /// <summary>Finds the protocol of an address, and where the rest starts.</summary>
    internal static bool TryParse(string address, out ServerProtocol protocol, out int length)
    {
        // Asked for the path of every file, so the usual answer has to be quick.
        const int longest = 12;
        int colon = address.AsSpan(0, Math.Min(address.Length, longest)).IndexOf(':');
        if (colon > 1 && address.AsSpan(colon).StartsWith("://"))
        {
            foreach (var (prefix, known) in Prefixes)
            {
                if (prefix.Length != colon + 3 || !address.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                (protocol, length) = (known, prefix.Length);
                return true;
            }
        }

        (protocol, length) = (default, 0);
        return false;
    }
}
