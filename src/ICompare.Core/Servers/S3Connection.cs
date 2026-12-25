using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using ICompare.Core.Folders;

namespace ICompare.Core.Servers;

/// <summary>
/// Files in the storage of Amazon S3, or of one of the many others that work the same way. There are no real folders:
/// a file has a long name with slashes in it, and an empty folder is an empty file whose name ends with a slash.
/// Nothing can be renamed or changed, only written and deleted as a whole.
/// </summary>
/// <param name="login">The access key as the user and the secret key as the password. Empty for storage that is open for everybody.</param>
/// <param name="dates">The real dates of files, because the storage knows only when they arrived.</param>
internal sealed partial class S3Connection(ServerAddress address, ServerLogin login, CertificateCheck certificates, ServerDates dates) : ServerConnection(address)
{
    /// <summary>Files up to this size are read as a whole, which sets the connection free for others.</summary>
    private const int SmallFile = 1024 * 1024;

    /// <summary>Larger files are sent in parts of at least this size.</summary>
    private const int PartSize = 8 * 1024 * 1024;

    /// <summary>The storage allows 10,000.</summary>
    private const int MaxParts = 9000;

    private const string AmazonDomain = "amazonaws.com";
    private const string UsualRegion = "us-east-1";

    private readonly S3Signer? _signer = login.User.Length == 0 ? null : new S3Signer(login.User, login.Password);
    private readonly ConcurrentDictionary<string, WebSender> _senders = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _regions = new(StringComparer.Ordinal);
    private readonly PendingFiles _pending = new();

    // The large files that were sent but do not exist yet, by their temporary path.
    private readonly ConcurrentDictionary<string, PartialUpload> _uploads = new(StringComparer.Ordinal);

    // What the temporary paths stand for.
    private readonly ConcurrentDictionary<string, string> _targets = new(StringComparer.Ordinal);
    private string _region = GuessRegion(address.Host);

    // How many seconds the clock of the server is ahead of the one here.
    private double _clockDifference;
    private volatile bool _knowsConditions = true;
    private volatile bool _knowsRights = true;

    /// <param name="Tags">What the storage calls each part.</param>
    private sealed record PartialUpload(Item Target, string Id, List<string> Tags, long Length, DateTime? ModifiedUtc);

    /// <summary>A place in the storage.</summary>
    /// <param name="Bucket">The folder at the top, or empty for the place that has all of them.</param>
    /// <param name="Key">The rest of the path without a slash at the start.</param>
    private readonly record struct Item(string Bucket, string Key)
    {
        public static Item Parse(string path)
        {
            string[] parts = path.Trim('/').Split('/', 2);
            return new Item(parts[0], parts.Length > 1 ? parts[1] : "");
        }
    }

    public override int ParallelCalls => 16;

    /// <summary>The largest file that the storage copies in one step.</summary>
    internal long MaxCopy { get; init; } = 5L * 1024 * 1024 * 1024;

    private bool IsAmazon => Address.Host.EndsWith("." + AmazonDomain, StringComparison.OrdinalIgnoreCase);

    public override void Connect(string path, CancellationToken cancellationToken)
    {
        string start = path.StartsWith(ServerPath.Home, StringComparison.Ordinal) ? StartFolder.Length > 0 ? StartFolder : "/" : path;
        var item = Item.Parse(start);
        try
        {
            using var answer = item.Bucket.Length == 0 ? Send(HttpMethod.Get, item, "", cancellationToken) : AskForList(item.Bucket, item.Key, "", 1, null, cancellationToken);
            if (answer.IsOk) return;
            var (code, message, _) = ReadError(answer);
            throw code switch
            {
                "NoSuchBucket" => new DirectoryNotFoundException(),
                _ when answer.Status is not (HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest) => Explain(answer.Status, code, message, start),
                "AccessDenied" when _signer is not null && item.Bucket.Length == 0 => new SignInException($"This access key may not see the list of all buckets. Add the name of a bucket to the address, for example {new ServerPath(Address with { User = "" }, "/bucket")}."),
                "AccessDenied" when _signer is not null => new SignInException($"This access key may not see '{start}'."),
                "InvalidAccessKeyId" => new SignInException($"{Name} does not know this access key."),
                "SignatureDoesNotMatch" => new SignInException("The secret key does not belong to this access key."),
                _ => new SignInException(_signer is null ? $"{Name} does not let everybody in." : $"{Name} does not accept this access key. {message}".TrimEnd()),
            };
        }
        catch (DirectoryNotFoundException)
        {
            // The key is right. Whoever wants the bucket will find out that there is none.
        }
    }

    public override void Dispose()
    {
        foreach (var sender in _senders.Values) sender.Dispose();
        _pending.Dispose();
    }

    protected override string GetHome(CancellationToken cancellationToken) => "/";

    public override string GetTemporaryPath(string path)
    {
        string temporary = base.GetTemporaryPath(path);
        _targets[temporary] = path;
        return temporary;
    }

    public override FileDetails? ReadDetails(string path, bool followsLinks, CancellationToken cancellationToken) =>
        _pending.Find(path) ?? (_uploads.TryGetValue(path, out var upload) ? new FileDetails(upload.Length, (upload.ModifiedUtc ?? DateTime.UtcNow).Ticks, FileAttributes.Normal)
            : Find(path, cancellationToken) is { } details ? dates.Apply(path, details) : null);

    public override List<FolderEntry> List(string path, NameFilter? filter, CancellationToken cancellationToken)
    {
        var folder = Item.Parse(path);
        if (folder.Bucket.Length == 0) return [.. ListBuckets(cancellationToken).Where(entry => filter?.Matches(entry.Name, true) != false)];
        string prefix = folder.Key.Length == 0 ? "" : folder.Key + "/";
        var entries = new List<FolderEntry>();
        bool exists = prefix.Length == 0;
        foreach (var (key, details) in ListKeys(folder.Bucket, prefix, "/", path, cancellationToken))
        {
            exists = true;
            if (key == prefix) continue; // The folder itself.
            string name = details.IsFolder() ? key[prefix.Length..^1] : key[prefix.Length..];
            if (filter?.Matches(name, details.IsFolder()) == false) continue;
            string? problem = GetProblem(name);
            entries.Add(new FolderEntry(name, dates.Apply(ServerPath.Join(path, name), details), details.IsFolder() && problem is null, problem));
        }

        return exists ? entries : throw new DirectoryNotFoundException($"'{path}' does not exist on {Name}.");
    }

    public override Stream OpenRead(string path, CancellationToken cancellationToken)
    {
        var answer = Send(HttpMethod.Get, Item.Parse(path), "", cancellationToken);
        try
        {
            if (!answer.IsOk) throw Explain(answer, path);
            if (answer.ContentHeaders.ContentLength is not <= SmallFile) return answer.Open(path);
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
        bool hasTarget = _targets.TryRemove(path, out string? target);
        if (length <= PartSize)
        {
            _pending.Add(path, contents, length, modifiedUtc, written, cancellationToken);
            if (!hasTarget) Upload(path, _pending.Take(path)!, isNew: true, cancellationToken);
            return;
        }

        var item = Item.Parse(target ?? path);
        var upload = StartUpload(item, path, length, modifiedUtc, GetProperties(item, modifiedUtc, replaced is not null, cancellationToken), cancellationToken);
        _uploads[path] = upload;
        int size = (int)Math.Max(PartSize, (length / MaxParts) + 1);
        byte[] buffer = new byte[Math.Min(size, length)];
        long total = 0;
        while (contents.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false) is > 0 and var count)
        {
            var part = new MemoryStream(buffer, 0, count);
            string query = S3Signer.CreateQuery(("partNumber", (upload.Tags.Count + 1).ToString(CultureInfo.InvariantCulture)), ("uploadId", upload.Id));
            using var answer = SendContents(item, query, part, written, null, cancellationToken);
            if (!answer.IsOk) throw Explain(answer, path);
            upload.Tags.Add(answer.Find("ETag") ?? throw new IOException($"{Name} does not say if it has received '{path}'."));
            total += count;
        }

        if (total != length) throw new IOException("The file has changed while it was being copied.");
        if (!hasTarget) Finish(path, path, isNew: true, cancellationToken);
    }

    /// <summary>The storage cannot do that, but this program will know the date.</summary>
    public override void SetModified(string path, DateTime modifiedUtc, CancellationToken cancellationToken)
    {
        dates.Remember(path, Find(path, cancellationToken) ?? throw NotFound(path), modifiedUtc.Ticks);
        AnyPath.ForgetCopies(Address);
    }

    public override void Move(string from, string to, CancellationToken cancellationToken)
    {
        if (Find(to, cancellationToken) is not null) throw Exists(to);
        if (_pending.Take(from) is { } file) Upload(to, file, isNew: true, file.Token);
        else if (_uploads.ContainsKey(from)) Finish(from, to, isNew: true, cancellationToken);
        else Rename(from, to, cancellationToken);
    }

    public override void Replace(string temporary, string target, CancellationToken cancellationToken)
    {
        if (_pending.Take(temporary) is { } file) Upload(target, file, isNew: false, file.Token);
        else if (_uploads.ContainsKey(temporary)) Finish(temporary, target, isNew: false, cancellationToken);
        else Rename(temporary, target, cancellationToken);
    }

    public override void CreateFolder(string path, CancellationToken cancellationToken)
    {
        var folder = Item.Parse(path);
        if (folder.Key.Length == 0) throw new IOException($"Buckets cannot be created here, but only on the pages of {Name}.");
        if (Find(path, cancellationToken) is not null) throw Exists(path);
        CreateMarker(folder, path, cancellationToken);
    }

    public override void DeleteFile(string path, CancellationToken cancellationToken)
    {
        _targets.TryRemove(path, out _);
        if (_pending.Take(path) is { } file)
        {
            file.Dispose();
        }
        else if (_uploads.TryRemove(path, out var upload))
        {
            // Otherwise the parts would stay there forever, and cost money.
            using var answer = Send(HttpMethod.Delete, upload.Target, S3Signer.CreateQuery(("uploadId", upload.Id)), cancellationToken);
            if (!answer.IsOk) throw Explain(answer, path);
        }
        else
        {
            var item = Item.Parse(path);
            if ((Find(path, cancellationToken) ?? throw NotFound(path)).IsFolder()) throw new IOException($"'{path}' is a folder.");
            Delete(item, path, cancellationToken);
            KeepFolder(item, cancellationToken);
        }
    }

    public override void DeleteFolder(string path, CancellationToken cancellationToken)
    {
        var folder = Item.Parse(path);
        if (folder.Key.Length == 0) throw new IOException($"Buckets cannot be deleted here, but only on the pages of {Name}.");
        if (List(path, null, cancellationToken).Count > 0) throw new IOException($"'{path}' is not empty.");
        Delete(folder with { Key = folder.Key + "/" }, path, cancellationToken);
        KeepFolder(folder, cancellationToken);
    }

    /// <summary>What the storage says about a file or folder, or null if there is none.</summary>
    private FileDetails? Find(string path, CancellationToken cancellationToken)
    {
        var item = Item.Parse(path);
        if (item.Bucket.Length == 0) return new FileDetails(0, 0, FileAttributes.Directory);
        if (item.Key.Length > 0)
        {
            // The name itself comes before all others that start in the same way.
            var first = ReadPage(item.Bucket, item.Key, "", 1, null, path, cancellationToken)?.Items.FirstOrDefault();
            if (first?.Key == item.Key) return first.Value.Details;
            if (first?.Key is null) return null;
        }

        var inside = ReadPage(item.Bucket, item.Key.Length == 0 ? "" : item.Key + "/", "", 1, null, path, cancellationToken);
        return inside is null || (item.Key.Length > 0 && inside.Value.Items.Count == 0) ? null : new FileDetails(0, 0, FileAttributes.Directory);
    }

    private IEnumerable<FolderEntry> ListBuckets(CancellationToken cancellationToken)
    {
        using var answer = Send(HttpMethod.Get, new Item("", ""), "", cancellationToken);
        if (!answer.IsOk) throw Explain(answer, "/");
        return Read(answer, "/").Descendants().Where(element => element.Name.LocalName == "Bucket")
            .Select(bucket => new FolderEntry(GetValue(bucket, "Name"), new FileDetails(0, ParseTime(GetValue(bucket, "CreationDate")), FileAttributes.Directory), true, null)).ToList();
    }

    /// <summary>All files that start with a prefix. With a delimiter, everything in a folder is only one entry that ends with it.</summary>
    private IEnumerable<(string Key, FileDetails Details)> ListKeys(string bucket, string prefix, string delimiter, string path, CancellationToken cancellationToken)
    {
        string? next = null;
        do
        {
            var page = ReadPage(bucket, prefix, delimiter, 1000, next, path, cancellationToken) ?? throw new DirectoryNotFoundException($"'{path}' does not exist on {Name}.");
            foreach (var item in page.Items) yield return item;
            next = page.Next;
        }
        while (next is not null);
    }

    /// <summary>Reads up to 1000 files. Returns null if there is no such bucket.</summary>
    private (List<(string Key, FileDetails Details)> Items, string? Next)? ReadPage(
        string bucket, string prefix, string delimiter, int count, string? start, string path, CancellationToken cancellationToken)
    {
        using var answer = AskForList(bucket, prefix, delimiter, count, start, cancellationToken);
        if (!answer.IsOk)
        {
            var (code, message, _) = ReadError(answer);
            return code == "NoSuchBucket" ? null : throw Explain(answer.Status, code, message, path);
        }

        var items = new List<(string, FileDetails)>();
        var list = Read(answer, path);
        bool isEncoded = GetValue(list, "EncodingType") == "url";
        foreach (var element in list.Elements())
        {
            if (element.Name.LocalName == "Contents")
            {
                string key = Decode(GetValue(element, "Key"));
                _ = long.TryParse(GetValue(element, "Size"), NumberStyles.None, CultureInfo.InvariantCulture, out long size);
                items.Add((key, new FileDetails(size, ParseTime(GetValue(element, "LastModified")), FileAttributes.Normal)));
            }
            else if (element.Name.LocalName == "CommonPrefixes")
            {
                items.Add((Decode(GetValue(element, "Prefix")), new FileDetails(0, 0, FileAttributes.Directory)));
            }
        }

        string next = GetValue(list, "NextContinuationToken");
        return (items, GetValue(list, "IsTruncated") == "true" && next.Length > 0 ? next : null);

        string Decode(string text) => isEncoded ? WebUtility.UrlDecode(text) : text;
    }

    private WebAnswer AskForList(string bucket, string prefix, string delimiter, int count, string? start, CancellationToken cancellationToken)
    {
        // The names are encoded, because XML does not allow all characters.
        List<(string, string)> parameters = [("list-type", "2"), ("encoding-type", "url"), ("max-keys", count.ToString(CultureInfo.InvariantCulture)), ("prefix", prefix)];
        if (delimiter.Length > 0) parameters.Add(("delimiter", delimiter));
        if (start is not null) parameters.Add(("continuation-token", start));
        return Send(HttpMethod.Get, new Item(bucket, ""), S3Signer.CreateQuery([.. parameters]), cancellationToken);
    }

    private void Upload(string path, PendingFile file, bool isNew, CancellationToken cancellationToken)
    {
        using (file)
        {
            var item = Item.Parse(path);
            if (item.Key.Length == 0) throw new IOException($"Files have to be in a bucket, but '{path}' is not.");
            var properties = GetProperties(item, file.ModifiedUtc, !isNew, cancellationToken);
            using (var answer = SendContents(item, "", file.Contents, file.Written, request =>
            {
                Apply(properties, request);
                if (isNew && _knowsConditions) request.Headers.TryAddWithoutValidation("If-None-Match", "*");
            }, cancellationToken))
            {
                if (!answer.IsOk)
                {
                    var (code, message, _) = ReadError(answer);
                    if (answer.Status != HttpStatusCode.PreconditionFailed && answer.Status != HttpStatusCode.Conflict) throw Explain(answer.Status, code, message, path);

                    // If the answer to the first try was lost, the file that is there now is this one.
                    if (GetTag(item, path, cancellationToken) != Convert.ToHexStringLower(HashAll(file.Contents, MD5.Create()))) throw Exists(path);
                }
            }

            RememberDate(path, file.ModifiedUtc, cancellationToken);
        }
    }

    private void RememberDate(string path, DateTime? modifiedUtc, CancellationToken cancellationToken)
    {
        if (modifiedUtc is { } date && Find(path, cancellationToken) is { } details) dates.Remember(path, details, date.Ticks);
    }

    private PartialUpload StartUpload(Item item, string path, long length, DateTime? modifiedUtc, List<KeyValuePair<string, string>> properties, CancellationToken cancellationToken)
    {
        if (item.Key.Length == 0) throw new IOException($"Files have to be in a bucket, but '{path}' is not.");
        using var answer = Send(HttpMethod.Post, item, "uploads=", cancellationToken, request => Apply(properties, request));
        if (!answer.IsOk) throw Explain(answer, path);
        string id = GetValue(Read(answer, path), "UploadId");
        return id.Length > 0 ? new PartialUpload(item, id, [], length, modifiedUtc) : throw new IOException($"{Name} does not accept large files.");
    }

    /// <summary>Puts all parts together. Only now the file appears, and at once as a whole.</summary>
    private void Finish(string temporary, string path, bool isNew, CancellationToken cancellationToken)
    {
        var upload = _uploads[temporary];
        if (upload.Target != Item.Parse(path)) throw new IOException($"'{path}' is another file than the one that was sent.");
        byte[] parts = Encoding.UTF8.GetBytes(new XElement("CompleteMultipartUpload", upload.Tags.Select((tag, i) => new XElement("Part", new XElement("PartNumber", i + 1), new XElement("ETag", tag)))).ToString(SaveOptions.DisableFormatting));
        using (var answer = Send(HttpMethod.Post, upload.Target, S3Signer.CreateQuery(("uploadId", upload.Id)), cancellationToken, request =>
        {
            request.Content = new ByteArrayContent(parts);
            if (isNew && _knowsConditions) request.Headers.TryAddWithoutValidation("If-None-Match", "*");
        }, S3Signer.Hash(parts)))
        {
            // The answer can start before the result is known, and be an error although it looks good.
            string text = answer.ReadText();
            if (!answer.IsOk || text.Contains("<Error", StringComparison.Ordinal))
            {
                var (code, message, _) = ParseError(text);
                bool isThere = code == "NoSuchUpload" && Find(path, cancellationToken)?.Size == upload.Length; // The answer to the first try was lost.
                if (!isThere) throw answer.Status == HttpStatusCode.PreconditionFailed ? Exists(path) : Explain(answer.Status, code, message, path);
            }
        }

        _uploads.TryRemove(temporary, out _);
        RememberDate(path, upload.ModifiedUtc, cancellationToken);
    }

    /// <summary>What the storage should know about a file besides its contents. A file that takes the place of another one keeps what that had.</summary>
    private List<KeyValuePair<string, string>> GetProperties(Item item, DateTime? modifiedUtc, bool isReplacement, CancellationToken cancellationToken)
    {
        var properties = new List<KeyValuePair<string, string>>();
        if (isReplacement)
        {
            using (var answer = Send(HttpMethod.Head, item, "", cancellationToken))
            {
                if (answer.IsOk)
                {
                    properties.AddRange(answer.ContentHeaders.Concat(answer.Headers)
                        .Where(header => KeptHeader().IsMatch(header.Key) && !header.Key.Equals("x-amz-meta-mtime", StringComparison.OrdinalIgnoreCase))
                        .Select(header => KeyValuePair.Create(header.Key, string.Join(", ", header.Value))));
                }
            }

            if (IsPublic(item, cancellationToken)) properties.Add(KeyValuePair.Create("x-amz-acl", "public-read"));
        }

        if (!properties.Exists(property => property.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))) properties.Add(KeyValuePair.Create("Content-Type", ContentTypes.Get(item.Key)));

        // Other programs like rclone write the date in the same way.
        if (modifiedUtc is { } date) properties.Add(KeyValuePair.Create("x-amz-meta-mtime", ((date.Ticks - DateTime.UnixEpoch.Ticks) / (decimal)TimeSpan.TicksPerSecond).ToString("0.#######", CultureInfo.InvariantCulture)));
        return properties;
    }

    /// <summary>True if everybody may read a file. Without care, a page of a website would be gone after it was replaced.</summary>
    private bool IsPublic(Item item, CancellationToken cancellationToken)
    {
        if (!_knowsRights) return false;
        using var answer = Send(HttpMethod.Get, item, "acl=", cancellationToken);
        if (!answer.IsOk)
        {
            if (answer.Status != HttpStatusCode.NotFound) _knowsRights = false;
            return false;
        }

        return Read(answer, item.Key).Descendants().Any(element => element.Name.LocalName == "Grant" && GetValue(element, "Permission") is "READ" or "FULL_CONTROL"
            && element.Descendants().Any(user => user.Name.LocalName == "URI" && user.Value.EndsWith("/global/AllUsers", StringComparison.Ordinal)));
    }

    private static void Apply(List<KeyValuePair<string, string>> properties, HttpRequestMessage request)
    {
        request.Content ??= new ByteArrayContent([]);
        foreach (var (name, value) in properties)
        {
            if (!request.Headers.TryAddWithoutValidation(name, value)) request.Content.Headers.TryAddWithoutValidation(name, value);
        }
    }

    /// <summary>Copies a file or a whole folder to another name, and then deletes the old one.</summary>
    private void Rename(string from, string to, CancellationToken cancellationToken)
    {
        var old = Find(from, cancellationToken) ?? throw NotFound(from);
        Item source = Item.Parse(from), target = Item.Parse(to);
        if (source.Key.Length == 0 || target.Key.Length == 0) throw new IOException("Buckets cannot be renamed.");
        var files = old.IsFolder() ? ListKeys(source.Bucket, source.Key + "/", "", from, cancellationToken).ToList() : [(source.Key, old)];
        WorkQueue.ForEach(files, ParallelCalls, file => Copy(source with { Key = file.Item1 }, file.Item2.Size, target with { Key = target.Key + file.Item1[source.Key.Length..] }, from, cancellationToken), cancellationToken);

        // From here on there must be no way back, or half of the files would exist twice.
        WorkQueue.ForEach(files, ParallelCalls, file => Delete(source with { Key = file.Item1 }, from, CancellationToken.None), CancellationToken.None);
        KeepFolder(source, CancellationToken.None);
        AnyPath.ForgetCopies(Address);
        foreach (var (key, details) in files)
        {
            // A copy has a new date.
            string rest = key[source.Key.Length..];
            if (!key.EndsWith('/')) RememberDate(to + rest, (dates.TryGet(from + rest, details, out long real) ? new DateTime(real, DateTimeKind.Utc) : details.ModifiedUtc), CancellationToken.None);
        }
    }

    private void Copy(Item source, long size, Item target, string path, CancellationToken cancellationToken)
    {
        string place = $"/{Uri.EscapeDataString(source.Bucket)}/{string.Join('/', source.Key.Split('/').Select(Uri.EscapeDataString))}";
        if (size <= MaxCopy)
        {
            CopyPart("", "CopyObjectResult", null);
            return;
        }

        var upload = StartUpload(target, path, size, null, GetProperties(source, null, true, cancellationToken), cancellationToken);
        string temporary = GetTemporaryPath("/" + target.Bucket + "/" + target.Key);
        _targets.TryRemove(temporary, out _);
        _uploads[temporary] = upload;
        try
        {
            for (long start = 0; start < size; start += MaxCopy / 5)
            {
                string query = S3Signer.CreateQuery(("partNumber", (upload.Tags.Count + 1).ToString(CultureInfo.InvariantCulture)), ("uploadId", upload.Id));
                upload.Tags.Add(CopyPart(query, "CopyPartResult", string.Create(CultureInfo.InvariantCulture, $"bytes={start}-{Math.Min(size, start + (MaxCopy / 5)) - 1}")));
            }

            Finish(temporary, "/" + target.Bucket + "/" + target.Key, isNew: false, cancellationToken);
        }
        catch
        {
            TryDeleteFile(temporary);
            throw;
        }

        string CopyPart(string query, string expected, string? range)
        {
            using var answer = Send(HttpMethod.Put, target, query, cancellationToken, request =>
            {
                request.Headers.TryAddWithoutValidation("x-amz-copy-source", place);
                if (range is not null) request.Headers.TryAddWithoutValidation("x-amz-copy-source-range", range);
            });
            string text = answer.ReadText();
            if (!answer.IsOk || !text.Contains(expected, StringComparison.Ordinal))
            {
                var (code, message, _) = ParseError(text);
                throw Explain(answer.Status, code, message, path);
            }

            return Tag().Match(text).Groups[1].Value is { Length: > 0 } tag ? WebUtility.HtmlDecode(tag) : "";
        }
    }

    private void Delete(Item item, string path, CancellationToken cancellationToken)
    {
        using var answer = Send(HttpMethod.Delete, item, "", cancellationToken);
        if (!answer.IsOk && answer.Status != HttpStatusCode.NotFound) throw Explain(answer, path);
    }

    /// <summary>A folder disappears together with its last file. Nobody has asked for that, so it stays as an empty one.</summary>
    private void KeepFolder(Item gone, CancellationToken cancellationToken)
    {
        int slash = gone.Key.LastIndexOf('/');
        if (slash < 0) return;
        var folder = gone with { Key = gone.Key[..slash] };
        string path = $"/{folder.Bucket}/{folder.Key}";
        if (Find(path, cancellationToken) is null) CreateMarker(folder, path, cancellationToken);
    }

    private void CreateMarker(Item folder, string path, CancellationToken cancellationToken)
    {
        using var answer = SendContents(folder with { Key = folder.Key + "/" }, "", new MemoryStream(), null, request => request.Content!.Headers.ContentType = new MediaTypeHeaderValue("application/x-directory"), cancellationToken);
        if (!answer.IsOk) throw Explain(answer, path);
    }

    private string GetTag(Item item, string path, CancellationToken cancellationToken)
    {
        using var answer = Send(HttpMethod.Head, item, "", cancellationToken);
        return answer.IsOk ? (answer.Find("ETag") ?? "").Trim('"') : throw Exists(path);
    }

    /// <summary>Sends a file or a part of one. The storage compares what arrives with its checksum.</summary>
    private WebAnswer SendContents(Item item, string query, Stream contents, Action<long>? written, Action<HttpRequestMessage>? prepare, CancellationToken cancellationToken)
    {
        var body = new WebSender.UploadContent(contents, contents.Length, written);
        byte[] checksum = HashAll(contents, MD5.Create());
        string hash = Address.Protocol.IsEncrypted() ? S3Signer.Unsigned : Convert.ToHexStringLower(HashAll(contents, SHA256.Create()));
        return Send(HttpMethod.Put, item, query, cancellationToken, request =>
        {
            request.Content = body;
            body.Headers.ContentMD5 = checksum;
            prepare?.Invoke(request);
            if (contents.Length > SmallFile) request.Headers.ExpectContinue = true;
        }, hash);
    }

    private static byte[] HashAll(Stream contents, HashAlgorithm algorithm)
    {
        using (algorithm)
        {
            contents.Position = 0;
            byte[] hash = algorithm.ComputeHash(contents);
            contents.Position = 0;
            return hash;
        }
    }

    /// <summary>Sends a request, if necessary several times until everything about it is as the server wants it.</summary>
    private WebAnswer Send(HttpMethod method, Item item, string query, CancellationToken cancellationToken, Action<HttpRequestMessage>? prepare = null, string contentHash = S3Signer.Empty)
    {
        var tried = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            string region = _regions.GetValueOrDefault(item.Bucket, _region);
            tried.Add(region);
            bool usedConditions = false;
            var sender = GetSender(region);
            var answer = sender.Send(() =>
            {
                var request = new HttpRequestMessage(method, sender.GetUri(item.Bucket.Length == 0 ? "/" : item.Key.Length == 0 ? "/" + item.Bucket : $"/{item.Bucket}/{item.Key}", query));
                prepare?.Invoke(request);
                usedConditions = request.Headers.Contains("If-None-Match");
                _signer?.Sign(request, region, contentHash, DateTime.UtcNow.AddSeconds(_clockDifference));
                return request;
            }, repeats: true, cancellationToken);
            if (answer.IsOk || answer.Status is HttpStatusCode.NotFound or HttpStatusCode.PreconditionFailed) return answer;

            string? hint = answer.Find("x-amz-bucket-region");
            var (code, _, wanted) = method == HttpMethod.Head ? default : ReadError(answer);
            string next = hint ?? wanted ?? (code != "AuthorizationHeaderMalformed" ? "" : tried.Contains(UsualRegion) ? Address.Host.Split('.')[0] : UsualRegion);
            if (next.Length > 0 && !tried.Contains(next) && tried.Count < 4)
            {
                // Every bucket belongs to a region, which is a part of the signature.
                if (item.Bucket.Length == 0) _region = next;
                else _regions[item.Bucket] = next;
            }
            else if (code == "RequestTimeTooSkewed" && answer.Headers.Date is { } now && tried.Add("time"))
            {
                _clockDifference = (now.UtcDateTime - DateTime.UtcNow).TotalSeconds;
            }
            else if (usedConditions && answer.Status == HttpStatusCode.NotImplemented)
            {
                // Not every storage can create a file only if there is none. There was a look before, so that has to be enough.
                _knowsConditions = false;
            }
            else
            {
                return answer;
            }

            answer.Dispose();
        }
    }

    /// <summary>Amazon has another server in every region.</summary>
    private WebSender GetSender(string region)
    {
        string host = !IsAmazon ? Address.Host : region.StartsWith("cn-", StringComparison.Ordinal) ? $"s3.{region}.{AmazonDomain}.cn" : $"s3.{region}.{AmazonDomain}";
        return _senders.GetOrAdd(host, name => new WebSender(Address with { Host = name }, certificates) { RepeatsErrors = true });
    }

    /// <summary>In most addresses the region follows "s3", like in s3.eu-central-1.amazonaws.com.</summary>
    private static string GuessRegion(string host)
    {
        if (host.EndsWith(".r2.cloudflarestorage.com", StringComparison.OrdinalIgnoreCase)) return "auto";
        return RegionInHost().Match(host) is { Success: true } match ? match.Groups[1].Value.ToLowerInvariant() : UsualRegion;
    }

    private XElement Read(WebAnswer answer, string path)
    {
        try
        {
            using var stream = answer.Read(path);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            return XElement.Load(reader);
        }
        catch (XmlException e)
        {
            throw new IOException($"{Name} does not work like S3. {e.Message}", e);
        }
    }

    private static string GetValue(XElement element, string name) => element.Elements().FirstOrDefault(child => child.Name.LocalName == name)?.Value ?? "";

    /// <summary>The time to the second, because some answers do not tell more.</summary>
    private static long ParseTime(string text) =>
        DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time) ? time.Ticks - (time.Ticks % TimeSpan.TicksPerSecond) : 0;

    /// <summary>What the storage says about a problem: a code, a sentence, and the region that would be right.</summary>
    private static (string Code, string Message, string? Region) ReadError(WebAnswer answer) => ParseError(answer.ReadText());

    private static (string Code, string Message, string? Region) ParseError(string text)
    {
        string code = Get(ErrorCode()), message = Get(ErrorMessage()), region = Get(ErrorRegion());
        if (region.Length == 0) region = Get(ExpectedRegion());
        return (code, message, region.Length > 0 ? region : null);

        string Get(Regex pattern) => pattern.Match(text) is { Success: true } match ? WebUtility.HtmlDecode(match.Groups[1].Value).Trim() : "";
    }

    private Exception Explain(WebAnswer answer, string path)
    {
        var (code, message, _) = ReadError(answer);
        return Explain(answer.Status, code, message, path);
    }

    private Exception Explain(HttpStatusCode status, string code, string message, string path)
    {
        string details = message.Length > 0 ? $" The server says: {message}" : "";
        if (code is "InvalidAccessKeyId" or "SignatureDoesNotMatch" or "ExpiredToken" || status == HttpStatusCode.Unauthorized)
        {
            IsRefused = true;
            return new IOException($"{Name} does not accept this access key any more.{details}");
        }

        return (status, code) switch
        {
            (_, "NoSuchBucket") => new DirectoryNotFoundException($"There is no bucket '{Item.Parse(path).Bucket}' on {Name}."),
            (_, "InvalidObjectState") => new IOException($"'{path}' is in an archive of {Name}, and has to be restored there first."),
            (_, "EntityTooLarge") => new IOException($"'{path}' is too large for {Name}."),
            (_, "QuotaExceeded" or "XMinioStorageFull" or "StorageFull") => new IOException($"There is not enough space on {Name} for '{path}'."),
            (HttpStatusCode.Forbidden, _) => new UnauthorizedAccessException($"{Name} does not allow access to '{path}'.{details}"),
            (HttpStatusCode.NotFound, _) => NotFound(path),
            _ => new IOException($"{Name} reports an error for '{path}' ({(int)status}).{details}"),
        };
    }

    private IOException Exists(string path) => new($"There is another item with the name '{path}' on {Name}.");

    [GeneratedRegex("<Code>([^<]*)</Code>")]
    private static partial Regex ErrorCode();

    [GeneratedRegex("<Message>([^<]*)</Message>")]
    private static partial Regex ErrorMessage();

    [GeneratedRegex("<Region>([^<]*)</Region>")]
    private static partial Regex ErrorRegion();

    [GeneratedRegex("expect(?:ed|ing)[^<']*?(?:'|\\d{8}/)([a-z0-9-]+)")]
    private static partial Regex ExpectedRegion();

    [GeneratedRegex("<ETag>([^<]*)</ETag>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"^s3[.-](?:dualstack\.|fips\.)?([a-z0-9-]*[a-z][a-z0-9-]*)\.(?:[^.]+\.)+[a-z]+$", RegexOptions.IgnoreCase)]
    private static partial Regex RegionInHost();

    [GeneratedRegex("^(Content-(Type|Disposition|Language)|Cache-Control|Expires|x-amz-(meta-.*|storage-class|website-redirect-location|server-side-encryption(-aws-kms-key-id)?))$", RegexOptions.IgnoreCase)]
    private static partial Regex KeptHeader();
}
