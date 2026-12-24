using System.Diagnostics;
using ICompare.Core.Folders;
using ICompare.Core.Servers;
using ICompare.Core.Tests.Folders;

namespace ICompare.Core.Tests.Servers;

[Collection("Servers")]
public sealed class WindowsShareTests
{
    [Theory]
    [InlineData("smb://server/share/folder", """\\server\share\folder""")]
    [InlineData("SMB://me@server/share/My%20files/", """\\server\share\My files""")]
    [InlineData("""\\server\share""", """\\server\share""")]
    [InlineData("sftp://server/a", "sftp://server/a")]
    [InlineData("smb://", "smb://")]
    public void Addresses_of_other_systems_are_understood(string address, string path) => Assert.Equal(path, WindowsShare.ToPath(address));

    [Theory]
    [InlineData("""\\server\share""", true)]
    [InlineData("smb://server", true)]
    [InlineData("""\\?\C:\file""", false)]
    [InlineData("""\\.\pipe\a""", false)]
    [InlineData("""C:\file""", false)]
    [InlineData("sftp://server", false)]
    public void Shares_are_recognized(string path, bool expected) => Assert.Equal(expected, WindowsShare.Is(path));

    /// <summary>
    /// Shares a folder of this computer with a new user, and with nobody else. Needs the rights of an administrator, so it
    /// runs only where the variable is set, as in our automatic tests.
    /// </summary>
    [Fact]
    public async Task The_user_signs_in_to_a_share()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("ICOMPARE_TEST_SHARES") != "1") return;
        const string name = "icompare-test";
        string password = $"Pw!{Guid.NewGuid():N}"[..14];
        using var folders = new TestFolders();
        var user = TestServer.UseSettings(folders.Outside);
        folders.Write(CompareSide.Left, "sub/a.txt", "1");
        folders.Write(CompareSide.Left, "b.txt", "1");
        folders.Write(CompareSide.Right, "b.txt", "2", -5);
        folders.Write(CompareSide.Right, "c.txt", "3");
        string server = Environment.MachineName;
        Run("net", "user", name, password, "/add");
        try
        {
            Run("icacls", folders.Right, "/grant", $"{name}:(OI)(CI)F");
            Run("net", "share", $"{name}={folders.Right}", $"/grant:{name},FULL");
            try
            {
                Assert.Contains(name, WindowsShare.ListShares(server));
                Assert.Contains("has no shared folder", Assert.Throws<IOException>(() => AnyPath.IsFolder($@"\\{server}\does-not-exist\a")).Message);
                Assert.Contains("no connection to does-not-exist", Assert.Throws<IOException>(() => AnyPath.IsFolder(@"\\does-not-exist.invalid\share")).Message);
                Assert.Empty(user.Requests);

                user.Login = _ => null;
                Assert.Throws<OperationCanceledException>(() => AnyPath.IsFolder($@"\\{server}\{name}"));
                user.Requests.Clear();
                user.Login = request => new ServerLogin($@"{server}\{name}", request.Problem is null ? "wrong" : password, IsRemembered: true);
                var session = await FolderCompareSession.OpenAsync(folders.Left, $"smb://{server}/{name}", FolderCompareOptions.Default);
                Assert.Equal(2, user.Requests.Count);
                Assert.Equal((server, false, $"{server} does not accept this user name or password."), (user.Requests[1].Server, user.Requests[1].AllowsKeys, user.Requests[1].Problem));
                Assert.Equal($@"\\{server}\{name}", session.Root.GetPath(CompareSide.Right));
                Assert.Equal(password, user.Passwords[$@"\\{server}"]);
                Assert.Equal([new SavedServer($@"\\{server}", $@"{server}\{name}")], ServerPool.Book.Servers);

                // Find the way there by looking around.
                var shares = ServerListing.Read("smb://" + server);
                Assert.Equal((false, null), (shares.IsFolder, shares.Parent));
                var listing = ServerListing.Read(shares.Items.Single(item => item.Name == name).Path);
                Assert.Equal(($@"\\{server}\{name}", $@"\\{server}", true), (listing.Path, listing.Parent, listing.IsFolder));
                Assert.Equal(["b.txt", "c.txt"], listing.Items.Select(item => item.Name));
                listing = ServerListing.Read(listing.Items[1].Path);
                Assert.Equal(listing.Items[1], listing.Requested);
                Assert.Equal(password, user.Passwords[$@"\\{server}"]);

                await session.CompareContentsAsync();
                var result = await session.RunAsync(FolderPlan.Synchronize(session.Root, SyncMode.UpdateRight), folders);
                Assert.Equal((2, 0), (result.Copied, result.Problems.Count));
                Assert.Equal(["b.txt", "c.txt", "sub", "sub/a.txt"], folders.Read(CompareSide.Right).Keys);

                // The next time it works without a question. Windows itself signs in again.
                Run("net", "use", $@"\\{server}\{name}", "/delete", "/y");
                Assert.True(AnyPath.IsFile($@"\\{server}\{name}\b.txt"));
                Assert.Equal(2, user.Requests.Count);

                // Under another name, this computer is a new server for Windows, so the remembered password is needed.
                const string other = @"\\127.0.0.1";
                ServerPool.Book.Remember(other, new ServerLogin($@"{server}\{name}", password, IsRemembered: true));
                int reads = user.Reads;
                Assert.True(AnyPath.IsFile($@"{other}\{name}\b.txt"));
                Assert.Equal((2, true), (user.Requests.Count, user.Reads > reads));
                Run("net", "use", $@"{other}\{name}", "/delete", "/y");
            }
            finally
            {
                Run("net", "share", name, "/delete", "/y");
            }
        }
        finally
        {
            Run("net", "user", name, "/delete");
            ServerPool.SignIn = null;
        }

        static void Run(string program, params string[] arguments)
        {
            using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true })!;

            // Nobody is there to answer questions.
            process.StandardInput.Close();
            string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, $"{program} {arguments[0]}: {output}");
        }
    }
}
