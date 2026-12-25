using ICompare.Core.Servers;
using ICompare.Core.Settings;

namespace ICompare.Core.Tests.Servers;

/// <summary>What the user can see and change in the settings.</summary>
[Collection("Servers")]
public sealed class CredentialTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-book").FullName;
    private readonly TestUser _user;

    public CredentialTests() => _user = TestServer.UseSettings(_folder);

    private static ServerBook Book => ServerPool.Book;

    public void Dispose()
    {
        ServerPool.SignIn = null;
        Directory.Delete(_folder, true);
    }

    [Fact]
    public void Servers_are_added_changed_and_removed_with_their_passwords()
    {
        SavedServer first = new("sftp://me@one", "me"), second = new("https://me@two:8080", "me", Folder: "/files"), third = new(@"\\three", @"HOME\me");
        Book.Save(null, first, "a");
        Book.Save(null, second, "");
        Book.Save(null, third, "c");
        Assert.Equal([third, second, first], Book.Servers);
        Assert.Equal(["c", null, "a"], Book.Servers.Select(Book.FindPassword));

        // Another name, in the same place of the list.
        var changed = second with { Address = "https://you@two:8080", User = "you" };
        Book.Save(second, changed, "b");
        Assert.Equal([third, changed, first], Book.Servers);
        Assert.Equal(["\\\\three", "https://you@two:8080", "sftp://me@one"], _user.Passwords.Keys.Order(StringComparer.Ordinal));

        // It becomes the same as another one, which it replaces.
        Book.Save(first, changed with { Folder = "/other" }, "d");
        Assert.Equal([third, changed with { Folder = "/other" }], Book.Servers);
        Assert.Equal("d", Book.FindPassword(changed));
        Assert.Equal(2, _user.Passwords.Count);
        Book.Save(third, third, "");
        Assert.Null(Book.FindPassword(third));
        Book.Forget(changed with { Folder = "/other" });
        Assert.Equal([third], new ServerBook(new SettingsFile(Path.Combine(_folder, "settings.json")), null).Servers);
        Assert.Empty(_user.Passwords);
    }

    [Fact]
    public void Changes_are_used_at_once()
    {
        using var server = new TestDavServer();
        server.Files.Write("/start/a.txt", "text");
        server.Files.CreateFolder("/other");
        var saved = new SavedServer(server.Address.ToString(), TestServer.User, Folder: "/start");
        Book.Save(null, saved, TestServer.Password);
        var address = server.Address with { User = "" };
        Assert.EndsWith("/start", ServerListing.Read(address.ToString()).Path);
        Assert.Empty(_user.Requests);
        var open = ServerPool.Connect(address, true, default);
        Book.Save(saved, saved with { Folder = "/other" }, TestServer.Password);
        Assert.EndsWith("/other", ServerListing.Read(address.ToString()).Path);
        Assert.Empty(_user.Requests);
        Book.Save(saved, saved, "wrong");
        ServerListing.Read(address.ToString());
        Assert.Contains("does not accept this user name or password", Assert.Single(_user.Requests).Problem);

        // What was open before still works.
        Assert.Single(open.List("/start", null, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Sign_ins_are_tested_without_remembering_anything(bool isSftp)
    {
        using var sftp = isSftp ? new TestServer() : null;
        using var web = isSftp ? null : new TestDavServer();
        if (web is null) sftp!.Files.CreateFolder("/files");
        else web.Files.CreateFolder("/files");
        var server = new SavedServer(web?.Address.ToString() ?? sftp!.Address, TestServer.User, Folder: "/files");
        ServerPool.Test(server, TestServer.Password);
        Assert.Contains("does not accept", Assert.ThrowsAny<IOException>(() => ServerPool.Test(server, "wrong")).Message);
        Assert.Contains("there is no folder '/none'", Assert.ThrowsAny<IOException>(() => ServerPool.Test(server with { Folder = "/none" }, TestServer.Password)).Message);
        Assert.Empty(Book.Servers);
        Assert.Empty(_user.Passwords);
        Assert.Empty(_user.Requests);
        Assert.Throws<SignInException>(() => ServerPool.Connect(ServerPath.Parse(server.Address), false, default));
    }
}
