using ICompare.Core.Servers;

namespace ICompare.Core.Tests.Servers;

[Collection("Servers")]
public sealed class ServerListingTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-listing").FullName;
    private readonly TestServer _server = new();
    private readonly TestUser _user;

    public ServerListingTests() => _user = TestServer.UseSettings(_folder);

    public void Dispose()
    {
        _server.Dispose();
        ServerPool.SignIn = null;
        Directory.Delete(_folder, true);
    }

    [Fact]
    public void The_home_folder_is_shown_first_and_folders_come_before_files()
    {
        _server.Files.Write("/home/me/b.txt", "12345");
        _server.Files.Write("/home/me/a10.txt", "1");
        _server.Files.Write("/home/me/a9.txt", "1");
        _server.Files.Write("/home/me/site/index.html", "1");
        _server.Files.Link("/home/me/www", "site");
        _server.Files.Link("/home/me/alias.txt", "b.txt");
        _server.Files.Link("/home/me/broken", "nowhere");
        var listing = ServerListing.Read(_server.Address);
        Assert.Equal((_server.Address + "/home/me", _server.Address + "/home", true), (listing.Path, listing.Parent, listing.IsFolder));
        Assert.Null(listing.Requested);
        Assert.Equal(["site", "www", "a9.txt", "a10.txt", "alias.txt", "b.txt"], listing.Items.Select(item => item.Name));
        Assert.Equal([true, true, false, false, false, false], listing.Items.Select(item => item.IsFolder));
        Assert.Equal(new ServerItem("b.txt", _server.Address + "/home/me/b.txt", false, 5, TestTree.BaseTime), listing.Items[^1]);
        Assert.Equal(5, listing.Items[^2].Size);
        Assert.Equal("index.html", Assert.Single(ServerListing.Read(listing.Items[1].Path).Items).Name);
    }

    [Fact]
    public void Everything_up_to_the_root_can_be_reached()
    {
        var listing = ServerListing.Read(_server.Address + "/home");
        Assert.Equal(_server.Address + "/", listing.Parent);
        listing = ServerListing.Read(listing.Parent!);
        Assert.Null(listing.Parent);
        Assert.True(listing.IsFolder);
        Assert.Equal([_server.Address + "/home"], listing.Items.Select(item => item.Path));
    }

    [Fact]
    public void The_address_of_a_file_shows_the_folder_that_it_is_in()
    {
        _server.Files.Write("/data/a.txt", "1");
        _server.Files.Write("/data/b.txt", "2");
        var listing = ServerListing.Read(_server.Address + "/data/b.txt");
        Assert.Equal(_server.Address + "/data", listing.Path);
        Assert.Equal(listing.Items[1], listing.Requested);
    }

    [Fact]
    public void Servers_are_remembered_and_the_latest_one_comes_first()
    {
        // The user is not part of the address, so it comes from the answer.
        var listing = ServerListing.Read($"sftp://127.0.0.1:{_server.Port}/home");
        Assert.Equal(_server.Address + "/home", listing.Path);
        Assert.Single(_user.Requests);
        var saved = new SavedServer(_server.Address, TestServer.User);
        Assert.Equal([saved], ServerPool.Book.Servers);

        ServerPool.Book.Add(@"\\office", "");
        Assert.Equal([new SavedServer(@"\\office", ""), saved], ServerPool.Book.Servers);
        ServerListing.Read(_server.Address);
        Assert.Equal([saved, new SavedServer(@"\\office", "")], ServerPool.Book.Servers);
        ServerPool.Book.Forget(saved);
        Assert.Equal([new SavedServer(@"\\office", "")], ServerPool.Book.Servers);
        Assert.Empty(_user.Passwords);
    }

    [Fact]
    public void A_password_that_was_remembered_stays()
    {
        _user.Login = _ => new ServerLogin(TestServer.User, TestServer.Password, IsRemembered: true);
        ServerListing.Read(_server.Address);
        ServerPool.Book.Add(@"\\office", "");
        ServerListing.Read(_server.Address);
        Assert.Equal(TestServer.Password, _user.Passwords[_server.Address]);
    }

    [Fact]
    public void Problems_are_explained()
    {
        Assert.Contains("does not exist", Assert.Throws<FileNotFoundException>(() => ServerListing.Read(_server.Address + "/none")).Message);
        Assert.Contains("not an address", Assert.ThrowsAny<IOException>(() => ServerListing.Read("gopher://example.com")).Message);
        Assert.Contains("not a valid address", Assert.ThrowsAny<IOException>(() => ServerListing.Read("sftp://")).Message);
        _user.Login = _ => null;
        ServerPool.Disconnect(ServerPath.Parse(_server.Address).Server);
        Assert.ThrowsAny<OperationCanceledException>(() => ServerListing.Read(_server.Address));
    }
}
