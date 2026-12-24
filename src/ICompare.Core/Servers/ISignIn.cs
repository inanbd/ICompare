namespace ICompare.Core.Servers;

/// <summary>How a user signs in to a server.</summary>
/// <param name="User">For Windows shares this can include a domain: DOMAIN\name.</param>
/// <param name="Password">With a key file, this is the passphrase that protects it.</param>
/// <param name="KeyFile">A private key, or empty to sign in with the password.</param>
/// <param name="IsRemembered">Keep the password for the next time.</param>
public sealed record ServerLogin(string User, string Password, string KeyFile = "", bool IsRemembered = false)
{
    // A record would show all of its values, and passwords must not end up in messages or logs.
    public override string ToString() => User;
}

/// <summary>What the user is asked before signing in.</summary>
/// <param name="Server">The name of the server.</param>
/// <param name="Login">What is known already, or what did not work.</param>
/// <param name="AllowsKeys">False if there is only a password.</param>
/// <param name="Problem">Why the last attempt failed, or null.</param>
public sealed record SignInRequest(string Server, ServerLogin Login, bool AllowsKeys, string? Problem);

/// <summary>The key by which a server can be told from others that only pretend to be it.</summary>
/// <param name="HasChanged">True if the server had another key before.</param>
public sealed record ServerIdentity(string Server, string KeyType, string Fingerprint, bool HasChanged);

/// <summary>A question that a server asks while the user signs in, for example for a code from a phone.</summary>
public sealed record ServerQuestion(string Server, string Explanation, string Text, bool IsSecret);

/// <summary>Asks the user what is needed to sign in to servers. Called by background threads, which wait for the answer.</summary>
public interface ISignIn
{
    /// <summary>Returns null if the user gives up.</summary>
    ServerLogin? GetLogin(SignInRequest request);

    /// <summary>Asks if this is the right server.</summary>
    bool Trusts(ServerIdentity identity);

    /// <summary>Returns null if the user gives up.</summary>
    string? Answer(ServerQuestion question);
}
