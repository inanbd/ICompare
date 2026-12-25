using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ICompare.Core.Folders;
using ICompare.Core.Servers;
using Kind = ICompare.Core.Tests.Servers.TestFtpServer.Kind;

namespace ICompare.Core.Tests.Servers;

[Collection("Servers")]
public sealed class FtpTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-ftp").FullName;
    private readonly TestUser _user;

    public FtpTests() => _user = TestServer.UseSettings(_folder);

    public void Dispose()
    {
        ServerPool.SignIn = null;
        Directory.Delete(_folder, true);
    }

    [Theory]
    [InlineData("-rw-r--r--    1 1000     users        1234 Mar  5  2021 a b.txt", "a b.txt", 1234, "2021-03-05 00:00", 0x1A4)]
    [InlineData("-rw-r--r--    1 1000     users        1234 Mar  5 13:14 a.txt", "a.txt", 1234, "2024-03-05 13:14", 0x1A4)]
    [InlineData("-rw-r--r--    1 1000     users        1234 Dec 31 23:59 last year", "last year", 1234, "2023-12-31 23:59", 0x1A4)]
    [InlineData("-rwsr-sr-t    1 0        0               1 Mar  5  2021 special", "special", 1, "2021-03-05 00:00", 0xFED)]
    [InlineData("-rwSr-Sr-T    1 0        0               1 Mar  5  2021 special", "special", 1, "2021-03-05 00:00", 0xFA4)]
    [InlineData("-rw-rw-rw-   1 owner    group         4294967296 Jan 12 10:30 large.bin", "large.bin", 4294967296, "2024-01-12 10:30", 0x1B6)]
    [InlineData("-rw-r--r--+   1 me       domain users    12 Mar  5  2021  starts with space", " starts with space", 12, "2021-03-05 00:00", 0x1A4)]
    [InlineData("-rw-r--r--   1 me 12 Mar  5  2021 no group", "no group", 12, "2021-03-05 00:00", 0x1A4)]
    [InlineData("03-05-21  01:14PM                 1234 a b.txt", "a b.txt", 1234, "2021-03-05 13:14", null)]
    [InlineData("03-05-2021  12:14AM                 1234 night.txt", "night.txt", 1234, "2021-03-05 00:14", null)]
    [InlineData("2021-03-05  13:14                 1234 iso.txt", "iso.txt", 1234, "2021-03-05 13:14", null)]
    public void Files_in_lists_are_understood(string line, string name, long size, string date, int? mode)
    {
        var item = FtpListing.ParseLine(line, new DateTime(2024, 5, 1, 12, 0, 0, DateTimeKind.Utc));
        Assert.NotNull(item);
        Assert.Equal((name, size, mode, false), (item.Value.Name, item.Value.Details.Size, item.Value.Mode, item.Value.Details.IsFolder()));
        Assert.Equal(DateTime.ParseExact(date, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), item.Value.Details.ModifiedUtc);
        Assert.False(item.Value.HasExactDate);
    }

    [Fact]
    public void Folders_links_and_everything_else_in_lists_are_understood()
    {
        var now = DateTime.UtcNow;
        Assert.True(FtpListing.ParseLine("drwxr-xr-x    2 1000     users        4096 Mar  5  2021 my folder", now)!.Value.Details.IsFolder());
        Assert.True(FtpListing.ParseLine("03-05-21  01:14PM       <DIR>          my folder", now)!.Value.Details.IsFolder());
        var link = FtpListing.ParseLine("lrwxrwxrwx    1 1000     users           4 Mar  5  2021 my link -> ../some where", now)!.Value;
        Assert.Equal(("my link", "../some where", true, false), (link.Name, link.Target, link.Details.IsLink, link.Details.IsFolder()));
        Assert.False(FtpListing.ParseLine("prw-r--r--    1 1000     users           0 Mar  5  2021 pipe", now)!.Value.IsNormal);
        foreach (string line in new[] { "total 12", "", "drwxr-xr-x 2 me me 4096 Jan  1  2024 .", "drwxr-xr-x 2 me me 4096 Jan  1  2024 ..", "What is this?" }) Assert.Null(FtpListing.ParseLine(line, now));

        var facts = FtpListing.ParseFacts("Type=file;Size=12;Modify=20210305131415.123;UNIX.mode=0755; a; b=c.txt")!.Value;
        Assert.Equal(("a; b=c.txt", 12, 0x1ED, true), (facts.Name, facts.Details.Size, facts.Mode, facts.HasExactDate));
        Assert.Equal(new DateTime(2021, 3, 5, 13, 14, 15), facts.Details.ModifiedUtc);
        Assert.Null(FtpListing.ParseFacts("type=cdir;modify=20210305131415; /home"));
        Assert.Null(FtpListing.ParseFacts("nothing"));
    }

    [Fact]
    public void A_server_with_few_connections_gets_no_more_than_that()
    {
        using var server = new TestFtpServer(Kind.Unix) { MaxConnections = 2 };
        for (int i = 0; i < 40; i++) server.Files.Write($"/home/{i}", $"text {i}");
        var connection = ServerPool.Connect(server.Address, true, default);
        WorkQueue.ForEach(Enumerable.Range(0, 40), 16, i => Assert.Equal($"text {i}", Read(connection, $"/home/{i}")), default);
        Assert.Equal(2, server.MostOpen);
        Assert.Single(_user.Requests);
    }

    [Fact]
    public void A_connection_that_was_lost_is_opened_again()
    {
        using var server = new TestFtpServer();
        server.Files.Write("/home/a.txt", "text");
        server.Files.Write("/home/large", new byte[30_000_000]);
        var connection = ServerPool.Connect(server.Address, true, default);
        server.Drop();
        Assert.Equal("text", Read(connection, "/home/a.txt"));
        Assert.Equal(2, server.SignIns);
        Assert.Single(_user.Requests);

        // Whoever is in the middle of a file has to know that something is missing.
        using (var stream = connection.OpenRead("/home/large", default))
        {
            byte[] buffer = new byte[2_000_000];
            stream.ReadExactly(buffer);
            server.Drop();
            Assert.Contains("was lost while '/home/large' was being read", Assert.ThrowsAny<IOException>(() => stream.CopyTo(Stream.Null)).Message);
        }

        // A change is not repeated, because it may have happened already.
        server.Intercept = command =>
        {
            if (command.StartsWith("DELE", StringComparison.Ordinal)) server.Drop();
            return null;
        };
        Assert.Contains("was lost", Assert.ThrowsAny<IOException>(() => connection.DeleteFile("/home/a.txt", default)).Message);
        Assert.Single(server.Commands, command => command.StartsWith("DELE", StringComparison.Ordinal));
        server.Intercept = null;
        Assert.Contains(connection.List("/home", null, default), entry => entry.Name == "large");
    }

    [Fact]
    public void The_user_hears_about_encryption_that_is_missing()
    {
        using var server = new TestFtpServer();
        var address = server.Address;
        var error = Assert.ThrowsAny<IOException>(() => ServerPool.Connect(address with { Protocol = ServerProtocol.Ftps }, true, default));
        Assert.Contains("does not offer encryption", error.Message);
        Assert.DoesNotContain(server.Commands, command => command.StartsWith("PASS", StringComparison.Ordinal));

        server.Certificate = TestCertificate.Create("localhost");
        server.NeedsTls = true;
        Assert.Contains("ftps://", Assert.ThrowsAny<IOException>(() => ServerPool.Connect(address, true, default)).Message);
        Assert.Empty(_user.Identities);
    }

    [Fact]
    public void A_certificate_is_shown_once_and_again_when_it_changes()
    {
        using var server = new TestFtpServer { Certificate = TestCertificate.Create("somebody.example.com") };
        _user.Login = _ => new ServerLogin(TestServer.User, TestServer.Password, IsRemembered: true);
        ServerPool.Connect(server.Address, true, default);
        var identity = Assert.Single(_user.Identities);
        Assert.False(identity.HasChanged);
        Assert.Matches("^([0-9A-F]{2}:){31}[0-9A-F]{2}$", identity.Fingerprint);
        Assert.Contains("somebody.example.com", identity.Certificate);

        ServerPool.Disconnect(server.Address);
        ServerPool.Connect(server.Address, true, default);
        Assert.Single(_user.Identities);

        ServerPool.Disconnect(server.Address);
        server.Certificate = TestCertificate.Create("localhost");
        _user.Trust = _ => false;
        Assert.ThrowsAny<OperationCanceledException>(() => ServerPool.Connect(server.Address, true, default));
        Assert.True(_user.Identities[^1].HasChanged);
        Assert.Contains("the right server", Assert.ThrowsAny<IOException>(() => ServerPool.Connect(server.Address, false, default)).Message);
        Assert.Equal(2, server.SignIns);
    }

    [Fact]
    public void A_server_for_everybody_needs_no_name()
    {
        using var server = new TestFtpServer();
        _user.Login = _ => new ServerLogin("", "");
        var connection = ServerPool.Connect(server.Address with { User = "" }, true, default);
        Assert.Empty(connection.List("/home", null, default));
        Assert.Contains("USER anonymous", server.Commands);
    }

    [Fact]
    public void Dates_that_the_server_cannot_keep_are_known_until_the_file_changes()
    {
        using var server = new TestFtpServer(Kind.Unix);
        var connection = ServerPool.Connect(server.Address, true, default);
        connection.Create("/home/a", new MemoryStream("text"u8.ToArray()), 4, null, TestTree.BaseTime, null, default);
        Assert.Equal(TestTree.BaseTime, connection.ReadDetails("/home/a", true, default)!.Value.ModifiedUtc);
        Assert.InRange(DateTimeOffset.FromUnixTimeSeconds(server.Files.Find("/home/a", true)!.Modified).UtcDateTime, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(5));
        Assert.Contains("change dates", Assert.ThrowsAny<IOException>(() => connection.SetModified("/home/a", TestTree.BaseTime, default)).Message);

        server.Files.Write("/home/a", "TEXT", 5);
        Assert.Equal(TestTree.BaseTime.AddMinutes(5), connection.ReadDetails("/home/a", true, default)!.Value.ModifiedUtc);
    }

    [Fact]
    public void Problems_are_explained_and_names_cannot_become_commands()
    {
        using var server = new TestFtpServer();
        var connection = ServerPool.Connect(server.Address, true, default);
        Assert.Contains("line break", Assert.ThrowsAny<IOException>(() => connection.DeleteFile("/home/a\r\nDELE /home/b", default)).Message);
        Assert.DoesNotContain(server.Commands, command => command.StartsWith("DELE", StringComparison.Ordinal));

        server.Intercept = command => command.StartsWith("STOR", StringComparison.Ordinal) ? "552 Disk full" : null;
        Assert.Contains("not enough space", Assert.ThrowsAny<IOException>(() => connection.Create("/home/a", new MemoryStream([1]), 1, null, null, null, default)).Message);
        server.Intercept = command => command.StartsWith("DELE", StringComparison.Ordinal) ? "550 Permission denied" : null;
        Assert.Contains("does not allow", Assert.Throws<UnauthorizedAccessException>(() => connection.DeleteFile("/home/a", default)).Message);
        server.Intercept = command => command.StartsWith("DELE", StringComparison.Ordinal) ? "550 The moon is in the wrong place" : null;
        Assert.Contains("The moon is in the wrong place", Assert.ThrowsAny<IOException>(() => connection.DeleteFile("/home/a", default)).Message);
    }

    [Fact]
    public void An_upload_from_a_broken_source_does_not_look_complete()
    {
        using var server = new TestFtpServer();
        var connection = ServerPool.Connect(server.Address, true, default);
        Assert.Contains("broken disk", Assert.ThrowsAny<IOException>(() => connection.Create("/home/a", new BrokenStream(), 1_000_000, null, null, null, default)).Message);
        Assert.DoesNotContain(connection.List("/home", null, default), entry => entry.Details.Size == 1_000_000);
        Assert.Equal(2, server.SignIns);
    }

    private static string Read(ServerConnection connection, string path)
    {
        using var reader = new StreamReader(connection.OpenRead(path, default), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private sealed class BrokenStream : MemoryStream
    {
        private int _count;

        public override int Read(Span<byte> buffer) => _count++ < 5 ? buffer.Length : throw new IOException("There is a broken disk.");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3_000_000)]
    public void Nothing_is_lost_when_others_need_the_connection_while_a_file_is_opened(int read)
    {
        using var server = new TestFtpServer();
        byte[] contents = RandomNumberGenerator.GetBytes(9_000_000);
        server.Files.Write("/large", contents);
        var connection = (FtpConnection)ServerPool.Connect(server.Address, true, default);
        using var stream = new FtpReadStream(connection, "/large", default);
        byte[] start = new byte[read];
        stream.ReadExactly(start);

        // In the middle of this, somebody else takes the connection. That reads ahead.
        stream.TryPause(default);
        stream.PutBack(start);
        var copy = new MemoryStream();
        stream.CopyTo(copy);
        Assert.True(copy.ToArray().AsSpan().SequenceEqual(contents));
    }
}
