using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ICompare.Core.Servers;

namespace ICompare.Core.Tests.Servers;

/// <summary>
/// A server of any kind for a test. Our own ones run everywhere, but they could have the same misunderstandings as the
/// program. So there are also some that other people wrote, if they are installed on this computer. All of them run only
/// as long as the test, with files in a temporary folder.
/// </summary>
internal sealed class ServerUnderTest : IDisposable
{
    public const string User = "me";
    public const string Password = "sesame 9 Kiwi";

    private readonly Process? _process;
    private readonly IDisposable? _own;
    private readonly List<string> _output = [];

    private ServerUnderTest(Process process, ServerPath files, bool isUnix) => (_process, Files, IsUnix) = (process, files, isUnix);

    private ServerUnderTest(IDisposable own, ServerPath files) => (_own, Files) = (own, files);

    /// <summary>An empty folder on the server.</summary>
    public ServerPath Files { get; }

    /// <summary>Where the same folder is on this computer, or null if the server does not notice changes there.</summary>
    public string? OnDisk { get; private init; }

    /// <summary>True if the server knows links and permissions.</summary>
    public bool IsUnix { get; }

    public bool IsProftpd => _process?.ProcessName.Contains("proftpd", StringComparison.Ordinal) == true;

    public string Output
    {
        get
        {
            lock (_output) return string.Join('\n', _output.TakeLast(40));
        }
    }

    public static bool IsInstalled(string program) => Find(program) is not null;

    /// <summary>Starts a server, or returns null if it is not on this computer.</summary>
    public static ServerUnderTest? Start(string name, string folder)
    {
        string data = Path.Combine(folder, "data");
        Directory.CreateDirectory(data);
        int port = GetFreePort();

        // Some servers work with the rights of another user, who has to find the way to the files.
        for (string? path = folder; !OperatingSystem.IsWindows() && path is not null && path != Path.GetTempPath().TrimEnd('/'); path = Path.GetDirectoryName(path))
        {
            File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.OtherExecute | UnixFileMode.GroupExecute);
        }

        return name switch
        {
            "FTP" => StartOwn(TestFtpServer.Kind.Modern),
            "FTP with TLS" => StartOwn(TestFtpServer.Kind.Modern, CreateCertificate("localhost")),
            "FTP on Unix" => StartOwn(TestFtpServer.Kind.Unix),
            "FTP on Windows" => StartOwn(TestFtpServer.Kind.Windows),
            "vsftpd" => StartVsftpd(folder, port, ServerProtocol.Ftp),
            "vsftpd with TLS" => StartVsftpd(folder, port, ServerProtocol.Ftps),
            "ProFTPD" => StartProftpd(folder, data, port, ServerProtocol.Ftp),
            "ProFTPD with TLS" => StartProftpd(folder, data, port, ServerProtocol.Ftps),
            "Pure-FTPd" => StartPureFtpd(folder, data, port),
            "rclone FTP" => StartRclone("ftp", folder, data, port, ServerProtocol.Ftp),
            "ProFTPD with implicit TLS" => StartProftpd(folder, data, port, ServerProtocol.Ftps, "TLSOptions UseImplicitSSL"),
            _ => throw new ArgumentException(name),
        };
    }

    public void Dispose()
    {
        ServerPool.Disconnect(Files.Server);
        _own?.Dispose();
        if (_process is null) return;
        _process.Kill(entireProcessTree: true);
        _process.WaitForExit();
        _process.Dispose();
    }

    private static ServerUnderTest StartOwn(TestFtpServer.Kind kind, X509Certificate2? certificate = null)
    {
        var server = new TestFtpServer(kind) { Certificate = certificate, MaxConnections = kind == TestFtpServer.Kind.Unix ? 3 : 10 };
        server.Files.CreateFolder("/files");
        return new ServerUnderTest(server, new ServerPath(server.Address, "/files"));
    }

    /// <summary>It uses the users of this computer, so somebody has to create one for the tests.</summary>
    private static ServerUnderTest? StartVsftpd(string folder, int port, ServerProtocol protocol)
    {
        if (Environment.GetEnvironmentVariable("ICOMPARE_TEST_FTP_USER") is not { } user) return null;
        string configuration = Path.Combine(folder, "vsftpd.conf"), data = Path.Combine($"/home/{user}", Path.GetFileName(folder));
        List<string> lines =
        [
            "listen=YES", "listen_address=127.0.0.1", $"listen_port={port}", "background=NO", "anonymous_enable=NO", "local_enable=YES", "write_enable=YES", "local_umask=022",
            "allow_writeable_chroot=YES", "chroot_local_user=YES", "seccomp_sandbox=NO", "max_per_ip=4",
        ];
        if (protocol == ServerProtocol.Ftps)
        {
            var (certificate, key) = CreateFiles(folder);
            lines.AddRange(["ssl_enable=YES", "force_local_data_ssl=YES", "force_local_logins_ssl=YES", "require_ssl_reuse=YES", "ssl_ciphers=HIGH", $"rsa_cert_file={certificate}", $"rsa_private_key_file={key}"]);
        }

        File.WriteAllLines(configuration, lines);
        Directory.CreateDirectory(data);
        Run("chown", user, data);
        return Launch("vsftpd", folder, [configuration], new ServerPath(new ServerAddress(user, GetHost(protocol), port, protocol), "/" + Path.GetFileName(folder)), true, data);
    }

    private static ServerUnderTest? StartProftpd(string folder, string data, int port, ServerProtocol protocol, params string[] options)
    {
        if (Find("proftpd") is not { } program) return null;
        string configuration = Path.Combine(folder, "proftpd.conf"), users = Path.Combine(folder, "users"), modules = Path.GetFullPath(Path.Combine(program, "../../lib/proftpd"));
        File.WriteAllText(users, $"{User}:{Run("openssl", "passwd", "-6", Password).Trim()}:1000:1000::{data}:/bin/sh\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(users, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        List<string> lines =
        [
            "ServerName test", "ServerType standalone", "DefaultServer on", $"Port {port}", "DefaultAddress 127.0.0.1", "User nobody", "Group nogroup", "Umask 022", "UseReverseDNS off", "RequireValidShell off",
            $"AuthUserFile {users}", "AuthOrder mod_auth_file.c", $"PidFile {folder}/pid", $"ScoreboardFile {folder}/scoreboard", "DefaultRoot ~", "AllowOverwrite on", "DelayEngine off", "WtmpLog off", "TransferLog none",
        ];
        if (protocol == ServerProtocol.Ftps)
        {
            var (certificate, key) = CreateFiles(folder);
            lines.InsertRange(0, [$"ModulePath {modules}", "LoadModule mod_tls.c"]);
            lines.AddRange(["TLSEngine on", "TLSRequired on", $"TLSRSACertificateFile {certificate}", $"TLSRSACertificateKeyFile {key}", "TLSVerifyClient off", "TLSProtocol TLSv1.2 TLSv1.3"]);
        }

        File.WriteAllLines(configuration, [.. lines, .. options]);
        Run("chown", "1000:1000", data);
        return Launch("proftpd", folder, ["-n", "-c", configuration], new ServerPath(new ServerAddress(User, GetHost(protocol), port, protocol), "/"), true, data);
    }

    private static ServerUnderTest? StartPureFtpd(string folder, string data, int port)
    {
        if (Find("pure-ftpd") is null || Find("pure-pw") is not { } passwords) return null;
        string users = Path.Combine(folder, "users");
        using (var process = Process.Start(new ProcessStartInfo(passwords, ["useradd", User, "-u", "1000", "-g", "1000", "-d", data, "-f", users, "-F", users + ".db", "-m"]) { RedirectStandardInput = true, RedirectStandardOutput = true })!)
        {
            process.StandardInput.Write($"{Password}\n{Password}\n");
            process.StandardInput.Close();
            process.WaitForExit();
        }

        Run("chown", "1000:1000", data);
        return Launch("pure-ftpd", folder, ["-S", $"127.0.0.1,{port}", "-l", $"puredb:{users}.db", "-A", "-E", "-H", "-c", "20", "-C", "3"], new ServerPath(new ServerAddress(User, "127.0.0.1", port, ServerProtocol.Ftp), "/"), true, data);
    }

    private static ServerUnderTest? StartRclone(string kind, string folder, string data, int port, ServerProtocol protocol)
    {
        List<string> arguments = ["serve", kind, data, "--addr", $"127.0.0.1:{port}", "--config", Path.Combine(folder, "rclone.conf"), "--user", User, "--pass", Password, "--vfs-cache-mode", "writes", "--cache-dir", Path.Combine(folder, "cache")];
        if (kind == "ftp") arguments.AddRange(["--passive-port", "40000-49000"]);
        if (protocol.IsEncrypted())
        {
            var (certificate, key) = CreateFiles(folder);
            arguments.AddRange(["--cert", certificate, "--key", key]);
        }

        return Launch("rclone", folder, arguments, new ServerPath(new ServerAddress(User, GetHost(protocol), port, protocol), "/"), false, null);
    }

    private static ServerUnderTest? Launch(string program, string folder, List<string> arguments, ServerPath files, bool isUnix, string? onDisk)
    {
        if (Find(program) is not { } path) return null;
        var start = new ProcessStartInfo(path, arguments) { RedirectStandardError = true, RedirectStandardOutput = true, WorkingDirectory = folder };
        var process = Process.Start(start)!;
        var server = new ServerUnderTest(process, files, isUnix) { OnDisk = onDisk };
        process.OutputDataReceived += server.Read;
        process.ErrorDataReceived += server.Read;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        for (int i = 0; ; i++)
        {
            try
            {
                using var client = new TcpClient();
                client.Connect(files.Server.Host, files.Server.Port);
                return server;
            }
            catch (SocketException) when (i < 400 && !process.HasExited)
            {
                Thread.Sleep(25);
            }
            catch (SocketException e)
            {
                throw new InvalidOperationException($"{program} did not start. {server.Output}", e);
            }
        }
    }

    private void Read(object sender, DataReceivedEventArgs e)
    {
        lock (_output) _output.Add(e.Data ?? "");
    }

    /// <summary>Looks in folders where somebody has only unpacked them, and where the programs usually are.</summary>
    private static string? Find(string program)
    {
        string name = OperatingSystem.IsWindows() ? program + ".exe" : program;
        string[] unpacked = (Environment.GetEnvironmentVariable("ICOMPARE_TEST_SERVERS") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        string[] folders = [.. unpacked.SelectMany(folder => new[] { folder, folder + "/usr/sbin", folder + "/usr/bin" }), .. (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator), "/usr/sbin"];
        return folders.Where(folder => folder.Length > 0).Select(folder => Path.Combine(folder, name)).FirstOrDefault(File.Exists);
    }

    private static string Run(string program, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true })!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return output;
    }

    /// <summary>Some servers want both connections of FTP to share a TLS session, which .NET can do on Linux only if the server has a name.</summary>
    private static string GetHost(ServerProtocol protocol) => protocol.IsEncrypted() ? "localhost" : "127.0.0.1";

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>A certificate that the server made itself, as most of them at home and in companies have.</summary>
    public static X509Certificate2 CreateCertificate(string name)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

        // Windows can use the key only after it was saved once.
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    }

    private static (string Certificate, string Key) CreateFiles(string folder)
    {
        using var certificate = CreateCertificate("localhost");
        using var key = certificate.GetRSAPrivateKey()!;
        var paths = (Path.Combine(folder, "certificate.pem"), Path.Combine(folder, "key.pem"));
        File.WriteAllText(paths.Item1, certificate.ExportCertificatePem());
        File.WriteAllText(paths.Item2, key.ExportPkcs8PrivateKeyPem());
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(paths.Item2, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return paths;
    }
}
