using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using ICompare.Core.Folders;

namespace ICompare.Core.Servers;

/// <summary>Files on a web server that speaks WebDAV, for example a Nextcloud.</summary>
/// <param name="login">Null to try it without a name.</param>
/// <param name="dates">The real dates of files, for servers that do not let others set them.</param>
internal sealed class WebDavConnection(ServerAddress address, ServerLogin? login, CertificateCheck certificates, ServerDates dates) : ServerConnection(address)
{
    /// <summary>Files up to this size are read as a whole, which sets the connection free for others.</summary>
    private const int SmallFile = 1024 * 1024;

    /// <summary>From this size on, ask first if the server would take the file.</summary>
    private const int LargeFile = 256 * 1024;

    private const string Dav = "DAV:";
    private const string Windows = "urn:schemas-microsoft-com:";
    private const string Question = """
        <?xml version="1.0" encoding="utf-8"?>
        <D:propfind xmlns:D="DAV:"><D:prop><D:resourcetype/><D:getcontentlength/><D:getlastmodified/></D:prop></D:propfind>
        """;

    /// <summary>Where servers usually have their files, if the address does not say it.</summary>
    private static readonly string[] UsualPlaces = ["/", "/remote.php/webdav", "/webdav", "/dav", "/files"];

    private static readonly HttpMethod PropFind = new("PROPFIND"), PropPatch = new("PROPPATCH"), MakeCollection = new("MKCOL"), MoveItem = new("MOVE");

    /// <summary>The ways to set a date. There is no standard, so the first one that works is used.</summary>
    private static readonly DateProperty[] DateProperties =
    [
        new(Windows, "Win32LastModifiedTime", date => date.ToString("R", CultureInfo.InvariantCulture)),
        new(Dav, "lastmodified", date => new DateTimeOffset(date).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)),
        new(Dav, "getlastmodified", date => date.ToString("R", CultureInfo.InvariantCulture)),
    ];

    private readonly PendingFiles _pending = new();
    private readonly WebSender _sender = new(address, certificates);
    private readonly Lock _signInLock = new();

    // Used instead of the other one if the server does not want the password itself.
    private volatile WebSender? _signingSender;
    private volatile AuthenticationHeaderValue? _password;
    private volatile bool _isSignedIn;
    private string _home = "/";

    // Clouds keep the old version of a file and its shared links only if it is replaced directly.
    private bool _isCloud;

    // The server refuses every request first, and then tells how to sign the next one. So everything can be needed twice.
    private volatile bool _signsEveryRequest;

    // When a download was given up the last time. The server may need a moment to notice that, and locks the file until then.
    private long _lastStop;

    // The number of the way that works, -1 if there is none, or null if that is not known yet.
    private int? _dateWay;

    private readonly record struct DateProperty(string Space, string Name, Func<DateTime, string> Format);

    /// <summary>Small servers at home would have to work hard for more, and some have only a few helpers.</summary>
    public override int ParallelCalls => 8;

    public override void Connect(string path, CancellationToken cancellationToken)
    {
        bool isHome = path.StartsWith(ServerPath.Home, StringComparison.Ordinal);
        string[] places = !isHome ? [path] : StartFolder.Length > 0 ? [StartFolder] : UsualPlaces;
        HttpStatusCode? first = null;
        foreach (string place in places)
        {
            using var answer = AskFirst(place, cancellationToken);
            first ??= answer.Status;
            if (answer.Status == HttpStatusCode.MultiStatus)
            {
                _home = place;
                _isCloud = place.Contains("/remote.php/", StringComparison.Ordinal) || answer.Find("DAV") is { } abilities && (abilities.Contains("nextcloud", StringComparison.OrdinalIgnoreCase) || abilities.Contains("oc-", StringComparison.OrdinalIgnoreCase));
                return;
            }

            // The server is the right one, but there is no such file or folder. Whoever wants it will find out.
            if (answer.Status == HttpStatusCode.NotFound && !isHome && OffersDav(path, cancellationToken)) return;
        }

        throw first switch
        {
            HttpStatusCode.Forbidden => NotAllowed(places[0]),
            { } status when (int)status is >= 500 => new IOException($"{Name} is not ready. ({(int)status})"),
            _ => new IOException($"{Name} does not offer WebDAV at this address. The page with its settings or its help may show the right one, for example https://{Address.Host}/remote.php/webdav."),
        };
    }

    public override void Dispose()
    {
        _sender.Dispose();
        _signingSender?.Dispose();
        _pending.Dispose();
    }

    protected override string GetHome(CancellationToken cancellationToken) => _home;

    public override FileDetails? ReadDetails(string path, bool followsLinks, CancellationToken cancellationToken) =>
        _pending.Find(path) ?? (Find(path, cancellationToken) is { } details ? dates.Apply(path, details) : null);

    public override List<FolderEntry> List(string path, NameFilter? filter, CancellationToken cancellationToken)
    {
        // Some servers want a slash at the end of folders, and send everybody else there.
        using var answer = Ask(path.TrimEnd('/') + "/", 1, cancellationToken);
        if (answer.Status != HttpStatusCode.MultiStatus) throw Explain(answer, path);
        string[] folder = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var items = ReadItems(answer, path);

        // The folder itself is in the list too. If a server behind another one calls it differently, it is the one with the shortest name.
        int self = items.FindIndex(item => item.Names.AsSpan().SequenceEqual(folder));
        if (self < 0) self = items.Count == 0 ? -1 : items.IndexOf(items.MinBy(item => item.Names.Length));
        int depth = self < 0 ? 0 : items[self].Names.Length;
        if (self >= 0 && !items[self].Details.IsFolder()) throw new DirectoryNotFoundException($"'{path}' is not a folder on {Name}.");
        var entries = new List<FolderEntry>();
        for (int i = 0; i < items.Count; i++)
        {
            var (names, details) = items[i];
            if (i == self || names.Length != depth + 1 || filter?.Matches(names[^1], details.IsFolder()) == false) continue;
            string? problem = GetProblem(names[^1]);
            entries.Add(new FolderEntry(names[^1], dates.Apply(ServerPath.Join(path, names[^1]), details), details.IsFolder() && problem is null, problem));
        }

        return entries;
    }

    public override Stream OpenRead(string path, CancellationToken cancellationToken)
    {
        var answer = Send(HttpMethod.Get, path, true, cancellationToken);
        try
        {
            if (!answer.IsOk) throw Explain(answer, path);
            if (answer.ContentHeaders.ContentLength is not <= SmallFile) return answer.Open(path, () => Interlocked.Exchange(ref _lastStop, Stopwatch.GetTimestamp()));
            using (answer) return answer.Read(path);
        }
        catch
        {
            answer.Dispose();
            throw;
        }
    }

    public override void Create(string path, Stream contents, long length, string? replaced, DateTime? modifiedUtc, Action<long>? written, CancellationToken cancellationToken)
    {
        if (_isCloud || (_signsEveryRequest && !contents.CanSeek)) _pending.Add(path, contents, length, modifiedUtc, written, cancellationToken);
        else Upload(path, contents, length, modifiedUtc, written, isNew: true, cancellationToken);
    }

    public override void SetModified(string path, DateTime modifiedUtc, CancellationToken cancellationToken)
    {
        if (!TrySetModified(path, modifiedUtc, cancellationToken)) throw new IOException($"{Name} does not let others change dates.");
        AnyPath.ForgetCopies(Address);
    }

    public override void Move(string from, string to, CancellationToken cancellationToken)
    {
        if (Find(to, cancellationToken) is not null) throw Exists(to);
        if (_pending.Take(from) is { } file) Upload(to, file, isNew: true);
        else Rename(from, to, replaces: false, cancellationToken);
    }

    public override void Replace(string temporary, string target, CancellationToken cancellationToken)
    {
        if (_pending.Take(temporary) is { } file) Upload(target, file, isNew: false);
        else Rename(temporary, target, replaces: true, cancellationToken);
    }

    public override void CreateFolder(string path, CancellationToken cancellationToken)
    {
        using var answer = Send(MakeCollection, path + "/", true, cancellationToken);
        if (answer.Status == HttpStatusCode.MethodNotAllowed)
        {
            if (answer.WasRepeated) return;
            throw Exists(path);
        }

        if (!answer.IsOk) throw Explain(answer, path);
    }

    public override void DeleteFile(string path, CancellationToken cancellationToken)
    {
        if (_pending.Take(path) is { } file)
        {
            file.Dispose();
            return;
        }

        // The server would delete a folder with everything in it.
        if ((Find(path, cancellationToken) ?? throw NotFound(path)).IsFolder()) throw new IOException($"'{path}' is a folder.");
        Delete(path, path, cancellationToken);
    }

    public override void DeleteFolder(string path, CancellationToken cancellationToken)
    {
        if (List(path, null, cancellationToken).Count > 0) throw new IOException($"'{path}' is not empty.");
        Delete(path, path + "/", cancellationToken);
    }

    private void Delete(string path, string address, CancellationToken cancellationToken)
    {
        using var answer = Send(HttpMethod.Delete, address, true, cancellationToken);
        if (answer.Status == HttpStatusCode.NotFound && answer.WasRepeated) return;
        if (answer.Status == HttpStatusCode.MultiStatus || !answer.IsOk) throw Explain(answer, path);
    }

    private void Upload(string path, PendingFile file, bool isNew)
    {
        using (file) Upload(path, file.Contents, file.Contents.Length, file.ModifiedUtc, file.Written, isNew, file.Token);
    }

    private void Upload(string path, Stream contents, long length, DateTime? modifiedUtc, Action<long>? written, bool isNew, CancellationToken cancellationToken)
    {
        if (!contents.CanSeek && length <= SmallFile)
        {
            // From another server. With a copy it can be sent again if something goes wrong.
            var copy = new MemoryStream();
            contents.CopyTo(copy);
            copy.Position = 0;
            contents = copy;
        }

        using var content = new WebSender.UploadContent(contents, length, written);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using (var answer = Send(HttpMethod.Put, path, contents.CanSeek, cancellationToken, request =>
        {
            request.Content = content;
            if (isNew) request.Headers.TryAddWithoutValidation("If-None-Match", "*");

            // Otherwise the whole file would be sent before the server says that the password is missing or the disk is full.
            if (length > LargeFile || (length > 0 && (_signsEveryRequest || (login is not null && !_isSignedIn)))) request.Headers.ExpectContinue = true;

            // Nextcloud and some others keep this date.
            if (modifiedUtc is { } date) request.Headers.TryAddWithoutValidation("X-OC-Mtime", new DateTimeOffset(date).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        }))
        {
            bool wasThere = answer.WasRepeated && answer.Status == HttpStatusCode.PreconditionFailed && Find(path, cancellationToken)?.Size == length;
            if (!answer.IsOk && !wasThere) throw answer.Status == HttpStatusCode.PreconditionFailed && isNew ? Exists(path) : Explain(answer, path);
            if (modifiedUtc is null || answer.Find("X-OC-Mtime") is not null) return;
        }

        if (TrySetModified(path, modifiedUtc.Value, cancellationToken)) return;
        if (Find(path, cancellationToken) is { } details) dates.Remember(path, details, modifiedUtc.Value.Ticks);
    }

    private void Rename(string from, string to, bool replaces, CancellationToken cancellationToken)
    {
        // The date on the server can be another one afterwards, so find out what the real one was.
        var old = Find(from, cancellationToken) ?? throw NotFound(from);
        long? real = dates.TryGet(from, old, out long known) ? known : null;
        using (var answer = Send(MoveItem, from, true, cancellationToken, request =>
        {
            request.Headers.TryAddWithoutValidation("Destination", _sender.GetUri(to).AbsoluteUri);
            request.Headers.TryAddWithoutValidation("Overwrite", replaces ? "T" : "F");
        }))
        {
            bool isDone = answer.WasRepeated && answer.Status is HttpStatusCode.NotFound or HttpStatusCode.PreconditionFailed && Find(from, cancellationToken) is null && Find(to, cancellationToken) is not null;
            if (answer.Status == HttpStatusCode.PreconditionFailed && !isDone) throw Exists(to);
            if (answer.Status == HttpStatusCode.MultiStatus || (!answer.IsOk && !isDone)) throw Explain(answer, from);
        }

        AnyPath.ForgetCopies(Address);
        dates.MoveFolder(from, to);
        if (real is { } ticks && Find(to, cancellationToken) is { } moved) dates.Remember(to, moved, ticks);
    }

    /// <summary>Changes the date of a file. Returns false if the server does not offer that.</summary>
    private bool TrySetModified(string path, DateTime modifiedUtc, CancellationToken cancellationToken)
    {
        if (_dateWay is { } known) return known >= 0 && TrySetModified(path, modifiedUtc, DateProperties[known], cancellationToken);
        for (int i = 0; i < DateProperties.Length; i++)
        {
            if (!TrySetModified(path, modifiedUtc, DateProperties[i], cancellationToken)) continue;
            _dateWay = i;
            return true;
        }

        _dateWay = -1;
        return false;
    }

    private bool TrySetModified(string path, DateTime modifiedUtc, DateProperty property, CancellationToken cancellationToken)
    {
        var date = new DateTime(modifiedUtc.Ticks - (modifiedUtc.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);
        if (!Change($"<D:set><D:prop><X:{property.Name}>{property.Format(date)}</X:{property.Name}></D:prop></D:set>")) return false;
        if (Find(path, cancellationToken) is { } now && now.ModifiedTicks == date.Ticks) return true;

        // Some servers keep whatever they get as a note, without a meaning.
        Change($"<D:remove><D:prop><X:{property.Name}/></D:prop></D:remove>");
        return false;

        bool Change(string what)
        {
            using var answer = Send(PropPatch, path, true, cancellationToken, request => request.Content = CreateText(
                $"""<?xml version="1.0" encoding="utf-8"?><D:propertyupdate xmlns:D="DAV:" xmlns:X="{property.Space}">{what}</D:propertyupdate>"""));
            return answer.IsOk;
        }
    }

    /// <summary>What the server says about a file or folder, or null if there is none.</summary>
    private FileDetails? Find(string path, CancellationToken cancellationToken)
    {
        using var answer = Ask(path, 0, cancellationToken);
        if (answer.Status is HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.Conflict) return null;
        if (answer.Status != HttpStatusCode.MultiStatus) throw Explain(answer, path);
        var items = ReadItems(answer, path);
        return items.Count == 0 ? null : items[0].Details;
    }

    /// <summary>The first question, which shows if the server lets us in.</summary>
    private WebAnswer AskFirst(string path, CancellationToken cancellationToken)
    {
        var answer = Ask(path, 0, cancellationToken);
        if (answer.Status != HttpStatusCode.Unauthorized) return answer;
        answer.Dispose();
        throw new SignInException(login is null ? $"{Name} wants to know who you are." : $"{Name} does not accept this user name or password.");
    }

    /// <summary>
    /// Brings the name and password in the form that the server wants. Some want them right away, and others only as soon as
    /// something should be changed. Returns false if there is nothing more to try.
    /// </summary>
    private bool TrySignIn(WebAnswer answer, bool wasSignedIn)
    {
        lock (_signInLock)
        {
            if (login is null) return false;
            if (_isSignedIn) return !wasSignedIn; // Somebody else has done it in the meantime.
            var ways = answer.Headers.WwwAuthenticate.Select(way => way.Scheme.ToUpperInvariant()).ToList();

            // The password itself is only for encrypted connections, unless the server knows nothing else.
            if (ways.Contains("BASIC") && (Address.Protocol.IsEncrypted() || !ways.Exists(way => way is "DIGEST" or "NTLM" or "NEGOTIATE")))
            {
                _password = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{login.User}:{login.Password}")));
            }
            else
            {
                _signsEveryRequest = true;
                int slash = login.User.IndexOf('\\');
                _signingSender = new WebSender(Address, certificates, slash < 0 ? new NetworkCredential(login.User, login.Password) : new NetworkCredential(login.User[(slash + 1)..], login.Password, login.User[..slash]));
            }

            return _isSignedIn = true;
        }
    }

    private bool OffersDav(string path, CancellationToken cancellationToken)
    {
        using var answer = Send(HttpMethod.Options, path, true, cancellationToken);
        return answer.Find("DAV") is not null;
    }

    private WebAnswer Ask(string path, int depth, CancellationToken cancellationToken) => Send(PropFind, path, true, cancellationToken, request =>
    {
        request.Headers.TryAddWithoutValidation("Depth", depth == 0 ? "0" : "1");
        request.Content = CreateText(Question);
    });

    private WebAnswer Send(HttpMethod method, string path, bool repeats, CancellationToken cancellationToken, Action<HttpRequestMessage>? prepare = null)
    {
        string target = path;
        for (int attempt = 1; ; attempt++)
        {
            bool wasSignedIn = _isSignedIn;
            var answer = (_signingSender ?? _sender).Send(() =>
            {
                var request = new HttpRequestMessage(method, _sender.GetUri(target));
                request.Headers.Authorization = _password;
                prepare?.Invoke(request);
                return request;
            }, repeats, cancellationToken);
            if (answer.Status == HttpStatusCode.Unauthorized && TrySignIn(answer, wasSignedIn))
            {
                answer.Dispose();
                continue;
            }

            if (answer.Status == HttpStatusCode.Locked && attempt < 10 && _lastStop > 0 && Stopwatch.GetElapsedTime(_lastStop) < TimeSpan.FromSeconds(30))
            {
                answer.Dispose();
                cancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(1));
                continue;
            }

            if ((int)answer.Status is not (301 or 302 or 307 or 308) || answer.Headers.Location is not { } place) return answer;

            // The usual reason is a folder without a slash at the end. Everything else is up to the user, who may not want to go there with a password.
            using (answer)
            {
                var next = new Uri(_sender.GetUri(target), place);
                if (target.EndsWith('/') || next.AbsolutePath != _sender.GetUri(target).AbsolutePath + "/") throw new IOException($"{Name} sends visitors to another address: {next.GetLeftPart(UriPartial.Path)}");
                target += "/";
            }
        }
    }

    private static StringContent CreateText(string xml) => new(xml, Encoding.UTF8, "application/xml");

    /// <summary>Reads the files and folders that an answer describes, with all names on the way to them.</summary>
    private List<(string[] Names, FileDetails Details)> ReadItems(WebAnswer answer, string path)
    {
        var items = new List<(string[], FileDetails)>();
        try
        {
            using var reader = XmlReader.Create(answer.Open(path), new XmlReaderSettings { CloseInput = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, IgnoreWhitespace = true });
            while (reader.ReadToFollowing("response", Dav))
            {
                using var response = reader.ReadSubtree();
                if (ReadItem(response) is { } item) items.Add(item);
            }

            return items;
        }
        catch (XmlException e)
        {
            throw new IOException($"The answer of {Name} is not complete or not valid. {e.Message}", e);
        }
    }

    private static (string[] Names, FileDetails Details)? ReadItem(XmlReader reader)
    {
        string? place = null;
        bool isFolder = false;
        long size = 0, modified = 0;
        reader.Read();
        while (!reader.EOF)
        {
            if (reader.NodeType != XmlNodeType.Element || reader.NamespaceURI != Dav)
            {
                reader.Read();
                continue;
            }

            switch (reader.LocalName)
            {
                case "href" when place is null:
                    place = reader.ReadElementContentAsString();
                    break;
                case "collection":
                    isFolder = true;
                    reader.Read();
                    break;
                case "getcontentlength" when !reader.IsEmptyElement:
                    _ = long.TryParse(reader.ReadElementContentAsString(), NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out size);
                    break;
                case "getlastmodified" when !reader.IsEmptyElement:
                    string text = reader.ReadElementContentAsString();
                    if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)) modified = date.Ticks;
                    break;
                default:
                    reader.Read();
                    break;
            }
        }

        if (place is null) return null;
        int start = place.IndexOf("://", StringComparison.Ordinal);
        if (start >= 0) start = place.IndexOf('/', start + 3);
        string[] names = [.. place[Math.Max(start, 0)..].Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString)];
        return (names, new FileDetails(isFolder ? 0 : size, modified, isFolder ? FileAttributes.Directory : FileAttributes.Normal));
    }

    private Exception Explain(WebAnswer answer, string path)
    {
        string message = answer.ReadMessage();
        string details = message.Length > 0 ? $" The server says: {message}" : "";
        switch (answer.Status)
        {
            case HttpStatusCode.Unauthorized:
                IsRefused = true;
                return new IOException(login is null ? $"{Name} wants to know who you are before you can change anything." : $"{Name} does not accept this user name or password any more.");
            case HttpStatusCode.Forbidden:
                return new UnauthorizedAccessException($"{Name} does not allow access to '{path}'.{details}");
            case HttpStatusCode.NotFound or HttpStatusCode.Gone:
                return NotFound(path);
            case HttpStatusCode.Conflict:
                return new IOException($"The folder for '{path}' does not exist on {Name}.{details}");
            case HttpStatusCode.PreconditionFailed:
                return Exists(path);
            case HttpStatusCode.RequestEntityTooLarge:
                return new IOException($"'{path}' is too large for {Name}.{details}");
            case HttpStatusCode.Locked:
                return new IOException($"'{path}' is locked, because somebody is working with it.{details}");
            case HttpStatusCode.InsufficientStorage:
                return new IOException($"There is not enough space on {Name} for '{path}'.");
            default:
                return new IOException($"{Name} reports an error for '{path}' ({(int)answer.Status}).{details}");
        }
    }

    private IOException Exists(string path) => new($"There is another item with the name '{path}' on {Name}.");
}
