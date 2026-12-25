using System.Diagnostics;
using System.Text;
using ICompare.Core.Servers;
using Microsoft.DevTunnels.Ssh;
using Microsoft.DevTunnels.Ssh.Algorithms;
using Microsoft.DevTunnels.Ssh.Keys;
using Request = ICompare.Core.Tests.Servers.TestServer.Request;

namespace ICompare.Core.Tests.Servers;

/// <summary>Tests that sign in use the same settings, so they must not run at the same time.</summary>
[CollectionDefinition("Servers")]
public sealed class ServerCollection;

[Collection("Servers")]
public sealed class ServerConnectionTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-servers").FullName;
    private readonly TestServer _server = new();
    private readonly TestUser _user;

    public ServerConnectionTests() => _user = TestServer.UseSettings(_folder);

    private ServerAddress Address => ServerPath.Parse(_server.Address).Server;

    private string Settings => File.ReadAllText(Path.Combine(_folder, "settings.json"));

    public void Dispose()
    {
        _server.Dispose();
        ServerPool.SignIn = null;
        Directory.Delete(_folder, true);
    }

    [Fact]
    public void The_user_signs_in_only_once_and_sees_the_key_of_a_new_server()
    {
        var connection = Connect();
        Assert.Equal("/home/me", connection.Resolve("~", default));
        Assert.Equal("/home/me/a", connection.Resolve("~/a", default));
        Assert.Same(connection, Connect());
        Assert.Same(connection, ServerPool.Connect(Address with { User = "" }, true, default));

        var request = Assert.Single(_user.Requests);
        Assert.Equal((Address.DisplayName, "me", null), (request.Server, request.Login.User, request.Problem));
        var identity = Assert.Single(_user.Identities);
        Assert.False(identity.HasChanged);
        Assert.Matches("^SHA256:[A-Za-z0-9+/]{43}$", identity.Fingerprint);
        Assert.Contains("rsa", identity.KeyType);

        // The server is remembered, but not the password, because the user did not ask for that.
        Assert.Equal([new SavedServer(_server.Address, "me")], ServerPool.Book.Servers);
        Assert.DoesNotContain(TestServer.Password, Settings);
        Assert.Empty(_user.Passwords);
    }

    [Fact]
    public void A_remembered_password_is_used_without_asking_until_the_server_refuses_it()
    {
        _user.Login = _ => new ServerLogin("me", TestServer.Password, IsRemembered: true);
        Connect();
        Assert.Equal(TestServer.Password, _user.Passwords[_server.Address]);
        Assert.DoesNotContain(TestServer.Password, Settings);

        ServerPool.Disconnect(Address);
        ServerPool.Connect(Address with { User = "" }, false, default);
        Assert.Single(_user.Requests);

        ServerPool.Disconnect(Address);
        _user.Passwords[_server.Address] = "old";
        Connect();
        Assert.Contains("does not accept", _user.Requests[1].Problem);
        Assert.True(_user.Requests[1].Login.IsRemembered);
        Assert.Equal(TestServer.Password, _user.Passwords[_server.Address]);

        ServerPool.Book.Forget(Assert.Single(ServerPool.Book.Servers));
        Assert.Empty(ServerPool.Book.Servers);
        Assert.Empty(_user.Passwords);
    }

    [Fact]
    public void A_wrong_password_is_tried_once_and_then_asked_for_again()
    {
        _user.Login = request => new ServerLogin("me", request.Problem is null ? "wrong" : TestServer.Password);
        Connect();
        Assert.Equal((2, 1), (_server.Attempts, _server.SignIns));
        Assert.Equal([null, $"{Address.DisplayName} does not accept this user name or password."], _user.Requests.Select(request => request.Problem));
    }

    [Fact]
    public void Giving_up_is_not_an_error()
    {
        _user.Trust = _ => false;
        Assert.ThrowsAny<OperationCanceledException>(Connect);
        _user.Trust = _ => true;
        _user.Login = _ => null;
        Assert.ThrowsAny<OperationCanceledException>(Connect);
        Assert.Empty(ServerPool.Book.Servers);
        Assert.Equal(0, _server.Attempts);
    }

    [Fact]
    public void Nothing_is_asked_when_that_is_not_wanted()
    {
        var error = Assert.ThrowsAny<IOException>(() => ServerPool.Connect(Address, false, default));
        Assert.Contains(Address.DisplayName, error.Message);
        Assert.Empty(_user.Requests);
        Assert.Empty(_user.Identities);
    }

    [Fact]
    public void A_changed_key_is_pointed_out_and_no_password_is_sent_before_the_user_agrees()
    {
        Connect();
        ServerPool.Disconnect(Address);
        _server.Key = _server.CreateKey();
        _server.Restart();
        _user.Trust = _ => false;
        Assert.ThrowsAny<OperationCanceledException>(Connect);
        Assert.True(_user.Identities[1].HasChanged);
        Assert.NotEqual(_user.Identities[0].Fingerprint, _user.Identities[1].Fingerprint);
        Assert.Equal(1, _server.Attempts);

        // Once accepted, the new key takes the place of the old one.
        _user.Trust = _ => true;
        Connect();
        ServerPool.Disconnect(Address);
        Connect();
        Assert.Equal(3, _user.Identities.Count);
        Assert.Single(File.ReadAllLines(Path.Combine(_folder, "known_hosts")));
    }

    [Fact]
    public void Keys_can_be_used_instead_of_a_password()
    {
        _server.UserKey = _server.CreateKey();
        string open = WriteKey("open", null), protectedKey = WriteKey("protected", "phrase"), putty = Path.Combine(_folder, "key.ppk"), missing = Path.Combine(_folder, "none");
        File.WriteAllText(putty, "PuTTY-User-Key-File-3: ssh-rsa");
        var logins = new Queue<ServerLogin>([new("me", "", missing), new("me", "", putty), new("me", "", protectedKey), new("me", "wrong", protectedKey), new("me", "phrase", protectedKey)]);
        _user.Login = _ => logins.Dequeue();
        Connect();
        Assert.Collection(
            _user.Requests.Skip(1).Select(request => request.Problem),
            problem => Assert.StartsWith("The key file cannot be used.", problem),
            problem => Assert.Contains("PuTTYgen", problem),
            problem => Assert.Equal("The key file is protected with a passphrase.", problem),
            problem => Assert.Equal("The passphrase of the key file is wrong.", problem));
        Assert.Equal([new SavedServer(_server.Address, "me", protectedKey)], ServerPool.Book.Servers);

        ServerPool.Disconnect(Address);
        _user.Login = _ => new ServerLogin("me", "", open);
        Connect();
        ServerPool.Disconnect(Address);
        Connect(); // Now that the key is known, there is nothing to ask.
        Assert.Equal(6, _user.Requests.Count);

        string WriteKey(string name, string? passphrase)
        {
            string path = Path.Combine(_folder, name);
            File.WriteAllText(path, KeyPair.ExportPrivateKey(_server.UserKey, passphrase, KeyFormat.OpenSsh));
            return path;
        }
    }

    [Fact]
    public void A_code_from_the_phone_is_asked_for()
    {
        _server.Code = "123456";
        _user.Reply = _ => "123456";
        Connect();
        Assert.Equal(new ServerQuestion(Address.DisplayName, "Two steps\nLook at your phone.", "Code: ", false), Assert.Single(_user.Questions));

        ServerPool.Disconnect(Address);
        _user.Reply = _ => null;
        Assert.ThrowsAny<OperationCanceledException>(Connect);
    }

    [Fact]
    public void Problems_with_the_connection_are_explained()
    {
        _server.Stop();
        Assert.Contains("There is no connection to 127.0.0.1", Assert.ThrowsAny<IOException>(Connect).Message);
        var unknown = new ServerAddress("me", "does-not-exist.invalid");
        Assert.Contains("There is no connection to does-not-exist.invalid", Assert.ThrowsAny<IOException>(() => ServerPool.Connect(unknown, true, default)).Message);
    }

    [Fact]
    public void Folders_are_listed_without_following_links()
    {
        _server.Files.Write("/data/file.txt", "12345", 7);
        _server.Files.CreateFolder("/data/folder");
        _server.Files.Link("/data/link", "folder");
        _server.Files.Link("/data/lost", "nowhere");
        _server.Files.Add("/data/pipe", new TestTree.Node(TestTree.PipeKind));
        for (int i = 0; i < 250; i++) _server.Files.Write($"/data/many/{i}", "");

        var connection = Connect();
        var entries = connection.List("/data", null, default).ToDictionary(entry => entry.Name);
        Assert.Equal(["file.txt", "folder", "link", "lost", "many", "pipe"], entries.Keys.Order());
        Assert.Equal((5L, TestTree.BaseTime.AddMinutes(7).Ticks, false, false), (entries["file.txt"].Details.Size, entries["file.txt"].Details.ModifiedTicks, entries["file.txt"].IsFolder, entries["file.txt"].Details.IsLink));
        Assert.True(entries["folder"].IsFolder);
        Assert.Equal((false, true, null), (entries["link"].IsFolder, entries["link"].Details.IsLink, entries["link"].Problem));
        Assert.True(entries["lost"].Details.IsLink);
        Assert.NotNull(entries["pipe"].Problem);
        Assert.Equal(250, connection.List("/data/many", null, default).Count);

        Assert.Equal("folder", connection.GetLinkTarget("/data/link", default));
        Assert.True(connection.ReadDetails("/data/link", false, default)!.Value.IsLink);
        Assert.True(connection.ReadDetails("/data/link", true, default)!.Value.Attributes.HasFlag(FileAttributes.Directory));
        Assert.Null(connection.ReadDetails("/data/none", false, default));
        Assert.Null(connection.ReadDetails("/data/lost", true, default));
        Assert.Throws<FileNotFoundException>(() => connection.List("/none", null, default));

        _server.Files.CreateFolder("/secret").Mode = TestTree.FolderKind;
        Assert.Contains("/secret", Assert.Throws<UnauthorizedAccessException>(() => connection.List("/secret", null, default)).Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(SftpReadStream.BlockSize)]
    [InlineData(5_000_001)]
    public void Files_are_read_and_written_completely(int size)
    {
        byte[] contents = new byte[size];
        new Random(1).NextBytes(contents);
        _server.Files.Write("/data/in", contents);
        var connection = Connect();
        using (var stream = connection.OpenRead("/data/in", default)) Assert.Equal(contents, ReadAll(stream));

        long written = 0;
        connection.Create("/data/out", new MemoryStream(contents), contents.Length, null, TestTree.BaseTime, count => written += count, default);
        Assert.Equal(contents, _server.Files.Find("/data/out", false)!.Contents);
        Assert.Equal(size, written);
        Assert.Equal(TestTree.BaseTime.Ticks, connection.ReadDetails("/data/out", false, default)!.Value.ModifiedTicks);
    }

    [Fact]
    public void A_slow_answer_does_not_make_large_files_slow()
    {
        byte[] contents = new byte[20_000_000];
        new Random(1).NextBytes(contents);
        _server.Files.Write("/in", contents);
        var connection = Connect();
        _server.Delay = TimeSpan.FromMilliseconds(50);
        var watch = Stopwatch.StartNew();
        using (var stream = connection.OpenRead("/in", default)) Assert.Equal(contents, ReadAll(stream));
        connection.Create("/out", new MemoryStream(contents), contents.Length, null, null, null, default);
        Assert.Equal(contents, _server.Files.Find("/out", false)!.Contents);

        // One request after the other would take more than a minute.
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(20));
    }

    [Fact]
    public void Reading_can_be_stopped_early()
    {
        _server.Files.Write("/in", new byte[3_000_000]);
        var connection = Connect();
        for (int i = 0; i < 20; i++)
        {
            using var stream = connection.OpenRead("/in", default);
            Assert.True(stream.Read(new byte[10]) > 0);
        }

        using var source = new CancellationTokenSource();
        using var canceled = connection.OpenRead("/in", source.Token);
        source.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => ReadAll(canceled));
        Assert.Empty(connection.List("/home/me", null, default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_file_is_replaced_and_keeps_its_permissions(bool offersSwap)
    {
        _server.OffersSwap = offersSwap;
        _server.Files.Write("/data/a", "old", mode: 0x1FF);
        var connection = Connect();
        string temporary = connection.GetTemporaryPath("/data/a");
        Assert.StartsWith("/data/.icompare-", temporary);
        connection.Create(temporary, new MemoryStream("new"u8.ToArray()), 3, "/data/a", TestTree.BaseTime, null, default);
        connection.Replace(temporary, "/data/a", default);
        Assert.Equal([KeyValuePair.Create("a", ("new", TestTree.BaseTime))], _server.Files.Read("/data"));
        Assert.Equal(TestTree.FileKind | 0x1FF, _server.Files.Find("/data/a", false)!.Mode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void If_replacing_fails_the_old_file_is_still_there(bool offersSwap)
    {
        _server.OffersSwap = offersSwap;
        _server.Files.Write("/data/a", "old");
        _server.Files.Write("/data/.new", "new");
        var connection = Connect();
        bool isFirst = !offersSwap;
        _server.Intercept = (request, path) =>
        {
            // Without swapping, it is the second step that matters.
            if (request is not (Request.Rename or Request.Extended) || path != "/data/.new") return request == Request.Extended ? 3u : 0;
            return isFirst ? 3u : 0;
        };
        Assert.Throws<UnauthorizedAccessException>(() => connection.Replace("/data/.new", "/data/a", default));
        Assert.Equal(("old", "new"), (_server.Files.Read("/data")["a"].Text, _server.Files.Read("/data")[".new"].Text));
        Assert.Equal(2, _server.Files.Read("/data").Count);
    }

    [Fact]
    public void Links_are_deleted_and_not_what_they_lead_to()
    {
        _server.Files.Write("/data/folder/file", "text");
        _server.Files.Link("/data/link", "folder");
        _server.Files.Link("/data/file", "folder/file");
        var connection = Connect();
        connection.DeleteFile("/data/link", default);
        connection.DeleteFile("/data/file", default);
        Assert.Equal(["folder/", "folder/file"], _server.Files.Read("/data").Keys);
        Assert.Throws<IOException>(() => connection.DeleteFolder("/data/folder", default));
        connection.DeleteFile("/data/folder/file", default);
        connection.DeleteFolder("/data/folder", default);
        connection.CreateFolder("/data/new", default);
        Assert.Throws<IOException>(() => connection.CreateFolder("/data/new", default));
        Assert.Equal(["new/"], _server.Files.Read("/data").Keys);
    }

    [Fact]
    public void A_lost_connection_comes_back_without_asking()
    {
        _server.Files.Write("/data/a", "text");
        var connection = Connect();
        Assert.Single(connection.List("/data", null, default));
        _server.Drop();
        Assert.Single(connection.List("/data", null, default));

        // The connection breaks in the middle of a request.
        bool wasDropped = false;
        _server.Intercept = (request, _) =>
        {
            if (request == Request.OpenFolder && !wasDropped)
            {
                wasDropped = true;
                _server.Drop();
            }

            return 0;
        };
        Assert.Single(connection.List("/data", null, default));
        Assert.True(wasDropped);
        Assert.Single(_user.Requests);
        Assert.Equal(3, _server.SignIns);
    }

    [Fact]
    public void A_connection_that_breaks_while_reading_is_an_error_and_not_the_end_of_the_file()
    {
        _server.Files.Write("/in", new byte[10_000_000]);
        var connection = Connect();
        using var stream = connection.OpenRead("/in", default);
        stream.ReadExactly(new byte[1000]);
        _server.Drop();
        Assert.Contains("was lost", Assert.ThrowsAny<IOException>(() => ReadAll(stream)).Message);
    }

    private ServerConnection Connect() => ServerPool.Connect(Address, true, default);

    private static byte[] ReadAll(Stream stream)
    {
        var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }
}
