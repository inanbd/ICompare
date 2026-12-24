using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ICompare.Core.Settings;
using ICompare.Core.Updates;

namespace ICompare.Core.Tests.Updates;

public sealed class UpdateTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("icompare").FullName;
    private readonly FakeGitHub _gitHub = new();
    private readonly FakeClock _clock = new();
    private readonly SettingsFile _settings;

    public UpdateTests() => _settings = new SettingsFile(Path.Combine(_folder, "settings", "settings.json"));

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private UpdateCheck CreateCheck(string version = "1.0.0") => new(_gitHub.Source, new Version(version), _settings, _clock);

    [Fact]
    public async Task FindsTheLatestRelease()
    {
        Assert.Null(await _gitHub.Source.FindLatestAsync());
        _gitHub.Publish("v1.2.3", "## What is new\r\n\r\n- **Fast** folders\r\n* `Hex`\r\n\r\n**Full Changelog**: https://github.com/x", "setup", "portable");
        var release = (await _gitHub.Source.FindLatestAsync())!;
        Assert.Equal((new Version(1, 2, 3), "What is new\n\n• Fast folders\n• Hex"), (release.Version, release.Notes));
        Assert.Equal((5, 8), (release.Installer!.Size, release.Portable!.Size));
        Assert.Equal("https://github.com/inanbd/ICompare/releases/tag/v1.2.3", release.Page.ToString());
        Assert.Equal("https://api.github.com/repos/inanbd/ICompare/releases/latest", _gitHub.Requests[^1]);

        // While the files are still being built, there is nothing to download.
        _gitHub.Publish("2.0", null);
        release = (await _gitHub.Source.FindLatestAsync())!;
        Assert.Equal((new Version(2, 0, 0), "", null, null), (release.Version, release.Notes, release.Installer, release.Portable));
        _gitHub.Publish("nightly", null, "setup", "portable");
        Assert.Null(await _gitHub.Source.FindLatestAsync());
    }

    [Theory]
    [InlineData("<html>")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("""{"tag_name":"1.0","assets":[],"html_url":"x","body":""}""")]
    public async Task ReportsAnswersThatMakeNoSense(string answer)
    {
        _gitHub.Answer = answer;
        await Assert.ThrowsAsync<IOException>(() => _gitHub.Source.FindLatestAsync());
        _gitHub.Status = HttpStatusCode.Forbidden;
        Assert.Contains("403", (await Assert.ThrowsAsync<IOException>(() => _gitHub.Source.FindLatestAsync())).Message);
    }

    [Fact]
    public async Task AsksOnceADay()
    {
        _gitHub.Publish("1.1.0", "New", "setup", "portable");
        Assert.Equal(new Version(1, 1, 0), (await CreateCheck().FindAsync())!.Version);
        Assert.Single(_gitHub.Requests);

        // It is offered again after a restart, without asking again.
        _clock.Now += TimeSpan.FromHours(23);
        var release = (await CreateCheck().FindAsync())!;
        Assert.Equal(("New", 5), (release.Notes, release.Installer!.Size));
        Assert.Single(_gitHub.Requests);

        // The user is left alone until the next day.
        var check = CreateCheck();
        check.Postpone();
        Assert.Null(await CreateCheck().FindAsync());
        _clock.Now += TimeSpan.FromHours(1);
        Assert.NotNull(await check.FindAsync());
        Assert.Equal(2, _gitHub.Requests.Count);

        // After the update, the remembered release is not a newer one any more.
        Assert.Null(await CreateCheck("1.1.0").FindAsync());
        Assert.Null(await CreateCheck("1.2.0").FindAsync());
        Assert.Equal(2, _gitHub.Requests.Count);

        // A clock that was wrong does not stop it for years.
        _clock.Now -= TimeSpan.FromDays(400);
        Assert.NotNull(await check.FindAsync());
        Assert.Equal(3, _gitHub.Requests.Count);
        Assert.Equal(_clock.Now.UtcDateTime, check.LastTimeUtc);
    }

    [Fact]
    public async Task TriesAgainAfterAFailure()
    {
        _gitHub.Status = HttpStatusCode.ServiceUnavailable;
        var check = CreateCheck();
        await Assert.ThrowsAsync<IOException>(() => check.FindAsync());
        Assert.Null(check.LastTimeUtc);
        _gitHub.Status = null;
        _gitHub.Publish("1.1.0", "", "setup", "portable");
        Assert.NotNull(await check.FindAsync());
    }

    [Fact]
    public async Task AsksOnlyIfTheUserWantsIt()
    {
        _gitHub.Publish("1.1.0", "", "setup", "portable");
        var check = CreateCheck();
        Assert.True(check.IsEnabled);
        check.SetEnabled(false);
        Assert.Null(await CreateCheck().FindAsync());

        // Programs that nobody has published are only replaced if the user says so.
        check.SetEnabled(true);
        Assert.Null(await CreateCheck("0.0.0").FindAsync());
        Assert.Empty(_gitHub.Requests);
        Assert.NotNull(await CreateCheck("0.0.0").AskAsync());
    }

    [Fact]
    public async Task DownloadsOnlyWhatWasPublished()
    {
        string path = Path.Combine(_folder, "setup.exe");
        _gitHub.Publish("1.1.0", "", new string('x', 1_000_000), "portable");
        var file = (await _gitHub.Source.FindLatestAsync())!.Installer!;
        var reports = new List<double>();
        await _gitHub.Source.DownloadAsync(file, path, new SynchronousProgress(reports.Add));
        Assert.Equal((1_000_000, 1.0), (new FileInfo(path).Length, reports[^1]));
        Assert.Equal(reports.Order(), reports);

        foreach (string other in new[] { new string('x', 999_999), new string('x', 1_000_001), new string('y', 1_000_000), "" })
        {
            _gitHub.Files[file.Address.ToString()] = other;
            Assert.Contains("not the file that was published", (await Assert.ThrowsAsync<IOException>(() => _gitHub.Source.DownloadAsync(file, path))).Message);
            Assert.False(File.Exists(path));
        }

        _gitHub.Files.Clear();
        await Assert.ThrowsAsync<IOException>(() => _gitHub.Source.DownloadAsync(file, path));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _gitHub.Source.DownloadAsync(file, path, null, cancelled.Token));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task IgnoresFilesThatCannotBeChecked()
    {
        _gitHub.Publish("1.1.0", "", "setup", "portable");
        _gitHub.Answer = _gitHub.Answer!.Replace("sha256:", "md5:");
        var release = (await _gitHub.Source.FindLatestAsync())!;
        Assert.Equal((null, null), (release.Installer, release.Portable));
        _gitHub.Publish("1.1.0", "", "setup", "portable");
        _gitHub.Answer = _gitHub.Answer!.Replace("https://github.com/inanbd/ICompare/releases/download", "http://github.com/inanbd/ICompare/releases/download");
        Assert.Null((await _gitHub.Source.FindLatestAsync())!.Installer);
    }

    [Fact]
    public void ReplacesAProgram()
    {
        string program = Path.Combine(_folder, "ICompare.exe"), mine = program + ".old";
        File.WriteAllText(program, "1");
        File.WriteAllText(mine, "my own file");
        string replacement = ProgramFile.CreateReplacement(program);
        Assert.Equal(_folder, Path.GetDirectoryName(replacement));
        File.WriteAllText(replacement, "2");
        ProgramFile.Replace(program, replacement);
        Assert.Equal("2", File.ReadAllText(program));
        Assert.Equal(3, Directory.GetFiles(_folder).Length);

        Assert.Throws<FileNotFoundException>(() => ProgramFile.Replace(program, replacement));
        Assert.Equal("2", File.ReadAllText(program));
        Assert.True(ProgramFile.CleanUp(program));
        Assert.Equal([program, mine], Directory.GetFiles(_folder).Order());
    }

    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class SynchronousProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}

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

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string address = request.RequestUri!.ToString();
        Requests.Add(address);
        string? contents = address.StartsWith("https://api.github.com/", StringComparison.Ordinal) ? Answer : Files.GetValueOrDefault(address);
        var status = Status ?? (contents is null ? HttpStatusCode.NotFound : HttpStatusCode.OK);
        return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(contents ?? "") });
    }
}
