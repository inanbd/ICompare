using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ICompare.Core.Servers;

/// <summary>
/// Certificates that Windows does not trust, but the user does. Many servers in companies and homes have one that they
/// made themselves.
/// </summary>
internal sealed class KnownCertificates(string path)
{
    private readonly Lock _gate = new();

    /// <summary>What the user has trusted for a server, or null.</summary>
    public string? Find(ServerAddress server)
    {
        string name = GetName(server);
        try
        {
            lock (_gate) return Read().Find(line => IsFor(line, name))?[(name.Length + 1)..];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Trusts a certificate from now on, in the place of another one that the server had before.</summary>
    /// <exception cref="IOException">This cannot be saved.</exception>
    public void Trust(ServerAddress server, string fingerprint)
    {
        string name = GetName(server);
        lock (_gate)
        {
            var lines = Read();
            lines.RemoveAll(line => IsFor(line, name));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllLines(temporary, [.. lines, $"{name} {fingerprint}"]);
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
    }

    private static string GetName(ServerAddress server) => $"{server.Host}:{server.Port}";

    private static bool IsFor(string line, string name) => line.StartsWith(name + " ", StringComparison.OrdinalIgnoreCase);

    private List<string> Read() => File.Exists(path) ? [.. File.ReadAllLines(path)] : [];
}

/// <summary>Decides if a server is the right one by its certificate. Asks the user only if Windows does not trust it.</summary>
/// <param name="signIn">Null to refuse instead of asking.</param>
internal sealed class CertificateCheck(ServerAddress address, KnownCertificates known, ISignIn? signIn)
{
    private readonly Lock _oneAtATime = new();
    private volatile string? _trusted = known.Find(address);
    private volatile ServerIdentity? _refused;

    /// <summary>Called while the connection is made. That cannot wait for an answer of the user, so it fails first.</summary>
    public bool Accept(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None) return true;
        if (certificate is null) return false;
        string fingerprint = Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));
        if (fingerprint == _trusted) return true;
        _refused = new ServerIdentity(address.DisplayName, "SHA-256", string.Join(':', fingerprint.Chunk(2).Select(pair => new string(pair))), _trusted is not null)
        {
            Certificate = Describe(certificate, chain, errors),
        };
        return false;
    }

    /// <summary>
    /// Asks the user about the certificate that was refused last. Returns true if the connection should be tried again,
    /// and false if the certificate was not the reason why it failed.
    /// </summary>
    /// <exception cref="OperationCanceledException">The user does not trust the server.</exception>
    /// <exception cref="IOException">There is nobody to ask.</exception>
    public bool AskUser()
    {
        if (_refused is not { } identity) return false;

        // Many threads can fail at the same time. One question is enough for all.
        lock (_oneAtATime)
        {
            string fingerprint = identity.Fingerprint.Replace(":", "", StringComparison.Ordinal);
            if (fingerprint == _trusted) return true;
            if (signIn is null) throw new IOException($"It is not known if {address.DisplayName} is the right server. {identity.Certificate}");
            if (!signIn.Trusts(identity)) throw new OperationCanceledException();
            _trusted = fingerprint;
            _refused = null;
            try
            {
                known.Trust(address, fingerprint);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The user will be asked again the next time.
            }

            return true;
        }
    }

    /// <summary>Tells in plain words what is wrong with a certificate.</summary>
    private static string Describe(X509Certificate certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        using var details = new X509Certificate2(certificate);
        var reasons = new List<string>();
        var status = chain?.ChainStatus.Aggregate(X509ChainStatusFlags.NoError, (all, one) => all | one.Status) ?? X509ChainStatusFlags.NoError;
        if (status.HasFlag(X509ChainStatusFlags.NotTimeValid))
        {
            reasons.Add(details.NotAfter < DateTime.Now ? $"The certificate expired on {details.NotAfter:d}." : $"The certificate is valid only from {details.NotBefore:d} on.");
        }

        if (status.HasFlag(X509ChainStatusFlags.Revoked)) reasons.Add("The certificate was revoked by whoever issued it.");
        if (details.SubjectName.RawData.AsSpan().SequenceEqual(details.IssuerName.RawData)) reasons.Add("The server made its certificate itself.");
        else if ((status & (X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain)) != 0) reasons.Add($"Windows does not know who issued the certificate: {details.GetNameInfo(X509NameType.SimpleName, forIssuer: true)}.");
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch)) reasons.Add($"The certificate is for another name: {details.GetNameInfo(X509NameType.DnsName, forIssuer: false)}.");
        return reasons.Count == 0 ? "Windows does not trust the certificate of the server." : string.Join(' ', reasons);
    }
}
