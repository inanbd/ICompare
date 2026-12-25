using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using ICompare.Core.Servers;
using ICompare.Core.Settings;
using Microsoft.DevTunnels.Ssh;
using Microsoft.DevTunnels.Ssh.Algorithms;
using Microsoft.DevTunnels.Ssh.Events;
using Microsoft.DevTunnels.Ssh.Messages;
using Microsoft.DevTunnels.Ssh.Tcp;

namespace ICompare.Core.Tests.Servers;

/// <summary>An SFTP server on this computer that keeps its files in memory, and can cause trouble when it is told to.</summary>
internal sealed class TestServer : ITcpListenerFactory, IDisposable
{
    public const string User = "me";
    public const string Password = "sesame";

    /// <summary>For real servers. Nextcloud and MinIO accept no simple ones.</summary>
    public const string StrongPassword = "sesame-9-Kiwi";
    public const string Home = "/home/me";

    private static readonly SshSessionConfiguration Configuration = CreateConfiguration();

    private readonly List<SshSession> _sessions = [];
    private SshServer? _server;

    public TestServer()
    {
        Key = CreateKey();
        Files.CreateFolder(Home);
        Start(0);
    }

    public TestTree Files { get; } = new();

    public int Port { get; private set; }

    /// <summary>The key that the server shows. Takes effect with <see cref="Restart"/>.</summary>
    public IKeyPair Key { get; set; }

    /// <summary>The key that the user can sign in with instead of the password.</summary>
    public IKeyPair? UserKey { get; set; }

    /// <summary>Ask for this code after the password, or never if it is null.</summary>
    public string? Code { get; set; }

    /// <summary>True if the server can replace a file in one step.</summary>
    public bool OffersSwap { get; set; } = true;

    /// <summary>How long every answer takes.</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>Gets every request with its path. Returns the number of an error, or 0 to go on.</summary>
    public Func<Request, string, uint>? Intercept { get; set; }

    /// <summary>How many times someone tried to sign in, and how many times that worked.</summary>
    public int Attempts { get; private set; }

    public int SignIns { get; private set; }

    public string Address => $"sftp://{User}@127.0.0.1:{Port}";

    public enum Request : byte
    {
        Open = 3, Close, Read, Write, ReadLinkDetails, ReadHandleDetails, SetDetails, SetHandleDetails, OpenFolder, ReadFolder,
        Delete, CreateFolder, DeleteFolder, Resolve, ReadDetails, Rename, ReadLink, Extended = 200,
    }

    public IKeyPair CreateKey() => Configuration.PublicKeyAlgorithms.OfType<Rsa>().First().GenerateKeyPair();

    /// <summary>Settings that belong only to one test, together with someone who answers the questions.</summary>
    public static TestUser UseSettings(string folder)
    {
        var user = new TestUser();
        ServerPool.Book = new ServerBook(new SettingsFile(Path.Combine(folder, "settings.json")), user);
        ServerPool.SignIn = user;
        return user;
    }

    /// <summary>Cuts all connections without a word, as when a cable is unplugged.</summary>
    public void Drop()
    {
        SshSession[] sessions;
        lock (_sessions)
        {
            sessions = [.. _sessions];
            _sessions.Clear();
        }

        foreach (var session in sessions) session.Dispose();
    }

    public void Restart()
    {
        Stop();
        Start(Port);
    }

    public void Stop()
    {
        _server?.Dispose();
        _server = null;
        Drop();
    }

    public void Dispose()
    {
        Stop();
        ServerPool.Disconnect(new ServerAddress(User, "127.0.0.1", Port));
    }

    Task<TcpListener> ITcpListenerFactory.CreateTcpListenerAsync(
        int? remotePort, IPAddress localIPAddress, int localPort, bool canChangeLocalPort, TraceSource trace, CancellationToken cancellation)
    {
        var listener = new TcpListener(localIPAddress, localPort);
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return Task.FromResult(listener);
    }

    private static SshSessionConfiguration CreateConfiguration()
    {
        var configuration = new SshSessionConfiguration { MaxClientAuthenticationAttempts = 6 };
        configuration.AuthenticationMethods.Clear();
        foreach (string method in new[] { AuthenticationMethods.PublicKey, AuthenticationMethods.Password, AuthenticationMethods.KeyboardInteractive }) configuration.AuthenticationMethods.Add(method);
        return configuration;
    }

    private void Start(int port)
    {
        _server = new SshServer(Configuration, new TraceSource("test", SourceLevels.Off)) { TcpListenerFactory = this, Credentials = new[] { Key } };
        _server.SessionOpened += (_, session) =>
        {
            lock (_sessions) _sessions.Add(session);
        };
        _server.SessionAuthenticating += (_, e) => e.AuthenticationTask = Task.FromResult(Authenticate(e) ? new ClaimsPrincipal() : null);
        _server.ChannelRequest += (channel, e) =>
        {
            e.IsAuthorized = e.RequestType == "subsystem";
            if (e.IsAuthorized) _ = new Channel(this, (SshChannel)channel!);
        };
        _ = _server.AcceptSessionsAsync(port, IPAddress.Loopback);
    }

    private bool Authenticate(SshAuthenticatingEventArgs e)
    {
        switch (e.AuthenticationType)
        {
            case SshAuthenticationType.ClientPublicKeyQuery:
                return IsUserKey(e);
            case SshAuthenticationType.ClientPublicKey:
                return Count(e.Username == User && IsUserKey(e));
            case SshAuthenticationType.ClientPassword:
                return Count(e.Username == User && e.Password == Password && Code is null);
            case SshAuthenticationType.ClientInteractive when Code is null:
                return false;
            case SshAuthenticationType.ClientInteractive when e.InfoResponse is null:
                e.InfoRequest = new AuthenticationInfoRequestMessage("") { Prompts = { ("Password: ", false) } };
                return false;
            case SshAuthenticationType.ClientInteractive when e.InfoResponse.Responses.Contains(Password):
                e.InfoRequest = new AuthenticationInfoRequestMessage("Two steps") { Instruction = "Look at your phone.", Prompts = { ("Code: ", true) } };
                return false;
            case SshAuthenticationType.ClientInteractive:
                return Count(e.InfoResponse.Responses.Contains(Code));
            default:
                return false;
        }

        bool Count(bool isValid)
        {
            Attempts++;
            if (isValid) SignIns++;
            return isValid;
        }
    }

    private bool IsUserKey(SshAuthenticatingEventArgs e) =>
        UserKey is not null && e.PublicKey is not null && e.PublicKey.GetPublicKeyBytes().Span.SequenceEqual(UserKey.GetPublicKeyBytes().Span);

    /// <summary>One conversation in version 3 of SFTP.</summary>
    private sealed class Channel
    {
        private readonly TestServer _server;
        private readonly SshChannel _channel;
        private readonly MemoryStream _received = new();
        private readonly Dictionary<uint, (TestTree.Node Node, string Path, Queue<string>? Names)> _handles = [];
        private uint _lastHandle;

        public Channel(TestServer server, SshChannel channel)
        {
            (_server, _channel) = (server, channel);
            channel.DataReceived += (_, data) =>
            {
                Receive(data.Span);
                channel.AdjustWindow((uint)data.Count);
            };
        }

        private void Receive(ReadOnlySpan<byte> data)
        {
            _received.Write(data);
            var bytes = _received.GetBuffer().AsSpan(0, (int)_received.Length);
            int start = 0;
            while (bytes.Length - start >= 4 && BinaryPrimitives.ReadInt32BigEndian(bytes[start..]) is var length && bytes.Length - start - 4 >= length)
            {
                var answer = Handle(new Reader(bytes.Slice(start + 4, length).ToArray()));
                _ = SendAsync(answer.ToArray());
                start += 4 + length;
            }

            byte[] rest = bytes[start..].ToArray();
            _received.SetLength(0);
            _received.Write(rest);
        }

        private async Task SendAsync(byte[] answer)
        {
            try
            {
                if (_server.Delay > TimeSpan.Zero) await Task.Delay(_server.Delay);
                await _channel.SendAsync(Microsoft.DevTunnels.Ssh.Buffer.From(answer), CancellationToken.None);
            }
            catch (Exception e) when (e is ObjectDisposedException or SshChannelException or SshConnectionException)
            {
                // The client is gone.
            }
        }

        private Writer Handle(Reader reader)
        {
            byte type = reader.ReadByte();
            if (type == 1)
            {
                var version = new Writer(2).Write(3u);
                if (_server.OffersSwap) version.Write("posix-rename@openssh.com").Write("1");
                return version;
            }

            uint id = reader.ReadUInt32();
            lock (_server.Files) return Answer((Request)type, id, reader);
        }

        private Writer Answer(Request type, uint id, Reader reader)
        {
            const uint noSuchFile = 2, denied = 3, failure = 4, unsupported = 8;
            var files = _server.Files;
            string path = "";
            (TestTree.Node Node, string Path, Queue<string>? Names) open = (null!, "", null);
            if (type is Request.Close or Request.Read or Request.Write or Request.ReadHandleDetails or Request.SetHandleDetails or Request.ReadFolder)
            {
                uint handle = BinaryPrimitives.ReadUInt32BigEndian(reader.ReadBytes());
                if (!_handles.TryGetValue(handle, out open)) return Status(failure);
                path = open.Path;
                if (type == Request.Close) _handles.Remove(handle);
            }
            else if (type != Request.Extended)
            {
                path = reader.ReadString();
                if (!path.StartsWith('/')) path = $"{Home}/{path}";
                if (path.EndsWith("/.", StringComparison.Ordinal)) path = path[..^2];
            }

            if (_server.Intercept?.Invoke(type, path) is > 0 and var error) return Status(error);
            var parent = files.FindParent(path, out string name);
            var item = files.Find(path, false);
            switch (type)
            {
                case Request.Close:
                    return Status(0);

                case Request.Open:
                    uint flags = reader.ReadUInt32();
                    var node = files.Find(path, true);
                    if ((flags & 0x08) == 0 && node is null) return Status(noSuchFile);
                    if ((flags & 0x20) != 0 && node is not null) return Status(failure);
                    if (parent is null || node?.Kind == TestTree.FolderKind) return Status(failure);
                    if (node is null) parent.Children[name] = node = new TestTree.Node(TestTree.FileKind | (reader.ReadMode() ?? 0x1B6) & ~0x12u); // The usual umask 022.
                    else if ((node.Mode & 0x100) == 0) return Status(denied);
                    if ((flags & 0x10) != 0) node.Contents = [];
                    return Open(node, null);

                case Request.Read:
                    long offset = reader.ReadInt64();
                    int count = (int)Math.Min(reader.ReadUInt32(), open.Node.Contents.Length - offset);
                    return count <= 0 ? Status(1) : new Writer(103).Write(id).Write(open.Node.Contents.AsSpan((int)offset, count));

                case Request.Write:
                    int start = (int)reader.ReadInt64();
                    byte[] data = reader.ReadBytes();
                    var contents = open.Node.Contents;
                    if (contents.Length < start + data.Length) Array.Resize(ref contents, start + data.Length);
                    data.CopyTo(contents, start);
                    open.Node.Contents = contents;
                    open.Node.Modified = TestTree.ToSeconds(DateTime.UtcNow);
                    return Status(0);

                case Request.ReadDetails or Request.ReadLinkDetails:
                    return files.Find(path, type == Request.ReadDetails) is { } found ? new Writer(105).Write(id).WriteDetails(found) : Status(noSuchFile);

                case Request.ReadHandleDetails:
                    return new Writer(105).Write(id).WriteDetails(open.Node);

                case Request.SetDetails or Request.SetHandleDetails:
                    var changed = type == Request.SetHandleDetails ? open.Node : files.Find(path, true);
                    if (changed is null) return Status(noSuchFile);
                    reader.ReadDetails(changed);
                    return Status(0);

                case Request.OpenFolder:
                    return files.Find(path, true) switch
                    {
                        null => Status(noSuchFile),
                        { Kind: not TestTree.FolderKind } => Status(failure),
                        { } folder when (folder.Mode & 0x100) == 0 => Status(denied),
                        { } folder => Open(folder, new Queue<string>([".", "..", .. folder.Children.Keys])),
                    };

                case Request.ReadFolder:
                    var names = new List<string>();
                    while (names.Count < 100 && open.Names!.TryDequeue(out string? next)) names.Add(next);
                    if (names.Count == 0) return Status(1);
                    var list = new Writer(104).Write(id).Write((uint)names.Count);
                    foreach (string child in names) list.Write(child).Write("").WriteDetails(open.Node.Children.GetValueOrDefault(child) ?? open.Node);
                    return list;

                case Request.Delete:
                    if (item is null) return Status(noSuchFile);
                    if (item.Kind == TestTree.FolderKind) return Status(failure);
                    parent!.Children.Remove(name);
                    return Status(0);

                case Request.CreateFolder:
                    if (parent is null) return Status(noSuchFile);
                    if (!parent.Children.TryAdd(name, new TestTree.Node(TestTree.FolderKind | 0x1ED))) return Status(failure);
                    return Status(0);

                case Request.DeleteFolder:
                    if (item is null) return Status(noSuchFile);
                    if (item.Kind != TestTree.FolderKind || item.Children.Count > 0) return Status(failure);
                    parent!.Children.Remove(name);
                    return Status(0);

                case Request.Resolve:
                    return new Writer(104).Write(id).Write(1u).Write(files.Resolve(path)).Write("").Write(0u);

                case Request.ReadLink:
                    return item?.Kind == TestTree.LinkKind
                        ? new Writer(104).Write(id).Write(1u).Write(item.Contents).Write("").Write(0u)
                        : Status(failure);

                case Request.Rename:
                    return Status(Rename(path, reader.ReadString(), false));

                case Request.Extended when reader.ReadString() == "posix-rename@openssh.com" && _server.OffersSwap:
                    string from = reader.ReadString(), to = reader.ReadString();
                    return Status(_server.Intercept?.Invoke(type, to) is > 0 and var refused ? refused : Rename(from, to, true));

                default:
                    return Status(unsupported);
            }

            Writer Open(TestTree.Node node, Queue<string>? names)
            {
                _handles[++_lastHandle] = (node, path, names);
                byte[] handle = new byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(handle, _lastHandle);
                return new Writer(102).Write(id).Write(handle);
            }

            Writer Status(uint code) => new Writer(101).Write(id).Write(code).Write("").Write("");

            uint Rename(string from, string to, bool replaces)
            {
                if (files.FindParent(from, out string oldName) is not { } oldFolder || !oldFolder.Children.TryGetValue(oldName, out var moved)) return noSuchFile;
                if (files.FindParent(to, out string newName) is not { } newFolder) return noSuchFile;
                if (!replaces && newFolder.Children.ContainsKey(newName)) return failure;
                oldFolder.Children.Remove(oldName);
                newFolder.Children[newName] = moved;
                return 0;
            }
        }
    }

    private sealed class Reader(byte[] bytes)
    {
        private int _position;

        public byte ReadByte() => bytes[_position++];

        public uint ReadUInt32() => BinaryPrimitives.ReadUInt32BigEndian(Take(4));

        public long ReadInt64() => BinaryPrimitives.ReadInt64BigEndian(Take(8));

        public byte[] ReadBytes() => Take((int)ReadUInt32()).ToArray();

        public string ReadString() => Encoding.UTF8.GetString(ReadBytes());

        public uint? ReadMode()
        {
            var node = new TestTree.Node(uint.MaxValue);
            ReadDetails(node);
            return node.Mode == uint.MaxValue ? null : node.Mode & 0xFFF;
        }

        public void ReadDetails(TestTree.Node node)
        {
            uint flags = ReadUInt32();
            if ((flags & 1) != 0) node.Contents = node.Contents[..(int)ReadInt64()];
            if ((flags & 2) != 0) Take(8);
            if ((flags & 4) != 0) node.Mode = node.Kind | (ReadUInt32() & 0xFFF);
            if ((flags & 8) == 0) return;
            Take(4);
            node.Modified = ReadUInt32();
        }

        private Span<byte> Take(int count)
        {
            _position += count;
            return bytes.AsSpan(_position - count, count);
        }
    }

    private sealed class Writer
    {
        private readonly MemoryStream _stream = new();

        public Writer(byte type)
        {
            _stream.Position = 4;
            _stream.WriteByte(type);
        }

        public Writer Write(uint value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
            _stream.Write(bytes);
            return this;
        }

        public Writer Write(ReadOnlySpan<byte> bytes)
        {
            Write((uint)bytes.Length);
            _stream.Write(bytes);
            return this;
        }

        public Writer Write(string text) => Write(Encoding.UTF8.GetBytes(text));

        public Writer WriteDetails(TestTree.Node node) =>
            Write(1u | 2 | 4 | 8).Write(0u).Write((uint)node.Contents.Length).Write(1000u).Write(1000u).Write(node.Mode).Write(node.Modified).Write(node.Modified);

        public byte[] ToArray()
        {
            byte[] bytes = _stream.ToArray();
            BinaryPrimitives.WriteInt32BigEndian(bytes, bytes.Length - 4);
            return bytes;
        }
    }
}

/// <summary>Answers questions about signing in, and counts them. Also keeps passwords.</summary>
internal sealed class TestUser : ISignIn, IPasswordStore
{
    /// <summary>What to answer. By default, the right user and password.</summary>
    public Func<SignInRequest, ServerLogin?> Login { get; set; } = _ => new ServerLogin(TestServer.User, TestServer.Password);

    public Func<ServerIdentity, bool> Trust { get; set; } = _ => true;

    public Func<ServerQuestion, string?> Reply { get; set; } = _ => null;

    public List<SignInRequest> Requests { get; } = [];

    public List<ServerIdentity> Identities { get; } = [];

    public List<ServerQuestion> Questions { get; } = [];

    public Dictionary<string, string> Passwords { get; } = [];

    public ServerLogin? GetLogin(SignInRequest request)
    {
        Requests.Add(request);
        return Requests.Count < 10 ? Login(request) : throw new InvalidOperationException("Asked again and again: " + request.Problem);
    }

    public bool Trusts(ServerIdentity identity)
    {
        Identities.Add(identity);
        return Trust(identity);
    }

    public string? Answer(ServerQuestion question)
    {
        Questions.Add(question);
        return Reply(question);
    }

    /// <summary>How many times someone looked for a password that was remembered.</summary>
    public int Reads { get; private set; }

    public string? Read(string server)
    {
        Reads++;
        return Passwords.GetValueOrDefault(server);
    }

    public void Write(string server, string user, string password) => Passwords[server] = password;

    public void Delete(string server) => Passwords.Remove(server);
}
