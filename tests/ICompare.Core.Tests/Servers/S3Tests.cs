using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using ICompare.Core.Folders;
using ICompare.Core.Servers;
using Microsoft.AspNetCore.Http;

namespace ICompare.Core.Tests.Servers;

[Collection("Servers")]
public sealed class S3Tests : IDisposable
{
    private static readonly DateTime Date = new(2021, 3, 4, 5, 6, 7, DateTimeKind.Utc);

    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-s3").FullName;
    private readonly TestUser _user;

    public S3Tests() => _user = TestServer.UseSettings(_folder);

    public void Dispose()
    {
        ServerPool.SignIn = null;
        Directory.Delete(_folder, true);
    }

    /// <summary>The examples that Amazon has published, with a key that belongs to nobody.</summary>
    [Theory]
    [InlineData("/?lifecycle=", "fea454ca298b7da1c68078a5d1bdbfbbe0d65c699e0f91ac7a200a0136783543")]
    [InlineData("/?max-keys=2&prefix=J", "34b48302e7b5fa45bde8084f4b7868a86f0a534bc59db6670ed5711ef69dc6f7")]
    public void Signatures_are_like_those_in_the_documentation(string request, string signature)
    {
        var message = new HttpRequestMessage(HttpMethod.Get, "https://examplebucket.s3.amazonaws.com" + request);
        new S3Signer("AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY").Sign(message, "us-east-1", S3Signer.Empty, new DateTime(2013, 5, 24, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal("AWS4-HMAC-SHA256 Credential=AKIAIOSFODNN7EXAMPLE/20130524/us-east-1/s3/aws4_request, SignedHeaders=host;x-amz-content-sha256;x-amz-date, Signature=" + signature,
            message.Headers.Authorization!.ToString());
    }

    [Fact]
    public void Buckets_are_the_folders_at_the_top()
    {
        using var server = new TestStorage();
        server.Buckets.Add("second");
        server.Files["files/a/b.txt"] = Store("text");
        var listing = ServerListing.Read(server.Address.ToString());
        Assert.Equal([("files", true), ("second", true)], listing.Items.Select(item => (item.Name, item.IsFolder)));
        Assert.Equal(["a"], ServerListing.Read(server.Address + "/files").Items.Select(item => item.Name));
        Assert.Contains("does not exist", Assert.ThrowsAny<IOException>(() => ServerListing.Read(server.Address + "/none")).Message);

        var connection = ServerPool.Connect(server.Address, true, default);
        Assert.True(connection.ReadDetails("/files", true, default)!.Value.IsFolder());
        Assert.Null(connection.ReadDetails("/none", true, default));
        Assert.Contains("Buckets cannot be created here", Assert.ThrowsAny<IOException>(() => connection.CreateFolder("/third", default)).Message);
        Assert.Contains("Buckets cannot be deleted here", Assert.ThrowsAny<IOException>(() => connection.DeleteFolder("/second", default)).Message);
        Assert.Contains("have to be in a bucket", Assert.ThrowsAny<IOException>(() => Write(connection, "/file", "text")).Message);
    }

    [Fact]
    public void The_region_is_found()
    {
        using var server = new TestStorage { Region = "eu-central-7" };
        server.Files["files/a.txt"] = Store("text");
        var connection = ServerPool.Connect(new ServerPath(server.Address, "/files"), true, default);
        Assert.Equal("text", Read(connection, "/files/a.txt"));
        Assert.Single(_user.Requests);
        int count = server.Requests.Count;
        Assert.Single(connection.List("/files", null, default));
        Assert.Equal(count + 1, server.Requests.Count); // It is not looked for again.
    }

    [Fact]
    public void Keys_with_problems_are_explained()
    {
        using var server = new TestStorage();
        ServerLogin[] logins = [new("unknown", "x"), new(TestServer.User, "wrong"), new(TestServer.User, TestServer.Password)];
        _user.Login = request => logins[_user.Requests.Count - 1];
        server.Intercept = context => context.Request.Headers.Authorization.ToString().Contains("=me/", StringComparison.Ordinal) && context.Request.Path == "/" && TestStorage.Fail(context, 403, "AccessDenied");
        Assert.Throws<IndexOutOfRangeException>(() => ServerPool.Connect(server.Address with { User = "" }, true, default));
        Assert.Contains("does not know this access key", _user.Requests[1].Problem);
        Assert.Contains("Add the name of a bucket to the address, for example s3+http://127.0.0.1", _user.Requests[3].Problem);
        _user.Requests.Clear();
        server.Intercept = null;
        ServerPool.Connect(new ServerPath(server.Address with { User = "" }, "/files"), true, default);
        Assert.Equal(["does not know this access key", "The secret key does not belong"], [.. _user.Requests.Skip(1).Select(request => request.Problem!.Contains("know", StringComparison.Ordinal) ? request.Problem[(request.Problem.IndexOf(' ') + 1)..].TrimEnd('.') : request.Problem[..30])]);
    }

    [Fact]
    public void Public_storage_needs_no_key()
    {
        using var server = new TestStorage { IsPublic = true };
        server.Files["files/a.txt"] = Store("text");
        _user.Login = _ => new ServerLogin("", "");
        var path = new ServerPath(server.Address with { User = "" }, "/files");
        Assert.Equal("text", Read(ServerPool.Connect(path, true, default), "/files/a.txt"));
        Assert.Single(_user.Requests);

        // Next time there is nothing to ask.
        ServerPool.Disconnect(path.Server);
        Assert.Single(ServerPool.Connect(path, true, default).List("/files", null, default));
        Assert.Single(_user.Requests);
    }

    [Fact]
    public void Long_lists_come_in_parts()
    {
        using var server = new TestStorage { PageSize = 7 };
        for (int i = 0; i < 40; i++) server.Files[$"files/a b/{i:00}+%/{i}.txt"] = server.Files[$"files/a b/{i:00}.txt"] = Store("text");
        var connection = ServerPool.Connect(server.Address, true, default);
        var entries = connection.List("/files/a b", null, default);
        Assert.Equal(Enumerable.Range(0, 40).SelectMany(i => new[] { $"{i:00}+%", $"{i:00}.txt" }).Order(StringComparer.Ordinal), entries.Select(entry => entry.Name).Order(StringComparer.Ordinal));
        Assert.Equal(40, entries.Count(entry => entry.IsFolder));
    }

    [Fact]
    public void Folders_stay_when_their_last_file_is_gone()
    {
        using var server = new TestStorage();
        server.Files["files/folder/sub/a.txt"] = Store("text");
        var connection = ServerPool.Connect(server.Address, true, default);
        connection.DeleteFile("/files/folder/sub/a.txt", default);
        Assert.Equal(["files/folder/sub/"], server.Files.Keys);
        Assert.Empty(connection.List("/files/folder/sub", null, default));
        connection.DeleteFolder("/files/folder/sub", default);
        Assert.Equal(["files/folder/"], server.Files.Keys);
        connection.DeleteFolder("/files/folder", default);
        Assert.Empty(server.Files);
    }

    [Fact]
    public void Replaced_files_keep_what_the_storage_knows_about_them()
    {
        using var server = new TestStorage();
        server.Files["files/page"] = Store("old") with { Headers = new() { ["Content-Type"] = "text/html; charset=utf-8", ["Cache-Control"] = "max-age=60", ["x-amz-storage-class"] = "STANDARD_IA", ["x-amz-meta-owner"] = "somebody" } };
        server.PublicFiles.Add("files/page");
        var connection = ServerPool.Connect(server.Address, true, default);
        foreach (int size in new[] { 10, 20_000_000 })
        {
            string temporary = connection.GetTemporaryPath("/files/page");
            connection.Create(temporary, new MemoryStream(new byte[size]), size, "/files/page", Date.AddTicks(1230000), null, default);
            Assert.NotEqual(size, server.Files["files/page"].Contents.Length);
            connection.Replace(temporary, "/files/page", default);
            var file = server.Files["files/page"];
            Assert.Equal((size, "text/html; charset=utf-8", "max-age=60", "STANDARD_IA", "somebody"),
                (file.Contents.Length, file.Headers["Content-Type"], file.Headers["Cache-Control"], file.Headers["x-amz-storage-class"], file.Headers["x-amz-meta-owner"]));
            Assert.Equal("1614834367.123", file.Headers["x-amz-meta-mtime"]);
            Assert.Contains("files/page", server.PublicFiles);
        }

        Write(connection, "/files/new.css", "a {}");
        Assert.Equal("text/css", server.Files["files/new.css"].Headers["Content-Type"]);
        Assert.DoesNotContain("files/new.css", server.PublicFiles);
        Assert.Equal(["files/new.css", "files/page"], server.Files.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Large_files_come_in_parts_and_leave_nothing_behind()
    {
        using var server = new TestStorage();
        byte[] contents = RandomNumberGenerator.GetBytes(20_000_000);
        long written = 0;
        var connection = ServerPool.Connect(server.Address, true, default);
        string temporary = connection.GetTemporaryPath("/files/large");
        connection.Create(temporary, new MemoryStream(contents), contents.Length, null, Date, count => written += count, default);
        Assert.Equal((contents.Length, 3), (written, Assert.Single(server.Uploads).Value.Count));
        connection.DeleteFile(temporary, default);
        Assert.Empty(server.Uploads);
        Assert.Empty(server.Files);

        connection.Create(temporary = connection.GetTemporaryPath("/files/large"), new MemoryStream(contents), contents.Length, null, Date, null, default);
        connection.Move(temporary, "/files/large", default);
        Assert.Equal(contents, server.Files["files/large"].Contents);
        Assert.Equal(Date, connection.ReadDetails("/files/large", true, default)!.Value.ModifiedUtc);

        // A file that gets shorter in the meantime.
        temporary = connection.GetTemporaryPath("/files/large");
        Assert.ThrowsAny<IOException>(() => connection.Create(temporary, new MemoryStream(contents), contents.Length + 1, "/files/large", Date, null, default));
        connection.TryDeleteFile(temporary);
        Assert.Empty(server.Uploads);
        Assert.Equal(["files/large"], server.Files.Keys);
    }

    [Fact]
    public void Renaming_copies_also_the_largest_files()
    {
        using var server = new TestStorage();
        byte[] contents = RandomNumberGenerator.GetBytes(1_000_001);
        server.Files["files/old/large"] = Store("") with { Contents = contents, Headers = new() { ["Content-Type"] = "video/mp4" } };
        server.Files["files/old/a b/ü+.txt"] = Store("text");
        server.Files["files/older"] = Store("stays");
        var dates = ServerPool.Book.GetDates(server.Address);
        using var connection = new S3Connection(server.Address, new ServerLogin(TestServer.User, TestServer.Password), new CertificateCheck(server.Address, ServerPool.Book.KnownCertificates, null), dates) { MaxCopy = 500_000 };
        connection.SetModified("/files/old/a b/ü+.txt", Date, default);
        connection.Move("/files/old", "/files/new", default);
        Assert.Equal(["files/new/a b/ü+.txt", "files/new/large", "files/older"], server.Files.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(contents, server.Files["files/new/large"].Contents);
        Assert.Equal("video/mp4", server.Files["files/new/large"].Headers["Content-Type"]);
        Assert.Equal(Date, connection.ReadDetails("/files/new/a b/ü+.txt", true, default)!.Value.ModifiedUtc);
        Assert.Empty(server.Uploads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Files_of_others_are_not_overwritten(bool knowsConditions)
    {
        using var server = new TestStorage { KnowsConditions = knowsConditions };
        var connection = ServerPool.Connect(server.Address, true, default);
        Write(connection, "/files/a.txt", "mine");
        Assert.Contains("another item with the name", Assert.ThrowsAny<IOException>(() => Write(connection, "/files/a.txt", "again")).Message);
        Write(connection, "/files/large", new string('x', 9_000_000));
        Assert.Equal(["files/a.txt", "files/large"], server.Files.Keys.Order(StringComparer.Ordinal));
        if (!knowsConditions) return;

        // Somebody else is faster, in the moment between the look and the upload.
        foreach (int size in new[] { 4, 9_000_000 })
        {
            string temporary = connection.GetTemporaryPath("/files/b.txt");
            connection.Create(temporary, new MemoryStream(new byte[size]), size, null, Date, null, default);
            server.Intercept = context =>
            {
                if (context.Request.Headers.IfNoneMatch == "*") server.Files["files/b.txt"] = Store("yours");
                return false;
            };
            Assert.Contains("another item with the name", Assert.ThrowsAny<IOException>(() => connection.Move(temporary, "/files/b.txt", default)).Message);
            connection.TryDeleteFile(temporary);
            Assert.Equal("yours", Encoding.UTF8.GetString(server.Files["files/b.txt"].Contents));
            server.Files.TryRemove("files/b.txt", out _);
        }

        Assert.Empty(server.Uploads);
    }

    [Fact]
    public void Lost_answers_and_errors_of_the_storage_do_no_harm()
    {
        using var server = new TestStorage();
        var connection = ServerPool.Connect(server.Address, true, default);
        var seen = new ConcurrentDictionary<string, bool>();
        server.Intercept = context =>
        {
            string what = context.Request.Method + (context.Request.Query.ContainsKey("uploadId") ? " part" : "");
            if (seen.TryAdd("error " + what, true)) return TestStorage.Fail(context, 500, "InternalError");
            if (context.Request.Method != "GET" && seen.TryAdd("lost " + what, true)) context.Request.Headers["Test"] = "lost";
            return false;
        };
        server.Finished = context =>
        {
            if (context.Request.Headers.ContainsKey("Test")) context.Abort();
        };
        Write(connection, "/files/a.txt", "text");
        Write(connection, "/files/large", new string('x', 9_000_000));
        connection.CreateFolder("/files/folder", default);
        connection.DeleteFile("/files/a.txt", default);
        Assert.Equal(["files/folder/", "files/large"], server.Files.Keys.Where(name => !name.StartsWith("upload", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.Contains("lost POST part", seen.Keys);
        Assert.Equal(9_000_000, connection.ReadDetails("/files/large", true, default)!.Value.Size);
    }

    [Fact]
    public void A_wrong_clock_is_no_problem()
    {
        using var server = new TestStorage();
        server.Files["files/a.txt"] = Store("text");
        server.Intercept = context =>
        {
            var date = DateTime.ParseExact(context.Request.Headers["x-amz-date"].ToString(), "yyyyMMdd'T'HHmmss'Z'", null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
            var now = DateTime.UtcNow.AddHours(5);
            if (Math.Abs((now - date).TotalMinutes) < 15) return false;
            context.Response.Headers.Date = now.ToString("R");
            return TestStorage.Fail(context, 403, "RequestTimeTooSkewed");
        };
        Assert.Equal("text", Read(ServerPool.Connect(server.Address, true, default), "/files/a.txt"));
    }

    [Fact]
    public void Files_in_an_archive_are_explained()
    {
        using var server = new TestStorage();
        server.Files["files/a.txt"] = Store("text");
        var connection = ServerPool.Connect(server.Address, true, default);
        server.Intercept = context => context.Request.Path == "/files/a.txt" && TestStorage.Fail(context, 403, "InvalidObjectState");
        Assert.Contains("has to be restored there first", Assert.ThrowsAny<IOException>(() => connection.OpenRead("/files/a.txt", default)).Message);
    }

    private static TestStorage.StoredFile Store(string text) => new(Encoding.UTF8.GetBytes(text), DateTime.UtcNow, []);

    private static void Write(ServerConnection connection, string path, string text)
    {
        string temporary = connection.GetTemporaryPath(path);
        connection.Create(temporary, new MemoryStream(Encoding.UTF8.GetBytes(text)), Encoding.UTF8.GetByteCount(text), null, Date, null, default);
        connection.Move(temporary, path, default);
    }

    private static string Read(ServerConnection connection, string path)
    {
        using var reader = new StreamReader(connection.OpenRead(path, default));
        return reader.ReadToEnd();
    }
}
