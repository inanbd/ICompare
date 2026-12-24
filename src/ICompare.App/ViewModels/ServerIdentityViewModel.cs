using ICompare.Core.Servers;

namespace ICompare.App.ViewModels;

/// <summary>Asks if a server is the right one, because the user has not used it before or because its key is another one now.</summary>
public sealed class ServerIdentityViewModel(ServerIdentity identity)
{
    public bool HasChanged => identity.HasChanged;

    public string Title => HasChanged ? "This may be another server" : "Is this the right server?";

    public string Headline => HasChanged ? $"{identity.Server} has another key than before" : $"This is your first connection to {identity.Server}";

    public string Explanation => HasChanged
        ? "Somebody may pretend to be this server to get your password and your files. It is harmless only if the server was set up again. "
            + "Ask its administrator, and go on only if the key below is the new one."
        : "The server shows the key below, so that nobody else can pretend to be it. If you can, compare it with what the administrator of the server or "
            + "its web page says. ICompare remembers the key and warns you if it ever changes.";

    public string Key => $"{identity.KeyType}\n{identity.Fingerprint}";

    public string AcceptLabel => HasChanged ? "Trust the new key" : "Yes, connect";
}
