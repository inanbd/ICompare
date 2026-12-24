using ICompare.Core.Servers;

namespace ICompare.Core.Tests.Servers;

public sealed class ServerPathTests
{
    [Theory]
    [InlineData("sftp://me@host/home/me", "me", "host", 22, "/home/me")]
    [InlineData("SFTP://me@host:2222/a b/ü#1%20?", "me", "host", 2222, "/a b/ü#1%20?")]
    [InlineData("sftp://host", "", "host", 22, "~")]
    [InlineData("sftp://host/", "", "host", 22, "/")]
    [InlineData("sftp://host/~", "", "host", 22, "~")]
    [InlineData("sftp://host/~/notes/", "", "host", 22, "~/notes")]
    [InlineData("sftp://me@host/a//b/./c/../d/", "me", "host", 22, "/a/b/d")]
    [InlineData("sftp://me@host/../..", "me", "host", 22, "/")]
    [InlineData("sftp://me@[::1]:2222/a", "me", "::1", 2222, "/a")]
    [InlineData("sftp://name@company.com@host/a@b", "name@company.com", "host", 22, "/a@b")]
    public void Addresses_are_understood(string text, string user, string host, int port, string path)
    {
        Assert.True(ServerPath.Is(text));
        Assert.Equal(new ServerPath(new ServerAddress(user, host, port), path), ServerPath.Parse(text));
        Assert.Equal(ServerPath.Parse(text), ServerPath.Parse(ServerPath.Parse(text).ToString()));
    }

    [Theory]
    [InlineData("sftp://")]
    [InlineData("sftp:///a")]
    [InlineData("sftp://me@/a")]
    [InlineData("sftp://host:0/a")]
    [InlineData("sftp://host:99999/a")]
    [InlineData("sftp://host:x/a")]
    [InlineData("sftp://me:secret@host/a")]
    public void Invalid_addresses_are_refused_with_a_reason(string text)
    {
        var error = Assert.Throws<IOException>(() => ServerPath.Parse(text));
        Assert.DoesNotContain("secret", error.Message);
    }

    [Theory]
    [InlineData("""C:\sftp""")]
    [InlineData("""\\server\share""")]
    [InlineData("sftp")]
    [InlineData("")]
    public void Other_paths_are_not_on_servers(string path) => Assert.False(ServerPath.Is(path));

    [Theory]
    [InlineData("sftp://me@host/a/b", "sftp://me@host/a")]
    [InlineData("sftp://me@host/a", "sftp://me@host/")]
    [InlineData("sftp://me@host/", null)]
    public void Folders_know_the_one_around_them(string path, string? parent) =>
        Assert.Equal(parent, ServerPath.Parse(path).GetParent()?.ToString());
}
