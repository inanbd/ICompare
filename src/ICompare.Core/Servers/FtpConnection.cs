using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Security;
using System.Security.Authentication;
using ICompare.Core.Folders;

namespace ICompare.Core.Servers;

/// <summary>
/// Files on an FTP server. Every connection can do only one thing at a time, and servers allow only a few of them, so
/// all threads share a small number.
/// </summary>
/// <param name="dates">The real dates of files, for servers that do not let others set them.</param>
internal sealed class FtpConnection(ServerAddress address, ServerLogin login, CertificateCheck certificates, ServerDates dates) : ServerConnection(address)
{
    /// <summary>Many servers allow no more than eight for each user, and other programs may need some too.</summary>
    private const int MaxSessions = 5;

    /// <summary>Files up to this size are read as a whole, which sets the connection free for others.</summary>
    private const int SmallFile = 1024 * 1024;

    private const int BufferSize = 64 * 1024;
    private const int MaxLinks = 8;

    private readonly Stack<FtpSession> _idle = new();
    private readonly List<FtpReadStream> _readers = [];

    // Where the links lead that were seen in lists, or "" if the server does not say that. The other commands tell less.
    private readonly ConcurrentDictionary<string, string> _links = new(StringComparer.Ordinal);

    // Protects everything above and below.
    private readonly object _gate = new();
    private int _open;
    private int _limit = MaxSessions;
    private TlsUse _tlsUse;
    private bool _hasTriedData;
    private bool _isImplicit = address is { Protocol: ServerProtocol.Ftps, Port: ServerProtocols.ImplicitTlsPort };
    private bool _isSlow;
    private (long Time, string Message)? _failure;
    private bool _isDisposed;

    private string? _home;
    private bool _isUnix;

    // The command that sets the date of a file, "" if there is none, or null if that is not known yet.
    private volatile string? _dateCommand;

    // True as soon as the server has said about a single item that it is a link. Some follow all links without a word.
    private volatile bool _showsLinks;
    private IReadOnlySet<string> _features = new HashSet<string>();

    /// <summary>How the connections for data are encrypted. Each one is tried only if the one before does not work.</summary>
    private enum TlsUse
    {
        /// <summary>Each connection has a TLS session of its own.</summary>
        Separate,

        /// <summary>One TLS session for all. With TLS 1.2, a session can be continued as often as necessary.</summary>
        OldContinued,

        /// <summary>One TLS session after the other. With TLS 1.3, each can be continued only once, and not every server gives a new one.</summary>
        Continued,
    }

    private bool HasFacts => _features.Any(feature => feature.StartsWith("MLST", StringComparison.Ordinal));

    public override void Connect(string path, CancellationToken cancellationToken)
    {
        var session = Rent(cancellationToken);
        try
        {
            using var registration = cancellationToken.Register(session.Abort);
            _features = session.Features;
            _home = GetQuoted(session.Send("PWD")) ?? "/";
            if (!HasFacts) _isUnix = !session.Send("SYST").Text.Contains("Windows", StringComparison.OrdinalIgnoreCase);
            if (_features.Contains("MFMT")) _dateCommand = "MFMT";
        }
        catch (IOException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        finally
        {
            Return(session);
        }
    }

    public override void Dispose()
    {
        lock (_gate)
        {
            _isDisposed = true;
            foreach (var session in _idle) session.Dispose();
            _idle.Clear();
            Monitor.PulseAll(_gate);
        }
    }

    protected override string GetHome(CancellationToken cancellationToken) => _home!;

    public override FileDetails? ReadDetails(string path, bool followsLinks, CancellationToken cancellationToken)
    {
        for (int i = 0; i < MaxLinks; i++)
        {
            if (Find(path, followsLinks, cancellationToken) is not { } item) return null;
            if (!followsLinks || !item.Details.IsLink) return dates.Apply(path, item.Details);
            if (item.Target is null) return Ask(path, out _, cancellationToken) is { } end ? dates.Apply(path, end.Details) : null;
            path = Follow(path, item.Target);
        }

        return null; // For example a link to itself.
    }

    public override List<FolderEntry> List(string path, NameFilter? filter, CancellationToken cancellationToken)
    {
        var items = ListItems(path, item => filter is null || filter.Matches(item.Name, item.Details.IsFolder()), cancellationToken);
        return [.. items.Select(item => new FolderEntry(
            item.Name, dates.Apply(ServerPath.Join(path, item.Name), item.Details), item.Details.IsFolder() && GetProblem(item.Name) is null,
            GetProblem(item.Name) ?? (item.IsNormal ? null : "This is not a normal file, but a device or something similar.")))];
    }

    public override string? GetLinkTarget(string path, CancellationToken cancellationToken) =>
        _links.TryGetValue(path, out string? target) ? target.Length > 0 ? target : ReadTarget(path, cancellationToken)
            : Find(path, false, cancellationToken) is { Details.IsLink: true } item ? item.Target ?? ReadTarget(path, cancellationToken)
            : HasFacts && !_showsLinks && FindInFolder(path, cancellationToken) is { Details.IsLink: true } ? GetLinkTarget(path, cancellationToken) : null;

    /// <summary>Only the item itself can be a link here. For folders on the way it makes no difference.</summary>
    public override string GetRealPath(string path, CancellationToken cancellationToken)
    {
        for (int i = 0; i < MaxLinks; i++)
        {
            if (GetLinkTarget(path, cancellationToken) is not { } target) return path;
            path = Follow(path, target);
        }

        return path;
    }

    public override Stream OpenRead(string path, CancellationToken cancellationToken)
    {
        var stream = new FtpReadStream(this, path, cancellationToken);
        try
        {
            // Most files are small, and then nothing has to stay open.
            var start = new MemoryStream();
            byte[] buffer = new byte[BufferSize];
            while (start.Length < SmallFile)
            {
                int count = stream.Read(buffer);
                if (count == 0)
                {
                    stream.Dispose();
                    start.Position = 0;
                    return start;
                }

                start.Write(buffer, 0, count);
            }

            stream.PutBack(start.ToArray());
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public override void Create(string path, Stream contents, long length, string? replaced, DateTime? modifiedUtc, Action<long>? written, CancellationToken cancellationToken)
    {
        // Otherwise a file that is read from the same server could wait for the connection that it is written with.
        if (contents is FtpReadStream other && other.IsFrom(this)) other.ReadToEnd();
        int? mode = replaced is null ? null : ReadMode(replaced, cancellationToken);
        Run(path, false, session =>
        {
            var data = session.StartUpload($"STOR {path}");
            byte[] buffer = new byte[BufferSize];
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = Read(session, buffer);
                if (count == 0) break;
                try
                {
                    data.Write(buffer, 0, count);
                }
                catch (IOException)
                {
                    session.Finish(); // The server may say why, for example because its disk is full.
                    throw;
                }

                written?.Invoke(count);
            }

            session.FinishUpload(data);

            // Not every server knows permissions, and not every user may change them. That is no reason to fail.
            if (mode is { } wanted) session.Send($"SITE CHMOD {Convert.ToString(wanted, 8)} {path}");
            return true;
        }, cancellationToken);
        if (modifiedUtc is not { } modified || TrySetModified(path, modified, cancellationToken)) return;
        if (Find(path, false, cancellationToken) is { } item) dates.Remember(path, item.Details, modified.Ticks);

        int Read(FtpSession session, byte[] buffer)
        {
            try
            {
                return contents.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            }
            catch
            {
                session.Abort(); // Not the fault of the server, but it must not think that the file is complete.
                throw;
            }
        }
    }

    public override void SetModified(string path, DateTime modifiedUtc, CancellationToken cancellationToken)
    {
        if (!TrySetModified(path, modifiedUtc, cancellationToken)) throw new IOException($"{Name} does not let others change dates.");
        AnyPath.ForgetCopies(Address);
    }

    public override int? ReadMode(string path, CancellationToken cancellationToken)
    {
        if (HasFacts) return Find(path, true, cancellationToken)?.Mode;
        int slash = path.LastIndexOf('/');
        return slash < 0 || path.Length == 1 || !_isUnix ? null : FindInFolder(path, cancellationToken)?.Mode;
    }

    public override void SetMode(string path, int mode, CancellationToken cancellationToken) =>
        Run(path, false, session => session.Send($"SITE CHMOD {Convert.ToString(mode, 8)} {path}"), cancellationToken);

    public override void Move(string from, string to, CancellationToken cancellationToken)
    {
        // Most servers would replace what is there without a word.
        if (Find(to, false, cancellationToken) is not null) throw new IOException($"There is another item with the name '{to}' on {Name}.");
        Rename(from, to, cancellationToken);
    }

    public override void Replace(string temporary, string target, CancellationToken cancellationToken)
    {
        try
        {
            Rename(temporary, target, cancellationToken);
        }
        catch (Exception e) when (e is IOException { InnerException: FtpException } or UnauthorizedAccessException)
        {
            // Windows servers do not replace a file in one step. If there is another reason, this fails too and says so.
            ReplaceInSteps(temporary, target);
        }
    }

    public override void CreateFolder(string path, CancellationToken cancellationToken) => Run(path, false, session => session.Do($"MKD {path}"), cancellationToken);

    public override void DeleteFile(string path, CancellationToken cancellationToken)
    {
        Run(path, false, session => session.Do($"DELE {path}"), cancellationToken);
        _links.TryRemove(path, out _);
    }

    public override void DeleteFolder(string path, CancellationToken cancellationToken)
    {
        // It is up to the server what happens to a folder with something in it.
        if (ListItems(path, _ => true, cancellationToken).Count > 0) throw new IOException($"'{path}' is not empty.");
        Run(path, false, session => session.Do($"RMD {path}"), cancellationToken);
    }

    /// <summary>Takes a session that nobody else uses, and waits if all are taken.</summary>
    internal FtpSession Rent(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FtpSession? session = null;
            FtpReadStream? reader = null;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_isDisposed, this);
                if (!_idle.TryPop(out session))
                {
                    if (_open < _limit)
                    {
                        if (_failure is { } failure && Stopwatch.GetElapsedTime(failure.Time) < Pause) throw new IOException(failure.Message);
                        _open++;
                    }
                    else
                    {
                        // Somebody may have stopped in the middle of a large file, perhaps to wait for the other side of a comparison.
                        reader = _readers.Where(stream => stream.CanPause).MinBy(stream => stream.LastUsed);
                        if (reader is null)
                        {
                            Monitor.Wait(_gate, 10);
                            continue;
                        }
                    }
                }
            }

            if (reader is not null)
            {
                reader.TryPause(cancellationToken);
            }
            else if (session is null)
            {
                if (OpenSession(cancellationToken) is { } opened) return opened;
            }
            else if (session.IsAlive())
            {
                return session;
            }
            else
            {
                Return(session);
            }
        }
    }

    internal void Return(FtpSession session)
    {
        lock (_gate)
        {
            if (session.IsBroken || _isDisposed)
            {
                session.Dispose();
                _open--;
            }
            else
            {
                session.WasIdle = true;
                _idle.Push(session);
            }

            Monitor.PulseAll(_gate);
        }
    }

    internal void Register(FtpReadStream reader, bool isReading)
    {
        lock (_gate)
        {
            _readers.Remove(reader);
            if (isReading) _readers.Add(reader);
        }
    }

    /// <summary>Turns the answers of the server into errors that the rest of the program expects.</summary>
    internal Exception Explain(Exception error, string path)
    {
        switch (error)
        {
            case FtpException { Reply: { Text: var text, Code: var code } }:
                if (IsRefusal(text)) return NotAllowed(path, error);
                if (Contains(text, "no such", "not found", "cannot find", "can't find", "doesn't exist", "does not exist")) return NotFound(path, error);
                string reason = code is 552 or 452 || Contains(text, "disk full", "no space", "quota") ? "There is not enough space." : $"The server says: {text}";
                return new IOException($"{Name} reports an error for '{path}'. {reason}", error);
            case ObjectDisposedException:
                return new IOException($"The connection to {Name} was closed.", error);
            case AuthenticationException:
                return new IOException($"{Name} could not agree on a safe connection. {error.InnerException?.Message ?? error.Message}", error);
            default:
                return error;
        }
    }

    private static bool Contains(string text, params ReadOnlySpan<string> words)
    {
        foreach (string word in words)
        {
            if (text.Contains(word, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private static bool IsRefusal(string text) => Contains(text, "permission", "denied", "not allowed", "forbidden", "prohibited");

    private FtpSession? OpenSession(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                try
                {
                    var tls = new SslClientAuthenticationOptions
                    {
                        TargetHost = Address.Host,
                        RemoteCertificateValidationCallback = certificates.Accept,
                        AllowTlsResume = _tlsUse != TlsUse.Separate,
                        EnabledSslProtocols = _tlsUse == TlsUse.OldContinued ? SslProtocols.Tls12 : SslProtocols.None,
                    };
                    var session = FtpSession.Open(Address, login, tls, _isImplicit, _isSlow, cancellationToken);
                    if (Address.Protocol != ServerProtocol.Ftps || _hasTriedData || TryData(session, cancellationToken)) return session;
                    session.Dispose();
                }
                catch (NoGreetingException)
                {
                    // Both sides wait for the other one if the server expects encryption from the first moment.
                    _isImplicit = FtpSession.ExpectsTls(Address, cancellationToken);
                    _isSlow = !_isImplicit;
                }
                catch (AuthenticationException e)
                {
                    if (certificates.AskUser()) continue;
                    if (_tlsUse != TlsUse.OldContinued) throw Explain(e, "");
                    _tlsUse = TlsUse.Continued;
                }
            }
        }
        catch (TooManyConnectionsException) when (TryGetAlongWithLess())
        {
            return null;
        }
        catch (Exception e)
        {
            lock (_gate)
            {
                if (e is IOException) _failure = (Stopwatch.GetTimestamp(), e.Message);
                _open--;
                Monitor.PulseAll(_gate);
            }

            throw;
        }
    }

    /// <summary>
    /// Finds out whether the server wants to see that files come from the one who has signed in. Then the connection for
    /// data has to continue the TLS session of the other one, and there can be only one of these at a time.
    /// </summary>
    /// <returns>False if a new session is needed.</returns>
    private bool TryData(FtpSession session, CancellationToken cancellationToken)
    {
        bool isAccepted;
        using (cancellationToken.Register(session.Abort)) isAccepted = session.AcceptsData();
        cancellationToken.ThrowIfCancellationRequested();
        if (!isAccepted)
        {
            string reason = session.LastReply.IsOk ? "" : $" The server says: {session.LastReply.Text}";
            if (_tlsUse == TlsUse.Continued) throw new IOException($"{Name} does not accept connections for files.{reason}");
            lock (_gate) _limit = 1;
            _tlsUse++;
            return false;
        }

        _hasTriedData = true;
        return !session.IsBroken;
    }

    /// <summary>The server does not want this connection, but there are others.</summary>
    private bool TryGetAlongWithLess()
    {
        lock (_gate)
        {
            if (_open <= 1) return false;
            _open--;
            _limit = _open;
            return true;
        }
    }

    /// <param name="repeats">Try again if the connection was lost. That is wrong for changes, which may have happened already.</param>
    private T Run<T>(string path, bool repeats, Func<FtpSession, T> action, CancellationToken cancellationToken)
    {
        while (true)
        {
            FtpSession session;
            try
            {
                session = Rent(cancellationToken);
            }
            catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
            {
                // The user was asked again and gave up. That is no reason to stop everything else.
                throw new IOException($"The connection to {Name} was lost.", e);
            }

            try
            {
                using (cancellationToken.Register(session.Abort)) return action(session);
            }
            catch (Exception e)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (e is FtpException || !session.IsBroken || !repeats || e is not IOException) throw Explain(e, path);
                repeats = session.WasIdle;
            }
            finally
            {
                Return(session);
            }
        }
    }

    /// <summary>The path of what a link leads to.</summary>
    private static string Follow(string link, string target) =>
        ServerPath.Normalize(target.StartsWith('/') ? target : ServerPath.Join(link[..(link.LastIndexOf('/') + 1)], target));

    /// <summary>Returns null if there is nothing with this path.</summary>
    /// <param name="followsLinks">True if it does not matter whether the item is a link.</param>
    private FtpItem? Find(string path, bool followsLinks, CancellationToken cancellationToken)
    {
        if (path == "/") return new FtpItem("/", new FileDetails(0, 0, FileAttributes.Directory), null, null, true);
        if (HasFacts)
        {
            var reply = Run(path, true, session => session.Send($"MLST {path}"), cancellationToken);
            if (reply.IsOk)
            {
                string? line = reply.Lines.Skip(1).Select(text => text.TrimStart()).FirstOrDefault(text => text.Contains(';'));

                // The folder itself has another type here on some servers.
                line = line?.Replace("type=cdir;", "type=dir;", StringComparison.OrdinalIgnoreCase).Replace("type=pdir;", "type=dir;", StringComparison.OrdinalIgnoreCase);
                if (line is not null && FtpListing.ParseFacts(line) is { } item)
                {
                    bool isKnownLink = _links.TryGetValue(path, out string? known);
                    if (item.Details.IsLink) _showsLinks = true;
                    else if (isKnownLink && !followsLinks) return FindInFolder(path, cancellationToken);
                    return item is { Details.IsLink: true, Target: null } && known is { Length: > 0 } ? item with { Target = known } : item;
                }
            }

            if (IsRefusal(reply.Text)) throw NotAllowed(path);
            if (!reply.IsUnknown || reply.Code == 501) return null;
            return FindInFolder(path, cancellationToken);
        }

        if (!followsLinks && _links.ContainsKey(path)) return FindInFolder(path, cancellationToken);
        return Ask(path, out bool isKnown, cancellationToken) is { } answer ? answer : isKnown ? null : FindInFolder(path, cancellationToken);
    }

    /// <summary>Asks for the size and date of an item. The server follows links then.</summary>
    /// <param name="isKnown">False if the server does not understand the question.</param>
    private FtpItem? Ask(string path, out bool isKnown, CancellationToken cancellationToken)
    {
        isKnown = true;
        var replies = Run(path, true, session => session.SendAll([$"SIZE {path}", $"MDTM {path}"]), cancellationToken);
        if (replies[0] is { Code: 213, Text: var size } && replies[1] is { Code: 213, Text: var time }
            && long.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out long length) && FtpListing.ParseTime(time) is { } modified)
        {
            return new FtpItem(ServerPath.GetName(path), new FileDetails(length, modified, FileAttributes.Normal), null, null, true);
        }

        if (Run(path, true, session => session.Send($"CWD {path}"), cancellationToken).IsOk) return new FtpItem(ServerPath.GetName(path), new FileDetails(0, 0, FileAttributes.Directory), null, null, true);
        isKnown = !replies[0].IsUnknown && !replies[1].IsUnknown && replies[0].Code != 213;
        return null;
    }

    /// <summary>Some servers tell only people where a link leads, but not programs.</summary>
    private string? ReadTarget(string path, CancellationToken cancellationToken)
    {
        string name = ServerPath.GetName(path);
        return Run(path, true, session =>
        {
            session.Do($"CWD {path[..Math.Max(1, path.LastIndexOf('/'))]}");
            var links = ReadLines(session, "LIST -a").Select(line => FtpListing.ParseLine(line, DateTime.UtcNow));
            return links.FirstOrDefault(item => item is { Details.IsLink: true } && item.Value.Name == name)?.Target;
        }, cancellationToken);
    }

    private FtpItem? FindInFolder(string path, CancellationToken cancellationToken)
    {
        string name = ServerPath.GetName(path);
        try
        {
            var found = ListItems(path[..Math.Max(1, path.LastIndexOf('/'))], item => item.Name == name, cancellationToken);
            return found.Count == 0 ? null : found[0];
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private List<FtpItem> ListItems(string path, Func<FtpItem, bool> isWanted, CancellationToken cancellationToken) => Run(path, true, session =>
    {
        var items = new List<FtpItem>();
        if (HasFacts)
        {
            foreach (string line in ReadLines(session, $"MLSD {path}"))
            {
                if (FtpListing.ParseFacts(line) is { } item && isWanted(item)) items.Add(item);
            }
        }
        else
        {
            // Names with spaces or a minus at the start would confuse the list command, so go there first.
            session.Do($"CWD {path}");
            var lines = ReadLines(session, _isUnix ? "LIST -a" : "LIST");
            int understood = 0;
            foreach (string line in lines)
            {
                if (FtpListing.ParseLine(line, DateTime.UtcNow) is not { } item) continue;
                understood++;
                if (isWanted(item)) items.Add(item);
            }

            if (understood == 0 && lines.Any(line => line.Length > 0 && !line.StartsWith("total", StringComparison.OrdinalIgnoreCase) && !line.TrimEnd().EndsWith('.')))
            {
                throw new IOException($"{Name} lists files in a way that is not supported.");
            }

            AddExactDates(session, path, items);
        }

        foreach (var item in items)
        {
            string itemPath = ServerPath.Join(path, item.Name);
            if (item.Details.IsLink) _links[itemPath] = item.Target ?? "";
            else if (!_links.IsEmpty) _links.TryRemove(itemPath, out _);
        }

        return items;
    }, cancellationToken);

    private static List<string> ReadLines(FtpSession session, string command)
    {
        FtpReply? problem = null;
        try
        {
            using var reader = new StreamReader(session.StartDownload(command));
            var lines = new List<string>();
            while (reader.ReadLine() is { } line) lines.Add(line);
            session.Finish();
            return lines;
        }
        catch (FtpException e) when (e.Reply.Code is 226 or 250 or 450 or 550)
        {
            problem = e.Reply;
            if (problem.IsOk || Contains(problem.Text, "no files", "empty")) return []; // Some servers do not send empty lists at all.
            throw;
        }
    }

    /// <summary>Lists for people have dates only to the minute, and nobody knows in which time zone. So ask for every file.</summary>
    private static void AddExactDates(FtpSession session, string folder, List<FtpItem> items)
    {
        int[] files = [.. Enumerable.Range(0, items.Count).Where(i => !items[i].Details.IsFolder() && !items[i].Details.IsLink && GetProblem(items[i].Name) is null)];
        if (files.Length == 0) return;
        if (session.Send($"MDTM {ServerPath.Join(folder, items[files[0]].Name)}").IsUnknown) return;
        var replies = session.SendAll([.. files.Select(i => $"MDTM {ServerPath.Join(folder, items[i].Name)}")]);
        for (int i = 0; i < files.Length; i++)
        {
            if (replies[i].Code != 213 || FtpListing.ParseTime(replies[i].Text) is not { } modified) continue;
            var item = items[files[i]];
            items[files[i]] = item with { Details = item.Details with { ModifiedTicks = modified }, HasExactDate = true };
        }
    }

    private void Rename(string from, string to, CancellationToken cancellationToken)
    {
        // The date on the server can be another one afterwards, so find out what the real one was.
        long? real = Find(from, false, cancellationToken) is { } item && dates.TryGet(from, item.Details, out long known) ? known : null;
        Run(to, false, session =>
        {
            if (session.Send($"RNFR {from}").Code != 350) throw new FtpException(session.LastReply);
            return session.Do($"RNTO {to}");
        }, cancellationToken);
        _links.TryRemove(from, out _);
        dates.MoveFolder(from, to);
        AnyPath.ForgetCopies(Address);
        if (real is { } ticks && Find(to, false, cancellationToken) is { } moved) dates.Remember(to, moved.Details, ticks);
    }

    /// <summary>Changes the date of a file. Returns false if the server does not offer that.</summary>
    private bool TrySetModified(string path, DateTime modifiedUtc, CancellationToken cancellationToken)
    {
        if (_dateCommand is "") return false;
        string time = FtpListing.FormatTime(modifiedUtc);
        if (_dateCommand is { } command)
        {
            var reply = Run(path, false, session => session.Send($"{command} {time} {path}"), cancellationToken);
            if (reply.IsOk) return true;
            if (!reply.IsUnknown) throw Explain(new FtpException(reply), path);
            _dateCommand = "";
            return false;
        }

        // Some servers without a command of its own understand the one for reading, with a date in it. Others look for a
        // file with this strange name, so see if it has worked.
        var replies = Run(path, false, session => session.SendAll([$"MDTM {time} {path}", $"MDTM {path}"]), cancellationToken);
        bool isSet = replies[0].IsOk && replies[1].Code == 213 && replies[1].Text.StartsWith(time, StringComparison.Ordinal);
        _dateCommand = isSet ? "MDTM" : "";
        return isSet;
    }

    /// <summary>The path in an answer like: "/home/me" is the current directory.</summary>
    private static string? GetQuoted(FtpReply reply)
    {
        string text = reply.Text;
        int start = text.IndexOf('"');
        int end = start;
        while (end >= 0 && (end = text.IndexOf('"', end + 1)) >= 0 && end + 1 < text.Length && text[end + 1] == '"') end++;
        return reply.Code != 257 || end < 0 || end <= start ? null : ServerPath.Normalize("/" + text[(start + 1)..end].Replace("\"\"", "\"", StringComparison.Ordinal));
    }
}
