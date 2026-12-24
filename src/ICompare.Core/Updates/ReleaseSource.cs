using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace ICompare.Core.Updates;

/// <summary>Finds and downloads what was published on GitHub.</summary>
/// <param name="client">Tests replace the connection.</param>
public sealed class ReleaseSource(HttpClient client, string repository = ReleaseSource.Repository)
{
    public const string Repository = "inanbd/ICompare";
    public const string InstallerName = "ICompare-setup.exe";
    public const string PortableName = "ICompare-portable.exe";

    private const int BufferSize = 128 * 1024;

    // For an answer, and between two pieces of a download. A whole download may take long.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    public static ReleaseSource Create(Version current)
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };

        // GitHub does not answer programs without a name.
        client.DefaultRequestHeaders.Add("User-Agent", $"ICompare/{current}");
        client.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
        return new ReleaseSource(client);
    }

    /// <summary>Asks for the latest release that is not marked as a trial. Returns null if there is none.</summary>
    /// <exception cref="IOException">There was no useful answer.</exception>
    public async Task<Release?> FindLatestAsync(CancellationToken cancellationToken = default)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        waiting.CancelAfter(Patience);
        try
        {
            using var response = await client.GetAsync($"https://api.github.com/repos/{repository}/releases/latest", waiting.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode) throw new IOException($"GitHub answered with “{(int)response.StatusCode} {response.ReasonPhrase}”. Try again later.");
            using var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync(waiting.Token).ConfigureAwait(false));
            return Read(answer.RootElement);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException or UriFormatException)
        {
            throw new IOException("GitHub could not be reached.", e);
        }
        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException("GitHub did not answer.", e);
        }
    }

    /// <summary>Saves a file and makes sure that it is complete and nobody has changed it.</summary>
    /// <param name="progress">From 0 to 1.</param>
    /// <exception cref="IOException">The file could not be downloaded. Nothing is left of it.</exception>
    public async Task DownloadAsync(ReleaseFile file, string path, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        waiting.CancelAfter(Patience);
        bool isComplete = false;
        try
        {
            using var response = await client.GetAsync(file.Address, HttpCompletionOption.ResponseHeadersRead, waiting.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long done = 0;
            await using (var source = await response.Content.ReadAsStreamAsync(waiting.Token).ConfigureAwait(false))
            await using (var target = File.Create(path))
            {
                byte[] buffer = new byte[BufferSize];
                while (await source.ReadAsync(buffer, waiting.Token).ConfigureAwait(false) is > 0 and int count)
                {
                    done += count;
                    if (done > file.Size) break;
                    hash.AppendData(buffer, 0, count);
                    await target.WriteAsync(buffer.AsMemory(0, count), waiting.Token).ConfigureAwait(false);
                    waiting.CancelAfter(Patience);
                    progress?.Report((double)done / file.Size);
                }
            }

            if (done != file.Size || Convert.ToHexString(hash.GetHashAndReset()) != file.Sha256)
            {
                throw new IOException("The download is not the file that was published, so it was thrown away. Try again.");
            }

            isComplete = true;
        }
        catch (Exception e) when (e is HttpRequestException or HttpIOException)
        {
            throw new IOException("The download failed. Check the connection and try again.", e);
        }
        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException("The download has stopped. Check the connection and try again.", e);
        }
        finally
        {
            if (!isComplete) File.Delete(path);
        }
    }

    /// <summary>Reads what GitHub tells about a release. Returns null if its name is not a version number.</summary>
    private static Release? Read(JsonElement release)
    {
        if (ParseVersion(release.GetProperty("tag_name").GetString()) is not { } version) return null;
        ReleaseFile? installer = null, portable = null;
        foreach (var file in release.GetProperty("assets").EnumerateArray())
        {
            // Without a hash, nobody can tell if a download is all right.
            const string hash = "sha256:";
            if (!file.TryGetProperty("digest", out var digest) || digest.GetString() is not { } text || !text.StartsWith(hash, StringComparison.Ordinal)) continue;
            var address = new Uri(file.GetProperty("browser_download_url").GetString()!);
            if (address.Scheme != Uri.UriSchemeHttps) continue;
            var found = new ReleaseFile(address, file.GetProperty("size").GetInt64(), text[hash.Length..].ToUpperInvariant());
            string? name = file.GetProperty("name").GetString();
            if (name == InstallerName) installer = found;
            else if (name == PortableName) portable = found;
        }

        var page = new Uri(release.GetProperty("html_url").GetString()!);
        if (page.Scheme != Uri.UriSchemeHttps) return null;
        return new Release(version, ToPlainText(release.GetProperty("body").GetString() ?? ""), page, installer, portable);
    }

    /// <summary>Reads "1.2.3" or "v1.2.3". Returns null for anything else.</summary>
    public static Version? ParseVersion(string? text) =>
        Version.TryParse(text?.TrimStart('v', 'V'), out var version) ? new Version(version.Major, version.Minor, Math.Max(0, version.Build)) : null;

    /// <summary>Takes the signs out of a text that are only there to format it on GitHub.</summary>
    private static string ToPlainText(string notes)
    {
        var lines = notes.ReplaceLineEndings("\n").Split('\n')
            .Where(line => !line.Contains("Full Changelog", StringComparison.Ordinal))
            .Select(line => line.TrimEnd().TrimStart('#') is var text && text.Length < line.TrimEnd().Length ? text.TrimStart() : text)
            .Select(line => line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal) ? "• " + line[2..] : line)
            .Select(line => line.Replace("**", "").Replace("`", ""));
        return string.Join('\n', lines).Trim();
    }
}
