using Tmds.Ssh;

namespace ICompare.Core.Servers;

/// <summary>
/// The keys of servers that the user trusts, in the format of OpenSSH. Keys that are known to other programs are accepted
/// too, but their file is never changed.
/// </summary>
internal sealed class KnownServers(string path)
{
    private static readonly Lock Gate = new();

    public string FilePath => path;

    /// <summary>Trusts a key from now on, in the place of others that the server had before.</summary>
    /// <exception cref="IOException">The key cannot be saved.</exception>
    public void Trust(ServerAddress server, PublicKey key)
    {
        string name = server.Port == server.Protocol.GetUsualPort() ? server.Host : $"[{server.Host}]:{server.Port}";
        lock (Gate)
        {
            string[] lines = File.Exists(path) ? File.ReadAllLines(path) : [];
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllLines(temporary, [.. lines.Where(line => !line.StartsWith(name + " ", StringComparison.OrdinalIgnoreCase)), $"{name} {key}"]);
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
    }
}
