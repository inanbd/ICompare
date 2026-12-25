using ICompare.Core.Servers;

namespace ICompare.App.ViewModels;

/// <summary>Asks if a server is the right one, because the user has not used it before or because its key is another one now.</summary>
public sealed class ServerIdentityViewModel(ServerIdentity identity)
{
    public bool HasChanged => identity.HasChanged;

    public string Title => HasChanged ? "This may be another server" : "Is this the right server?";

    private bool HasCertificate => identity.Certificate is not null;

    public string Headline => HasChanged ? $"{identity.Server} has another {(HasCertificate ? "certificate" : "key")} than before"
        : HasCertificate ? $"The certificate of {identity.Server} is not trusted" : $"This is your first connection to {identity.Server}";

    public string Explanation => HasCertificate ? $"{identity.Certificate} {(HasChanged ? CertificateChanged : NewCertificate)}" : HasChanged
        ? "Somebody may pretend to be this server to get your password and your files. It is harmless only if the server was set up again. "
            + "Ask its administrator, and go on only if the key below is the new one."
        : "The server shows the key below, so that nobody else can pretend to be it. If you can, compare it with what the administrator of the server or "
            + "its web page says. ICompare remembers the key and warns you if it ever changes.";

    private const string CertificateChanged = "Somebody may pretend to be this server to get your password and your files. Go on only if you know that the server got a new certificate.";

    private const string NewCertificate = "That is usual for servers at home and inside of companies. On the internet it can mean that somebody pretends to be this server. "
        + "If you can, compare the fingerprint below with what the administrator of the server says. ICompare remembers it and warns you if it ever changes.";

    public string Key => $"{identity.KeyType}\n{identity.Fingerprint}";

    public string AcceptLabel => HasChanged ? $"Trust the new {(HasCertificate ? "certificate" : "key")}" : "Yes, connect";
}
