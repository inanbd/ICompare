using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using ICompare.Core.Servers;

namespace ICompare.Core.Tests.Servers;

/// <summary>An FTP server on this computer that keeps its files in memory, and can cause trouble when it is told to.</summary>
internal sealed class TestFtpServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly List<Socket> _sockets = [];
    private volatile bool _isStopped;
    private int _open;

    public TestFtpServer(Kind style = Kind.Modern)
    {
        Style = style;
        Files.CreateFolder("/home");
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        new Thread(Listen) { IsBackground = true }.Start();
    }

    public enum Kind
    {
        /// <summary>Has all commands that make life easier.</summary>
        Modern,

        /// <summary>Lists files like "ls -l", and gives them the date of their arrival.</summary>
        Unix,

        /// <summary>Lists files like "dir", and never replaces one by renaming another.</summary>
        Windows,
    }

    public Kind Style { get; }

    public TestTree Files { get; } = new();

    public int Port { get; }

    /// <summary>What to encrypt with, or null if the server does not know about that.</summary>
    public X509Certificate2? Certificate { get; set; }

    /// <summary>True to accept nobody who does not encrypt.</summary>
    public bool NeedsTls { get; set; }

    public int MaxConnections { get; set; } = int.MaxValue;

    /// <summary>Gets every command. Returns an answer to send instead of the usual one, or null to go on.</summary>
    public Func<string, string?>? Intercept { get; set; }

    /// <summary>All commands that arrived.</summary>
    public List<string> Commands { get; } = [];

    public int SignIns { get; private set; }

    /// <summary>The most connections that were open at the same time.</summary>
    public int MostOpen { get; private set; }

    public ServerAddress Address => new(TestServer.User, Certificate is null ? "127.0.0.1" : "localhost", Port, Certificate is null ? ServerProtocol.Ftp : ServerProtocol.Ftps);

    /// <summary>Cuts all connections without a word, as when a cable is unplugged.</summary>
    public void Drop()
    {
        lock (_sockets)
        {
            foreach (var socket in _sockets) socket.Dispose();
            _sockets.Clear();
        }
    }

    public void Dispose()
    {
        _isStopped = true;
        _listener.Stop();
        Drop();
        foreach (var protocol in new[] { ServerProtocol.Ftp, ServerProtocol.Ftps }) ServerPool.Disconnect(Address with { Protocol = protocol });
    }

    private void Listen()
    {
        while (!_isStopped)
        {
            try
            {
                var socket = _listener.AcceptSocket();
                socket.NoDelay = true;
                lock (_sockets) _sockets.Add(socket);
                new Thread(() => Serve(socket)) { IsBackground = true }.Start();
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
        }
    }

    private void Serve(Socket socket)
    {
        int open = Interlocked.Increment(ref _open);
        try
        {
            if (open > MaxConnections)
            {
                socket.Send("421 Too many connections from this address.\r\n"u8);
                return;
            }

            lock (Commands) MostOpen = Math.Max(MostOpen, open);
            new Session(this, socket).Run();
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or System.Security.Authentication.AuthenticationException)
        {
            // Somebody has closed the connection.
        }
        finally
        {
            Interlocked.Decrement(ref _open);
            socket.Dispose();
        }
    }

    /// <summary>One connection with its commands.</summary>
    private sealed class Session(TestFtpServer server, Socket socket)
    {
        private Stream _stream = new NetworkStream(socket);
        private string _folder = "/home";
        private string _user = "", _from = "";
        private bool _isSignedIn, _isProtected;
        private long _offset;
        private TcpListener? _passive;

        private TestTree Files => server.Files;

        public void Run()
        {
            Reply("220-Hello", " 220 this is not the end", "220 Ready");
            while (ReadLine() is { } line)
            {
                lock (server.Commands) server.Commands.Add(line);
                string command = line.Split(' ')[0].ToUpperInvariant(), rest = line.Length > command.Length ? line[(command.Length + 1)..] : "";
                if (server.Intercept?.Invoke(line) is { } answer)
                {
                    Reply(answer);
                    continue;
                }

                if (command == "QUIT") return;
                Handle(command, rest);
            }
        }

        private void Handle(string command, string rest)
        {
            bool isModern = server.Style == Kind.Modern;
            string path = ToPath(rest);
            if (!_isSignedIn && command is not ("USER" or "PASS" or "AUTH" or "PBSZ" or "PROT" or "FEAT"))
            {
                Reply("530 Please sign in.");
                return;
            }

            switch (command)
            {
                case "AUTH" when server.Certificate is not null:
                    Reply("234 Go ahead");
                    _stream = Encrypt(_stream);
                    break;
                case "USER":
                    if (server.NeedsTls && _stream is not SslStream)
                    {
                        Reply("530 Only TLS connections are allowed.");
                        break;
                    }

                    _user = rest;
                    Reply("331 Password?");
                    break;
                case "PASS":
                    _isSignedIn = (_user, rest) is (TestServer.User, TestServer.Password or TestServer.StrongPassword) or ("anonymous", _);
                    if (_isSignedIn) lock (server.Commands) server.SignIns++;
                    Reply(_isSignedIn ? "230 Welcome" : "530 Login incorrect.");
                    break;
                case "PBSZ":
                    Reply("200 OK");
                    break;
                case "PROT":
                    _isProtected = rest == "P";
                    Reply("200 OK");
                    break;
                case "FEAT" when isModern:
                    Reply("211-Features:", " MLST type*;size*;modify*;UNIX.mode*;", " MFMT", " UTF8", " REST STREAM", "211 End");
                    break;
                case "FEAT" when server.Style == Kind.Windows:
                    Reply("211-Extended features supported:", " UTF8", " SIZE", " MDTM", " REST STREAM", "211 END");
                    break;
                case "OPTS" or "TYPE" or "NOOP":
                    Reply("200 OK");
                    break;
                case "SYST":
                    Reply(server.Style == Kind.Windows ? "215 Windows_NT" : "215 UNIX Type: L8");
                    break;
                case "PWD":
                    Reply($"257 \"{_folder}\" is the current directory");
                    break;
                case "CWD":
                    WithItem(path, true, node =>
                    {
                        if (node.Kind == TestTree.FolderKind) _folder = path;
                        Reply(node.Kind == TestTree.FolderKind ? "250 OK" : "550 Not a directory");
                    });
                    break;
                case "EPSV" when server.Style != Kind.Windows:
                    Reply($"229 Entering Extended Passive Mode (|||{OpenPassive()}|)");
                    break;
                case "PASV":
                    int port = OpenPassive();
                    Reply($"227 Entering Passive Mode (10,0,0,1,{port / 256},{port % 256})."); // As if it was behind a router.
                    break;
                case "SIZE":
                    WithItem(path, true, node => Reply(node.Kind == TestTree.FileKind ? $"213 {node.Contents.Length}" : "550 Not a file"));
                    break;
                case "MDTM":
                    WithItem(path, true, node => Reply(node.Kind == TestTree.FileKind ? $"213 {ToTime(node)}" : "550 Not a file"));
                    break;
                case "MFMT" when isModern:
                    string[] parts = rest.Split(' ', 2);
                    WithItem(ToPath(parts[1]), true, node =>
                    {
                        node.Modified = TestTree.ToSeconds(DateTime.ParseExact(parts[0], "yyyyMMddHHmmss", CultureInfo.InvariantCulture));
                        Reply($"213 Modify={parts[0]}; {parts[1]}");
                    });
                    break;
                case "MLST" when isModern:
                    WithItem(path, false, node => Reply("250-Listing", " " + Describe(node, path), "250 End"));
                    break;
                case "MLSD" when isModern:
                    SendList(path, node => node.Children.Select(child => Describe(child.Value, child.Key)).Prepend("type=cdir;modify=20240101000000; .").Prepend("type=pdir;modify=20240101000000; .."));
                    break;
                case "LIST":
                    SendList(_folder, node => server.Style == Kind.Windows
                        ? node.Children.Select(child => DescribeForWindows(child.Value, child.Key))
                        : node.Children.Select(child => DescribeForUnix(child.Value, child.Key)).Prepend("drwxr-xr-x 2 me me 4096 Jan  1  2024 .").Prepend("total 12"));
                    break;
                case "REST":
                    _offset = long.Parse(rest, CultureInfo.InvariantCulture);
                    Reply($"350 Restarting at {rest}");
                    break;
                case "RETR":
                    long offset = _offset;
                    _offset = 0;
                    WithItem(path, true, node =>
                    {
                        if (node.Kind == TestTree.FileKind) Transfer($"150 Opening connection for {rest} ({node.Contents.Length} bytes).", stream => stream.Write(node.Contents.AsSpan((int)offset)));
                        else Reply("550 Not a plain file.");
                    });
                    break;
                case "STOR":
                    if (InFiles(() => Files.FindParent(path, out _)) is null) Reply("553 Could not create file.");
                    else Transfer("150 Go ahead", stream => Receive(stream, path));
                    break;
                case "RNFR":
                    _from = path;
                    WithItem(path, false, _ => Reply("350 Ready for the new name"));
                    break;
                case "RNTO":
                    Rename(path);
                    break;
                case "DELE":
                    WithItem(path, false, node => ChangeIf(node.Kind != TestTree.FolderKind, () => Files.Delete(path)));
                    break;
                case "RMD":
                    WithItem(path, false, node => ChangeIf(node.Kind == TestTree.FolderKind && node.Children.Count == 0, () => Files.Delete(path)));
                    break;
                case "MKD":
                    ChangeIf(InFiles(() => Files.Find(path, false) is null && Files.FindParent(path, out _) is not null), () => Files.CreateFolder(path));
                    break;
                case "SITE" when rest.StartsWith("CHMOD ", StringComparison.Ordinal) && server.Style != Kind.Windows:
                    string[] change = rest.Split(' ', 3);
                    WithItem(ToPath(change[2]), true, node =>
                    {
                        node.Mode = node.Kind | Convert.ToUInt32(change[1], 8);
                        Reply("200 OK");
                    });
                    break;
                default:
                    Reply("500 Unknown command.");
                    break;
            }
        }

        private void Rename(string to)
        {
            bool isDone = InFiles(() =>
            {
                if (Files.Find(_from, false) is not { } node || Files.FindParent(to, out _) is null || (server.Style == Kind.Windows && Files.Find(to, false) is not null)) return false;
                Files.Delete(_from);
                Files.Add(to, node);
                return true;
            });
            Reply(isDone ? "250 OK" : "550 Cannot create a file when that file already exists.");
        }

        private void ChangeIf(bool isPossible, Action change)
        {
            if (isPossible) lock (Files) change();
            Reply(isPossible ? "250 OK" : "550 Operation failed.");
        }

        private T InFiles<T>(Func<T> question)
        {
            lock (Files) return question();
        }

        private void WithItem(string path, bool followsLinks, Action<TestTree.Node> action)
        {
            if (InFiles(() => Files.Find(path, followsLinks)) is { } node) action(node);
            else Reply(server.Style == Kind.Windows ? "550 The system cannot find the file specified. " : "550 No such file or directory");
        }

        private void SendList(string path, Func<TestTree.Node, IEnumerable<string>> describe) => WithItem(path, true, node =>
        {
            if ((node.Mode & 0x1FF) == 0) Reply("550 Permission denied.");
            else Transfer("150 Here it comes", stream => stream.Write(Encoding.UTF8.GetBytes(string.Concat(InFiles(() => describe(node).ToList()).Select(line => line + "\r\n")))));
        });

        private void Receive(Stream stream, string path)
        {
            var contents = new MemoryStream();
            stream.CopyTo(contents);
            lock (Files)
            {
                // A file that was there keeps its permissions.
                uint mode = Files.Find(path, true)?.Mode ?? (TestTree.FileKind | 0x1A4);
                Files.Add(path, new TestTree.Node(mode) { Contents = contents.ToArray() });
            }
        }

        private void Transfer(string announcement, Action<Stream> action)
        {
            Reply(announcement);
            using (var data = _passive!.AcceptSocket())
            {
                lock (server._sockets) server._sockets.Add(data);
                using Stream plain = new NetworkStream(data);
                using var stream = _isProtected ? Encrypt(plain) : plain;
                try
                {
                    action(stream);
                    if (stream is SslStream encrypted) encrypted.ShutdownAsync().Wait();
                }
                catch (IOException)
                {
                    Reply("426 Connection closed; transfer aborted.");
                    return;
                }
            }

            _passive.Stop();
            Reply("226 Transfer complete.");
        }

        private int OpenPassive()
        {
            _passive?.Stop();
            _passive = new TcpListener(IPAddress.Loopback, 0);
            _passive.Start();
            return ((IPEndPoint)_passive.LocalEndpoint).Port;
        }

        private SslStream Encrypt(Stream inner)
        {
            var stream = new SslStream(inner);
            stream.AuthenticateAsServer(server.Certificate!);
            return stream;
        }

        private string ToPath(string text) => ServerPath.Normalize(text.StartsWith('/') ? text : $"{_folder}/{text}");

        private void Reply(params string[] lines) => _stream.Write(Encoding.UTF8.GetBytes(string.Concat(lines.Select(line => line + "\r\n"))));

        private string? ReadLine()
        {
            var line = new List<byte>();
            while (true)
            {
                int next = _stream.ReadByte();
                if (next < 0) return null;
                if (next == '\n') return Encoding.UTF8.GetString([.. line]).TrimEnd('\r');
                line.Add((byte)next);
            }
        }

        private static DateTime ToDate(TestTree.Node node) => DateTimeOffset.FromUnixTimeSeconds(node.Modified).UtcDateTime;

        private static string ToTime(TestTree.Node node) => ToDate(node).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);

        private static string Describe(TestTree.Node node, string name)
        {
            string type = node.Kind switch
            {
                TestTree.FolderKind => "dir", TestTree.LinkKind => "OS.unix=slink:" + Encoding.UTF8.GetString(node.Contents), TestTree.FileKind => "file", _ => "OS.unix=socket",
            };
            return $"type={type};size={node.Contents.Length};modify={ToTime(node)};UNIX.mode=0{Convert.ToString(node.Mode & 0xFFF, 8)}; {name}";
        }

        private static string DescribeForUnix(TestTree.Node node, string name)
        {
            char kind = node.Kind switch { TestTree.FolderKind => 'd', TestTree.LinkKind => 'l', TestTree.FileKind => '-', _ => 'p' };
            string letters = string.Concat(Enumerable.Range(0, 9).Select(i => (node.Mode & (0x100u >> i)) != 0 ? "rwx"[i % 3] : '-'));
            string date = ToDate(node).ToString(ToDate(node) > DateTime.UtcNow.AddMonths(-6) ? "MMM dd HH:mm" : "MMM dd  yyyy", CultureInfo.InvariantCulture);
            string target = kind == 'l' ? " -> " + Encoding.UTF8.GetString(node.Contents) : "";
            return $"{kind}{letters}    1 1000     users    {node.Contents.Length,8} {date} {name}{target}";
        }

        private static string DescribeForWindows(TestTree.Node node, string name) =>
            $"{ToDate(node).ToString("MM-dd-yy  hh:mmtt", CultureInfo.InvariantCulture)}       {(node.Kind == TestTree.FolderKind ? "<DIR>         " : $"{node.Contents.Length,14}")} {name}";
    }
}
