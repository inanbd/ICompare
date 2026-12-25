using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using ICompare.Core.Servers;

namespace ICompare.Core.Tests.Servers;

/// <summary>
/// Tests with the server that most people use, if it is installed on this computer. Our own test server could have the
/// same misunderstandings as the program.
/// </summary>
[Collection("Servers")]
public sealed class OpenSshTests : IDisposable
{
    private const string Program = "/usr/sbin/sshd";

    private readonly string _folder = Directory.CreateTempSubdirectory("icompare-openssh").FullName;
    private readonly TestUser _user;
    private Process? _server;

    public OpenSshTests()
    {
        _user = TestServer.UseSettings(_folder);
        _user.Login = _ => new ServerLogin(Environment.UserName, "", Path.Combine(_folder, "user"));
    }

    public void Dispose()
    {
        _server?.Kill(entireProcessTree: true);
        _server?.Dispose();
        ServerPool.SignIn = null;
        Directory.Delete(_folder, true);
    }

    [Theory]
    [InlineData("internal-sftp")]
    [InlineData("/usr/lib/openssh/sftp-server")]
    public void Everything_works_with_OpenSSH(string program)
    {
        if (OperatingSystem.IsWindows() || Start(program) is not { } connection) return;
        Assert.Contains("ed25519", Assert.Single(_user.Identities).KeyType);
        string data = Path.Combine(_folder, "data");
        Directory.CreateDirectory(Path.Combine(data, "folder"));
        byte[] contents = RandomNumberGenerator.GetBytes(30_000_000);
        File.WriteAllBytes(data + "/large ü.bin", contents);
        File.SetUnixFileMode(data + "/large ü.bin", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherWrite);
        File.CreateSymbolicLink(data + "/link", "folder");
        File.CreateSymbolicLink(data + "/lost", "nowhere");

        var entries = connection.List(data, null, default).ToDictionary(entry => entry.Name);
        Assert.Equal(["folder", "large ü.bin", "link", "lost"], entries.Keys.Order(StringComparer.Ordinal));
        Assert.Equal((true, false, true), (entries["folder"].IsFolder, entries["link"].IsFolder, entries["link"].Details.IsLink));
        Assert.Equal(contents.Length, entries["large ü.bin"].Details.Size);
        Assert.Equal("nowhere", connection.GetLinkTarget(data + "/lost", default));
        Assert.Null(connection.ReadDetails(data + "/lost", true, default));

        using (var stream = connection.OpenRead(data + "/large ü.bin", default))
        {
            var copy = new MemoryStream();
            stream.CopyTo(copy);
            Assert.Equal(contents, copy.ToArray());
        }

        // Replace the file, with the same permissions and a new date.
        contents[5]++;
        string temporary = connection.GetTemporaryPath(data + "/large ü.bin");
        connection.Create(temporary, new MemoryStream(contents), contents.Length, data + "/large ü.bin", TestTree.BaseTime, null, default);
        Assert.Throws<IOException>(() => connection.Move(temporary, data + "/large ü.bin", default));
        Assert.NotEqual(contents, File.ReadAllBytes(data + "/large ü.bin"));
        connection.Replace(temporary, data + "/large ü.bin", default);
        Assert.Equal(contents, File.ReadAllBytes(data + "/large ü.bin"));
        Assert.Equal(TestTree.BaseTime, File.GetLastWriteTimeUtc(data + "/large ü.bin"));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherWrite, File.GetUnixFileMode(data + "/large ü.bin"));

        connection.CreateFolder(data + "/new", default);
        Assert.Throws<IOException>(() => connection.CreateFolder(data + "/new", default));
        connection.Move(data + "/large ü.bin", data + "/new/moved", default);
        Assert.Throws<IOException>(() => connection.DeleteFolder(data + "/new", default));
        connection.DeleteFile(data + "/new/moved", default);
        connection.DeleteFolder(data + "/new", default);
        connection.DeleteFile(data + "/link", default);
        connection.DeleteFile(data + "/lost", default);
        Assert.Equal([data + "/folder"], Directory.GetFileSystemEntries(data));
        Assert.Throws<FileNotFoundException>(() => connection.OpenRead(data + "/none", default));
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), connection.Resolve("~", default));
    }

    [Fact]
    public void Names_that_are_not_Unicode_are_reported_and_not_mixed_up()
    {
        if (Start("internal-sftp") is not { } connection) return;
        string data = Directory.CreateDirectory(Path.Combine(_folder, "data")).FullName;
        using (var shell = Process.Start("sh", ["-c", $"cd '{data}' && touch \"$(printf 'a\\377')\" && mkdir \"$(printf 'b\\377')\" && mkfifo pipe && touch good"])) shell.WaitForExit();
        var entries = connection.List(data, null, default);
        Assert.Equal(4, entries.Count);
        Assert.Equal(["good"], entries.Where(entry => entry.Problem is null).Select(entry => entry.Name));
        Assert.DoesNotContain(entries, entry => entry.IsFolder);

        // .NET cannot delete such names either.
        Assert.Equal(0, Run("rm", "-r", data));
    }

    [Fact]
    public void A_wrong_key_is_refused_with_a_reason()
    {
        if (Start("internal-sftp") is not { } connection) return;
        Assert.Equal(0, Run("ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-f", Path.Combine(_folder, "other")));
        ServerPool.Disconnect(connection.Address);
        ServerPool.Book.Forget(Assert.Single(ServerPool.Book.Servers));
        _user.Login = request => new ServerLogin(Environment.UserName, "", Path.Combine(_folder, request.Problem is null ? "other" : "user"));
        ServerPool.Connect(connection.Address, true, default);
        Assert.Contains("does not accept this key", _user.Requests[^1].Problem);
    }

    /// <summary>Returns null if there is no such server on this computer.</summary>
    private ServerConnection? Start(string program)
    {
        if (!File.Exists(Program) || (program.StartsWith('/') && !File.Exists(program))) return null;
        foreach (string name in new[] { "server", "user" })
        {
            Assert.Equal(0, Run("ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-f", Path.Combine(_folder, name)));
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        Directory.CreateDirectory("/run/sshd");
        string configuration = Path.Combine(_folder, "sshd_config");
        File.WriteAllLines(configuration,
        [
            $"Port {port}", "ListenAddress 127.0.0.1", $"HostKey {_folder}/server", $"AuthorizedKeysFile {_folder}/user.pub", "StrictModes no", "UsePAM no",
            "PasswordAuthentication no", "PermitRootLogin yes", $"PidFile {_folder}/pid", $"Subsystem sftp {program}",
        ]);
        _server = Process.Start(new ProcessStartInfo(Program, ["-D", "-e", "-f", configuration]) { RedirectStandardError = true });
        _server!.ErrorDataReceived += (_, _) => { };
        _server.BeginErrorReadLine();
        var address = new ServerAddress(Environment.UserName, "127.0.0.1", port);
        for (int i = 0; ; i++)
        {
            try
            {
                return ServerPool.Connect(address, true, default);
            }
            catch (IOException) when (i < 50)
            {
                Thread.Sleep(50);
            }
        }
    }

    private static int Run(string program, params string[] arguments)
    {
        using var process = Process.Start(program, arguments);
        process.WaitForExit();
        return process.ExitCode;
    }
}
