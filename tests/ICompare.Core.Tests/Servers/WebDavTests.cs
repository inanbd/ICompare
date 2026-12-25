using System.Net;
using System.Text;
using ICompare.Core.Folders;
using ICompare.Core.Servers;
using Microsoft.AspNetCore.Http;
using Kind = ICompare.Core.Tests.Servers.TestDavServer.Kind;

namespace ICompare.Core.Tests.Servers;

[Collection("Servers")]
public sealed class WebDavTests : IDisposable
{
    private static readonly DateTime Date = new(2021, 3, 4, 5, 6, 7, DateTimeKind.Utc);

    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-dav").FullName;
    private readonly TestUser _user;

    public WebDavTests() => _user = TestServer.UseSettings(_folder);

    public void Dispose()
    {
        ServerPool.SignIn = null;
        Directory.Delete(_folder, true);
    }

    [Fact]
    public void Whoever_needs_no_name_is_not_asked_until_something_changes()
    {
        using var server = new TestDavServer { IsOpenForReading = true };
        server.Files.Write("/a.txt", "text");
        var address = server.Address with { User = "" };
        var connection = ServerPool.Connect(address, true, default);
        Assert.Equal("text", Read(connection, "/a.txt"));
        Assert.Empty(_user.Requests);
        Assert.Contains("wants to know who you are", Assert.ThrowsAny<IOException>(() => connection.DeleteFile("/a.txt", default)).Message);

        // The next time, it is clear that a name is necessary.
        connection = ServerPool.Connect(address, true, default);
        Assert.Equal(("", ServerProtocol.WebDav), (Assert.Single(_user.Requests).Login.User, _user.Requests[0].Protocol));
        connection.DeleteFile("/a.txt", default);
        Assert.Empty(server.Files.Read());
        Assert.Same(connection, ServerPool.Connect(address, true, default));
        Assert.Single(_user.Requests);
    }

    [Fact]
    public void The_files_are_found_where_servers_usually_have_them()
    {
        using var server = new TestDavServer { Home = "/remote.php/webdav/" };
        server.Files.Write("/remote.php/webdav/Photos/a.txt", "text");
        var listing = ServerListing.Read(server.Address.ToString());
        Assert.EndsWith("/remote.php/webdav", listing.Path);
        Assert.Equal(["Photos"], listing.Items.Select(item => item.Name));

        // An address that is only a website.
        ServerPool.Disconnect(server.Address);
        var error = Assert.ThrowsAny<IOException>(() => ServerListing.Read(server.Address + "/blog"));
        Assert.Contains("does not offer WebDAV at this address", error.Message);
        Assert.Contains("does not exist", Assert.ThrowsAny<IOException>(() => ServerListing.Read(server.Address + "/remote.php/webdav/none")).Message);
    }

    [Fact]
    public void Folders_with_another_name_or_a_missing_slash_are_understood()
    {
        using var server = new TestDavServer();
        server.Files.Write("/files/a b/c%.txt", "text");
        server.Intercept = context =>
        {
            string path = context.Request.Path;
            if (context.Request.Method != "PROPFIND" || !path.StartsWith("/files", StringComparison.Ordinal)) return false;
            if (!path.EndsWith('/'))
            {
                context.Response.Headers.Location = $"http://{context.Request.Host}{path}/";
                return TestWebServer.Reply(context, 301);
            }

            // As from a server behind another one, which has other names and full addresses.
            return TestWebServer.Reply(context, 207, """
                <?xml version="1.0"?><multistatus xmlns="DAV:">
                <response><href>http://inside:8080/data/x/one%20%C3%BC/</href><propstat><prop><getlastmodified/><resourcetype><collection/></resourcetype></prop></propstat></response>
                <response><href>http://inside:8080/data/x/</href><propstat><prop><resourcetype><collection/></resourcetype></prop></propstat></response>
                <response><href>http://inside:8080/data/x/two%25.txt</href><propstat><prop><resourcetype/><getcontentlength> 12 </getcontentlength><getlastmodified>Thu, 04 Mar 2021 05:06:07 GMT</getlastmodified></prop></propstat></response>
                </multistatus>
                """);
        };
        var connection = ServerPool.Connect(server.Address, true, default);
        var entries = connection.List("/files", null, default);
        Assert.Equal([("one ü", true, 0), ("two%.txt", false, 12)], entries.Select(entry => (entry.Name, entry.IsFolder, entry.Details.Size)));
        Assert.Equal(Date, entries[1].Details.ModifiedUtc);
        Assert.True(connection.ReadDetails("/files", true, default)!.Value.IsFolder());

        server.Intercept = context =>
        {
            context.Response.Headers.Location = "https://login.example.com/start?next=files";
            return TestWebServer.Reply(context, 302);
        };
        Assert.Contains("sends visitors to another address: https://login.example.com/start", Assert.ThrowsAny<IOException>(() => connection.List("/files", null, default)).Message);
    }

    [Theory]
    [InlineData(403, "does not allow access to '/a.txt'. The server says: Not on Sundays.")]
    [InlineData(409, "The folder for '/a.txt' does not exist")]
    [InlineData(413, "is too large")]
    [InlineData(423, "is locked, because somebody is working with it")]
    [InlineData(507, "There is not enough space")]
    [InlineData(418, "reports an error for '/a.txt' (418)")]
    public void Problems_are_explained(int status, string expected)
    {
        using var server = new TestDavServer();
        var connection = ServerPool.Connect(server.Address, true, default);
        server.Intercept = context => context.Request.Method == "PUT"
            && TestWebServer.Reply(context, status, """<?xml version="1.0"?><d:error xmlns:d="DAV:" xmlns:s="http://sabredav.org/ns"><s:message>Not on Sundays.</s:message></d:error>""");
        var error = Assert.ThrowsAny<Exception>(() => connection.Create("/a.txt", Contents("text"), 4, null, Date, null, default));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public void Answers_that_make_no_sense_are_no_reason_to_crash()
    {
        using var server = new TestDavServer();
        var connection = ServerPool.Connect(server.Address, true, default);
        server.Intercept = context => TestWebServer.Reply(context, 207, "<html><body>Welcome!<br></body>", "text/html");
        Assert.Contains("not complete or not valid", Assert.ThrowsAny<IOException>(() => connection.List("/", null, default)).Message);
        server.Intercept = context => TestWebServer.Reply(context, 207, "<!DOCTYPE a [<!ENTITY b SYSTEM \"file:///etc/passwd\">]><a>&b;</a>");
        Assert.Contains("not complete or not valid", Assert.ThrowsAny<IOException>(() => connection.List("/", null, default)).Message);
        server.Intercept = context => TestWebServer.Reply(context, 207, "<multistatus xmlns=\"DAV:\"/>");
        Assert.Empty(connection.List("/", null, default));
    }

    [Theory]
    [InlineData(nameof(Kind.Simple))]
    [InlineData(nameof(Kind.Windows))]
    [InlineData(nameof(Kind.Cloud))]
    public void Dates_stay_and_nothing_else_is_left_behind(string name)
    {
        var kind = Enum.Parse<Kind>(name);
        using var server = new TestDavServer(kind);
        var connection = ServerPool.Connect(server.Address, true, default);
        for (int i = 0; i < 3; i++) Write(connection, $"/{i}.txt", "text");
        Assert.All(connection.List("/", null, default), entry => Assert.Equal(Date, entry.Details.ModifiedUtc));
        Assert.All(server.Files.Read().Values, file => Assert.Equal(kind != Kind.Simple, file.Modified == Date));
        Assert.DoesNotContain(server.GetNotes(), note => note.Contains("odified", StringComparison.Ordinal));

        // The server that cannot do it is not asked again and again.
        Assert.InRange(server.Requests.Count(request => request.StartsWith("PROPPATCH", StringComparison.Ordinal)), 0, 6);
    }

    [Fact]
    public void A_cloud_never_sees_temporary_files()
    {
        using var server = new TestDavServer(Kind.Cloud);
        server.Files.Write("/shared.txt", "old");
        var connection = ServerPool.Connect(server.Address, true, default);
        string temporary = connection.GetTemporaryPath("/shared.txt");
        long written = 0;
        connection.Create(temporary, Contents("new text"), 8, "/shared.txt", Date, count => written += count, default);
        Assert.Equal((8, 0), (connection.ReadDetails(temporary, true, default)!.Value.Size, written));
        connection.Replace(temporary, "/shared.txt", default);
        Assert.Equal(8, written);
        Write(connection, "/large.bin", new string('x', 3_000_000));
        Assert.Equal(["PUT /shared.txt", "PUT /large.bin"], server.Requests.Where(request => request.StartsWith("PUT", StringComparison.Ordinal)));
        Assert.DoesNotContain(server.Requests, request => request.StartsWith("MOVE", StringComparison.Ordinal) || request.Contains("tmp", StringComparison.Ordinal));
        Assert.Equal(("new text", Date), server.Files.Read()["shared.txt"]);

        // Something that was not there before is not overwritten.
        temporary = connection.GetTemporaryPath("/other.txt");
        connection.Create(temporary, Contents("mine"), 4, null, Date, null, default);
        server.Intercept = context =>
        {
            if (context.Request.Method == "PUT") server.Files.Write("/other.txt", "yours");
            return false;
        };
        Assert.Contains("another item with the name", Assert.ThrowsAny<IOException>(() => connection.Move(temporary, "/other.txt", default)).Message);
        Assert.Equal("yours", server.Files.Read()["other.txt"].Text);
    }

    [Fact]
    public void Lost_answers_do_no_harm()
    {
        using var server = new TestDavServer(Kind.Windows);
        var connection = ServerPool.Connect(server.Address, true, default);
        Write(connection, "/first.txt", "first");

        // The server does what it should, but the connection breaks before it can say so.
        var lost = new HashSet<string>();
        server.Intercept = context =>
        {
            if (context.Request.Method is "PROPFIND" or "GET" || !lost.Add(context.Request.Method)) return false;
            context.Request.Headers["Test"] = "lost";
            return false;
        };
        server.Finished = context =>
        {
            if (context.Request.Headers.ContainsKey("Test")) context.Abort();
        };
        connection.CreateFolder("/folder", default);
        Write(connection, "/folder/second.txt", "second");
        connection.DeleteFile("/first.txt", default);
        Assert.Equal(["DELETE", "MKCOL", "MOVE", "PROPPATCH", "PUT"], lost.Order());
        Assert.Equal(["folder/", "folder/second.txt"], server.Files.Read().Keys);
        Assert.Equal("second", Read(connection, "/folder/second.txt"));
        Assert.Equal(Date, connection.ReadDetails("/folder/second.txt", true, default)!.Value.ModifiedUtc);
    }

    [Fact]
    public void Dead_connections_are_not_tried_one_after_the_other()
    {
        using var server = new TestDavServer();
        var connection = ServerPool.Connect(server.Address, true, default);
        for (int i = 0; i < 8; i++) Write(connection, $"/{i}.txt", "text");

        // Eight connections at the same time, which stay open afterwards.
        var open = new HashSet<string>();
        using var all = new CountdownEvent(8);
        server.Intercept = context =>
        {
            lock (open)
            {
                if (!open.Add(context.Connection.Id) || all.IsSet) return false;
                all.Signal();
            }

            all.Wait(TimeSpan.FromSeconds(10));
            return false;
        };
        WorkQueue.ForEach(Enumerable.Range(0, 8), 8, i => Read(connection, $"/{i}.txt"), default);
        Assert.True(open.Count >= 8);

        server.Intercept = context =>
        {
            lock (open)
            {
                if (!open.Contains(context.Connection.Id)) return false;
            }

            context.Abort();
            return true;
        };
        Assert.Equal("text", Read(connection, "/0.txt"));
    }

    [Fact]
    public void Works_with_a_server_that_hangs_up_after_every_answer()
    {
        using var server = new TestDavServer();
        var connection = ServerPool.Connect(server.Address, true, default);
        for (int i = 0; i < 60; i++) server.Files.Write($"/{i}.txt", "text");

        // It does not tell this before, so the next request comes too late. With many threads, that can happen to one of them every time.
        var used = new HashSet<string>();
        server.Intercept = context =>
        {
            lock (used)
            {
                if (used.Add(context.Connection.Id)) return false;
            }

            context.Abort();
            return true;
        };
        WorkQueue.ForEach(Enumerable.Range(0, 60), 12, i => connection.DeleteFile($"/{i}.txt", default), default);
        Assert.Empty(server.Files.Read());
    }

    [Fact]
    public void A_busy_server_gets_some_time()
    {
        using var server = new TestDavServer();
        server.Files.Write("/a.txt", "text");
        var connection = ServerPool.Connect(server.Address, true, default);
        int count = 0;
        server.Intercept = context =>
        {
            if (++count > 2) return false;
            context.Response.Headers.RetryAfter = "0";
            return TestWebServer.Reply(context, count == 1 ? 503 : 429);
        };
        Assert.Equal("text", Read(connection, "/a.txt"));
        Assert.Equal(3, count);
    }

    [Fact]
    public void Contents_that_end_too_early_are_noticed()
    {
        using var server = new TestDavServer();
        var connection = ServerPool.Connect(server.Address, true, default);
        Assert.Contains("has changed while it was being copied", Assert.ThrowsAny<IOException>(() => connection.Create("/a.txt", Contents("text"), 5, null, Date, null, default)).Message);
        Assert.Contains("has changed while it was being copied", Assert.ThrowsAny<IOException>(() => connection.Create("/a.txt", Contents("text"), 3, null, Date, null, default)).Message);

        server.Intercept = context =>
        {
            if (context.Request.Method != "GET") return false;
            context.Response.ContentLength = 5_000_000;
            context.Response.Body.Write(new byte[100_000]);
            context.Response.Body.Flush();
            context.Abort();
            return true;
        };
        Assert.Contains("was lost while '/a.txt' was being read", Assert.ThrowsAny<IOException>(() =>
        {
            using var stream = connection.OpenRead("/a.txt", default);
            stream.CopyTo(Stream.Null);
        }).Message);
    }

    [Fact]
    public void A_server_that_is_gone_is_not_waited_for_again_and_again()
    {
        ServerAddress address;
        using (var server = new TestDavServer()) address = server.Address;
        address = address with { User = "" };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 3; i++) Assert.Contains("There is no connection to 127.0.0.1", Assert.ThrowsAny<IOException>(() => ServerPool.Connect(address, true, default)).Message);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 10);
        Assert.Empty(_user.Requests);
    }

    [Fact]
    public void Digest_is_used_if_the_password_would_be_readable_otherwise()
    {
        using var server = new TestDavServer { UsesDigest = true };
        var connection = ServerPool.Connect(server.Address, true, default);
        Write(connection, "/a.txt", "text");
        Assert.Equal("text", Read(connection, "/a.txt"));

        // Contents that come from a server can be read only once, but have to be sent twice.
        var once = new OnceStream(Encoding.UTF8.GetBytes(new string('y', 2_000_000)));
        connection.Create("/b.txt", once, once.Length, null, Date, null, default);
        Assert.Equal(2_000_000, connection.ReadDetails("/b.txt", true, default)!.Value.Size);
    }

    [Fact]
    public async Task Folders_and_files_can_be_opened_like_any_other()
    {
        using var server = new TestDavServer();
        server.Files.Write("/one/same.txt", "same");
        server.Files.Write("/one/a.txt", "left", 1);
        server.Files.Write("/two/same.txt", "same");
        server.Files.Write("/two/a.txt", "right!", 2);
        var session = await FolderCompareSession.OpenAsync(server.Address + "/one", server.Address + "/two", new FolderCompareOptions { Mode = FolderCompareMode.Contents });
        await session.CompareContentsAsync();
        Assert.Equal("? a.txt\n= same.txt", string.Join('\n', session.Root.Children.Select(item => $"{(item.Status == ItemStatus.Same ? "=" : "?")} {item.Name}")));
        Assert.Single(_user.Requests);
    }

    private static MemoryStream Contents(string text) => new(Encoding.UTF8.GetBytes(text));

    private static void Write(ServerConnection connection, string path, string text)
    {
        string temporary = connection.GetTemporaryPath(path);
        connection.Create(temporary, Contents(text), Encoding.UTF8.GetByteCount(text), null, Date, null, default);
        connection.Move(temporary, path, default);
    }

    private static string Read(ServerConnection connection, string path)
    {
        using var reader = new StreamReader(connection.OpenRead(path, default));
        return reader.ReadToEnd();
    }

    private sealed class OnceStream(byte[] contents) : MemoryStream(contents)
    {
        public override bool CanSeek => false;
    }
}
