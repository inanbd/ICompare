using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;

namespace ICompare.Core.Servers;

/// <summary>What an FTP server answers.</summary>
/// <param name="Lines">The text of the answer without the number.</param>
internal sealed record FtpReply(int Code, IReadOnlyList<string> Lines)
{
    public string Text => string.Join(' ', Lines.Where(line => line.Length > 0)).Trim();

    /// <summary>True if the command has been carried out.</summary>
    public bool IsOk => Code is >= 200 and < 300;

    /// <summary>True if the server does not know the command, or does not want to know it.</summary>
    public bool IsUnknown => Code is 500 or 501 or 502 or 504;
}

/// <summary>Thrown when an FTP server refuses a command. The connection can still be used.</summary>
internal sealed class FtpException(FtpReply reply) : IOException(reply.Text)
{
    public FtpReply Reply => reply;
}

/// <summary>Thrown when an FTP server has enough connections already.</summary>
internal sealed class TooManyConnectionsException(string message) : IOException(message);

/// <summary>Thrown when an FTP server says nothing, although it should start.</summary>
internal sealed class NoGreetingException() : IOException("The server does not say anything.");

/// <summary>
/// One connection to an FTP server. It can do only one thing at a time: a command, or a list or file that arrives over
/// a second connection.
/// </summary>
internal sealed partial class FtpSession : IDisposable
{
    private const int MaxLine = 64 * 1024;

    /// <summary>How many commands are sent without waiting for the answers. More could fill the buffers on the way.</summary>
    private const int MaxPending = 32;

    /// <summary>How many milliseconds to wait for something that is not so important.</summary>
    private const int ShortTimeout = 5000;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(60);

    private readonly ServerAddress _address;
    private readonly SslClientAuthenticationOptions _tls;
    private readonly Socket _control;
    private readonly IPEndPoint _server;
    private readonly byte[] _buffer = new byte[4096];
    private readonly byte[] _rest = new byte[4096];
    private Stream _stream;
    private int _offset;
    private int _count;
    private Socket? _data;
    private bool _usesPlainPassive;
    private long _lastUsed = Stopwatch.GetTimestamp();

    private FtpSession(ServerAddress address, SslClientAuthenticationOptions tls, Socket control)
    {
        (_address, _tls, _control, _server) = (address, tls, control, (IPEndPoint)control.RemoteEndPoint!);

        // The socket can do both, and says ::ffff:1.2.3.4 then. But Windows does not connect a new one to that.
        if (_server.Address.IsIPv4MappedToIPv6) _server = new IPEndPoint(_server.Address.MapToIPv4(), _server.Port);
        _stream = new NetworkStream(control, ownsSocket: true);
    }

    /// <summary>What the server can do beyond the basics, in upper case.</summary>
    public IReadOnlySet<string> Features { get; private set; } = new HashSet<string>();

    /// <summary>What the server said last.</summary>
    public FtpReply LastReply { get; private set; } = new(0, []);

    /// <summary>True if the connection was closed or cannot be used any more.</summary>
    public bool IsBroken { get; private set; }

    /// <summary>True if this was used before. Then the server may have closed it since.</summary>
    public bool WasIdle { get; set; }

    /// <summary>Connects and signs in.</summary>
    /// <param name="tls">How to encrypt. Both connections use it, which lets the second one continue the TLS session of the first.</param>
    /// <param name="isImplicit">True to start with encryption instead of asking for it.</param>
    /// <param name="isSlow">True if it is known that the server needs a long time for its first words.</param>
    /// <exception cref="NoGreetingException">The server says nothing.</exception>
    /// <exception cref="SignInException">The server does not accept the user.</exception>
    /// <exception cref="TooManyConnectionsException">The server has enough connections already.</exception>
    /// <exception cref="AuthenticationException">The certificate was refused.</exception>
    public static FtpSession Open(
        ServerAddress address, ServerLogin login, SslClientAuthenticationOptions tls, bool isImplicit, bool isSlow, CancellationToken cancellationToken)
    {
        var session = new FtpSession(address, tls, Connect(new DnsEndPoint(address.Host, address.Port), ConnectTimeout, cancellationToken));
        try
        {
            using (cancellationToken.Register(session.Abort)) session.SignIn(login, isImplicit, isSlow);
            return session;
        }
        catch
        {
            session.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    /// <summary>Returns true if the server speaks TLS from the first moment.</summary>
    public static bool ExpectsTls(ServerAddress address, CancellationToken cancellationToken)
    {
        // Whether the certificate is the right one will be checked when it matters. Nothing secret is sent here.
        var tls = new SslClientAuthenticationOptions { TargetHost = address.Host, RemoteCertificateValidationCallback = (_, _, _, _) => true };
        try
        {
            using var socket = Connect(new DnsEndPoint(address.Host, address.Port), ConnectTimeout, cancellationToken);
            socket.ReceiveTimeout = ShortTimeout;
            using var stream = new SslStream(new NetworkStream(socket));
            stream.AuthenticateAsClient(tls);
            return true;
        }
        catch (Exception e) when (e is IOException or AuthenticationException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        IsBroken = true;
        CloseData();
        _stream.Dispose();
    }

    /// <summary>Stops whatever another thread is doing with this. After that it cannot be used any more.</summary>
    public void Abort()
    {
        IsBroken = true;
        _data?.Dispose();
        _control.Dispose();
    }

    /// <summary>False if the server has closed the connection, which it does after some minutes without a command.</summary>
    public bool IsAlive()
    {
        if (IsBroken) return false;
        if (Stopwatch.GetElapsedTime(_lastUsed) < TimeSpan.FromSeconds(10)) return true;
        try
        {
            return Send("NOOP").Code != 421;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Sends a command and returns whatever the server says.</summary>
    public FtpReply Send(string command) => SendAll([command])[0];

    /// <summary>Sends a command that has to work.</summary>
    /// <exception cref="FtpException">The server refuses.</exception>
    public FtpReply Do(string command) => Send(command) is { IsOk: true } reply ? reply : throw new FtpException(LastReply);

    /// <summary>Sends many commands without waiting for each answer, so that the way to the server matters only once.</summary>
    public FtpReply[] SendAll(IReadOnlyList<string> commands)
    {
        var replies = new FtpReply[commands.Count];
        for (int start = 0; start < commands.Count; start += MaxPending)
        {
            int count = Math.Min(MaxPending, commands.Count - start);
            var text = new StringBuilder();
            for (int i = 0; i < count; i++)
            {
                // A name with a line break would be another command for the server.
                if (commands[start + i].AsSpan().ContainsAny('\r', '\n', '\0')) throw new IOException("The name contains a line break, which FTP does not allow.");
                text.Append(commands[start + i]).Append("\r\n");
            }

            Guard(() => _stream.Write(Encoding.UTF8.GetBytes(text.ToString())));
            for (int i = 0; i < count; i++) replies[start + i] = ReadReply();
        }

        _lastUsed = Stopwatch.GetTimestamp();
        return replies;
    }

    /// <summary>Starts to receive a list or a file. <see cref="Finish"/> has to follow when everything has been read.</summary>
    /// <param name="offset">Where to start in the file.</param>
    public Stream StartDownload(string command, long offset = 0) => StartTransfer(command, offset);

    /// <summary>Starts to send a file. <see cref="FinishUpload"/> has to follow when everything has been written.</summary>
    public Stream StartUpload(string command) => StartTransfer(command, 0);

    public void FinishUpload(Stream data)
    {
        Guard(() =>
        {
            // Without a proper end, some servers think that the file is not complete.
            if (data is SslStream encrypted) encrypted.ShutdownAsync().GetAwaiter().GetResult();
            data.Flush();
            _data?.Shutdown(SocketShutdown.Send);
        });

        // The server sends a ticket for the next connection, which nobody would get without reading.
        if (data is SslStream)
        {
            try
            {
                data.ReadTimeout = ShortTimeout;
                while (data.Read(_rest) > 0) ;
            }
            catch (IOException)
            {
                // The answer below says whether the file has arrived.
            }
        }

        Finish();
    }

    /// <summary>Tries if the server accepts connections for data, and reads at least some of what it sends.</summary>
    public bool AcceptsData()
    {
        try
        {
            var data = StartDownload("LIST");
            for (int total = 0, count; ; total += count)
            {
                count = data.Read(_rest);
                if (count > 0 && total < 200_000) continue;
                if (count > 0) Abandon();
                else Finish();
                return true;
            }
        }
        catch (FtpException e)
        {
            return !IsBroken && e.Reply.Code is not (425 or 522 or 534); // Another problem has nothing to do with the connection.
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Closes the connection for data, and waits until the server confirms that everything went well.</summary>
    /// <exception cref="FtpException">Something went wrong.</exception>
    public void Finish()
    {
        CloseData();
        if (!ReadReply().IsOk) throw new FtpException(LastReply);
    }

    /// <summary>Gives up a transfer in the middle. The session can be used again if the server answers in time.</summary>
    public void Abandon()
    {
        CloseData();
        try
        {
            _control.ReceiveTimeout = ShortTimeout;
            ReadReply();
            _control.ReceiveTimeout = (int)AnswerTimeout.TotalMilliseconds;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException)
        {
            IsBroken = true;
        }
    }

    private void SignIn(ServerLogin login, bool isImplicit, bool isSlow)
    {
        if (isImplicit) _stream = Encrypt(_stream);
        else if (_address.Protocol == ServerProtocol.Ftps && !isSlow && !_control.Poll(ShortTimeout * 1000, SelectMode.SelectRead)) throw new NoGreetingException();
        var greeting = ReadReply();
        while (greeting.Code == 120) greeting = ReadReply(); // It will be ready soon.
        if (!greeting.IsOk) throw new IOException($"{_address.DisplayName} refuses the connection. {greeting.Text}".TrimEnd());

        if (_address.Protocol == ServerProtocol.Ftps && !isImplicit)
        {
            if (!Send("AUTH TLS").IsOk && !Send("AUTH SSL").IsOk) throw new IOException($"{_address.DisplayName} does not offer encryption. Its address would have to start with ftp:// then, but everybody on the way could read the password.");
            if (_offset < _count) throw new IOException($"{_address.DisplayName} did not follow the rules, so the connection was closed."); // Somebody could have put it there.
            _stream = Encrypt(_stream);
        }

        var reply = Send($"USER {login.User}");
        if (reply.Code is 331 or 332) reply = Send($"PASS {login.Password}");
        if (!reply.IsOk) throw ExplainRefusal(reply);

        if (_address.Protocol == ServerProtocol.Ftps)
        {
            Send("PBSZ 0");

            // Where everything is encrypted from the start, there can be nothing to choose.
            if (!Send("PROT P").IsOk && !isImplicit) throw new IOException($"{_address.DisplayName} does not encrypt files. {LastReply.Text}".TrimEnd());
        }

        var features = Send("FEAT");
        if (features.IsOk) Features = features.Lines.Skip(1).Select(line => line.Trim().ToUpperInvariant()).ToHashSet();
        if (Features.Contains("UTF8")) Send("OPTS UTF8 ON");
        Do("TYPE I");
    }

    private IOException ExplainRefusal(FtpReply reply)
    {
        string text = reply.Text;
        if (_address.Protocol == ServerProtocol.Ftp && WantsEncryption().IsMatch(text))
        {
            return new IOException($"{_address.DisplayName} accepts only encrypted connections. Its address has to start with ftps://.");
        }

        if (TooMany().IsMatch(text)) return new TooManyConnectionsException($"{_address.DisplayName} has too many connections. {text}");
        return reply.Code is 530 or 430 or 332 or 331 ? new SignInException($"{_address.DisplayName} does not accept this user name or password.")
            : new IOException($"{_address.DisplayName} refuses the connection. {text}".TrimEnd());
    }

    private SslStream Encrypt(Stream inner)
    {
        var encrypted = new SslStream(inner, leaveInnerStreamOpen: false);
        try
        {
            encrypted.AuthenticateAsClient(_tls);
            return encrypted;
        }
        catch
        {
            encrypted.Dispose();
            IsBroken = true;
            throw;
        }
    }

    private Stream StartTransfer(string command, long offset)
    {
        var data = ConnectData();
        try
        {
            if (offset > 0 && Send(string.Create(CultureInfo.InvariantCulture, $"REST {offset}")).Code != 350) throw new FtpException(LastReply);
            var reply = Send(command);
            if (reply.Code / 100 != 1) throw new FtpException(reply);
            _data = data;
            Stream stream = new NetworkStream(data, ownsSocket: true);
            return _address.Protocol == ServerProtocol.Ftps ? Guard(() => Encrypt(stream)) : stream;
        }
        catch
        {
            _data = null;
            data.Dispose();
            throw;
        }
    }

    /// <summary>Opens the second connection. The server says on which port it waits.</summary>
    private Socket ConnectData()
    {
        // Servers behind a router often tell an address that only works in their own network, so the known one is used.
        var server = _server;
        if (!_usesPlainPassive)
        {
            var reply = Send("EPSV");
            if (reply.Code == 229 && ExtendedPort().Match(reply.Text) is { Success: true } match)
            {
                try
                {
                    return Connect(new IPEndPoint(server.Address, int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture)), ConnectTimeout, default);
                }
                catch (IOException) when (server.AddressFamily == AddressFamily.InterNetwork)
                {
                    // Some firewalls understand only the older command.
                }
            }

            _usesPlainPassive = true;
        }

        if (Send("PASV") is not { Code: 227 } passive || PassivePort().Match(passive.Text) is not { Success: true } port) throw new FtpException(LastReply);
        return Connect(
            new IPEndPoint(server.Address, (int.Parse(port.Groups[1].ValueSpan, CultureInfo.InvariantCulture) * 256) + int.Parse(port.Groups[2].ValueSpan, CultureInfo.InvariantCulture)), ConnectTimeout, default);
    }

    private static Socket Connect(EndPoint server, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var socket = server.AddressFamily == AddressFamily.Unspecified
            ? new Socket(SocketType.Stream, ProtocolType.Tcp)
            : new Socket(server.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        string name = server is DnsEndPoint { Host: var host } ? host : "the server";
        try
        {
            socket.NoDelay = true;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.ReceiveTimeout = socket.SendTimeout = (int)AnswerTimeout.TotalMilliseconds;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            socket.ConnectAsync(server, limit.Token).AsTask().GetAwaiter().GetResult();
            ConfirmAtOnce(socket);
            return socket;
        }
        catch (Exception e)
        {
            socket.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            throw e switch
            {
                OperationCanceledException or SocketException { SocketErrorCode: SocketError.TimedOut } => new IOException($"{Capitalize(name)} does not answer.", e),
                SocketException socketError => new IOException($"There is no connection to {name}. {socketError.Message}", e),
                _ => e,
            };
        }

        static string Capitalize(string text) => text == "the server" ? "The server" : text;
    }

    /// <summary>
    /// Windows waits up to 200 ms before it confirms a small answer, and some servers do not send the next one before that.
    /// </summary>
    private static void ConfirmAtOnce(Socket socket)
    {
        const int setAckFrequency = unchecked((int)0x98000017);
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            socket.IOControl(setAckFrequency, BitConverter.GetBytes(1), null);
        }
        catch (SocketException)
        {
            // Older versions of Windows do not know this. It only takes longer then.
        }
    }

    private void CloseData()
    {
        _data?.Dispose();
        _data = null;
    }

    private FtpReply ReadReply()
    {
        string first = ReadLine();
        if (first.Length < 3 || !int.TryParse(first.AsSpan(0, 3), NumberStyles.None, CultureInfo.InvariantCulture, out int code) || (first.Length > 3 && first[3] is not (' ' or '-')))
        {
            IsBroken = true;
            throw new IOException($"{_address.DisplayName} is not an FTP server.");
        }

        var lines = new List<string> { first.Length > 4 ? first[4..] : "" };
        if (first.Length > 3 && first[3] == '-')
        {
            while (true)
            {
                string line = ReadLine();
                bool isLast = line.StartsWith(first.AsSpan(0, 3), StringComparison.Ordinal) && (line.Length == 3 || line[3] == ' ');
                lines.Add(isLast ? line.Length > 4 ? line[4..] : "" : line);
                if (isLast) break;
            }
        }

        LastReply = new FtpReply(code, lines);
        if (code != 421) return LastReply;

        // The server is about to close the connection.
        IsBroken = true;
        throw TooMany().IsMatch(LastReply.Text) ? new TooManyConnectionsException($"{_address.DisplayName} has too many connections. {LastReply.Text}")
            : new IOException($"{_address.DisplayName} closed the connection. {LastReply.Text}".TrimEnd());
    }

    private string ReadLine()
    {
        var line = new List<byte>(80);
        while (true)
        {
            if (_offset == _count)
            {
                _offset = 0;
                _count = 0;
                Guard(() => _count = _stream.Read(_buffer));
                if (_count == 0)
                {
                    IsBroken = true;
                    throw new IOException($"The connection to {_address.DisplayName} was lost.");
                }
            }

            byte value = _buffer[_offset++];
            if (value == '\n') break;
            if (value != '\r') line.Add(value);
            if (line.Count <= MaxLine) continue;
            IsBroken = true;
            throw new IOException($"{_address.DisplayName} is not an FTP server.");
        }

        return Encoding.UTF8.GetString([.. line]);
    }

    private void Guard(Action action) => Guard(() =>
    {
        action();
        return true;
    });

    /// <summary>Does something with the connection, which cannot be used any more if that fails.</summary>
    private T Guard<T>(Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            IsBroken = true;
            string problem = e.InnerException is SocketException { SocketErrorCode: SocketError.TimedOut } ? $"{_address.DisplayName} does not answer any more." : $"The connection to {_address.DisplayName} was lost.";
            throw new IOException(problem, e);
        }
        catch (AuthenticationException)
        {
            IsBroken = true;
            throw;
        }
    }

    [GeneratedRegex(@"\(\|\|\|(\d{1,5})\|\)")]
    private static partial Regex ExtendedPort();

    [GeneratedRegex(@"\d+,\d+,\d+,\d+,(\d+),(\d+)")]
    private static partial Regex PassivePort();

    [GeneratedRegex(@"\b(TLS|SSL|FTPS|encrypt\w*|AUTH)\b", RegexOptions.IgnoreCase)]
    private static partial Regex WantsEncryption();

    [GeneratedRegex(@"too many|maximum|connection limit|max\w* (number|clients|connections|sessions)|connections? .*(exceeded|reached)", RegexOptions.IgnoreCase)]
    private static partial Regex TooMany();
}
