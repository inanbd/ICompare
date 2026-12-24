using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ICompare.Core.Updates;

namespace ICompare.Core.Tests.Updates;

/// <summary>Answers like GitHub does.</summary>
internal sealed class FakeGitHub : HttpMessageHandler
{
    public FakeGitHub() => Source = new ReleaseSource(new HttpClient(this));

    public ReleaseSource Source { get; }

    public List<string> Requests { get; } = [];

    /// <summary>What GitHub says about the latest release, or null if there is none.</summary>
    public string? Answer { get; set; }

    public HttpStatusCode? Status { get; set; }

    /// <summary>What can be downloaded, by its address.</summary>
    public Dictionary<string, string> Files { get; } = [];

    public void Publish(string tag, string? notes, string? installer = null, string? portable = null)
    {
        var assets = new List<object>();
        Add("notes.txt", "Something else");
        if (installer is not null) Add(ReleaseSource.InstallerName, installer);
        if (portable is not null) Add(ReleaseSource.PortableName, portable);
        Answer = JsonSerializer.Serialize(new { tag_name = tag, html_url = $"https://github.com/{ReleaseSource.Repository}/releases/tag/{tag}", body = notes, assets });

        void Add(string name, string contents)
        {
            string address = $"https://github.com/{ReleaseSource.Repository}/releases/download/{tag}/{name}";
            byte[] bytes = Encoding.UTF8.GetBytes(contents);
            Files[address] = contents;
            assets.Add(new { name, size = bytes.Length, browser_download_url = address, digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes)) });
        }
    }

    /// <summary>Lets a download wait until a test has seen it.</summary>
    public Task Pause { get; set; } = Task.CompletedTask;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string address = request.RequestUri!.ToString();
        Requests.Add(address);
        string? contents = address.StartsWith("https://api.github.com/", StringComparison.Ordinal) ? Answer : Files.GetValueOrDefault(address);
        var status = Status ?? (contents is null ? HttpStatusCode.NotFound : HttpStatusCode.OK);
        await Pause.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new HttpResponseMessage(status) { Content = new StringContent(contents ?? "") };
    }
}
