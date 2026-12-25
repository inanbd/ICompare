using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using ICompare.Core.Servers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace ICompare.Core.Tests.Servers;

/// <summary>A small storage in memory that works like S3.</summary>
internal sealed class TestStorage(X509Certificate2? certificate = null) : TestWebServer(certificate)
{
    private const string UploadPrefix = "upload-";

    private static readonly string[] KeptHeaders = ["Content-Type", "Content-Disposition", "Content-Language", "Cache-Control"];

    private int _lastUpload;

    /// <param name="Headers">What the storage tells about the file besides its contents.</param>
    public sealed record StoredFile(byte[] Contents, DateTime Arrived, Dictionary<string, string> Headers)
    {
        public string Tag { get; init; } = $"\"{Convert.ToHexStringLower(MD5.HashData(Contents))}\"";
    }

    /// <summary>All files with their full names, for example "bucket/folder/file".</summary>
    public ConcurrentDictionary<string, StoredFile> Files { get; } = new(StringComparer.Ordinal);

    public HashSet<string> Buckets { get; } = ["files"];

    /// <summary>The large files that are not complete yet.</summary>
    public ConcurrentDictionary<string, SortedDictionary<int, byte[]>> Uploads { get; } = new();

    /// <summary>The secret key.</summary>
    public string Password { get; set; } = TestServer.Password;

    public string Region { get; set; } = "us-east-1";

    /// <summary>True if everybody may read, without a key.</summary>
    public bool IsPublic { get; set; }

    /// <summary>False if it does not know how to create a file only if there is none.</summary>
    public bool KnowsConditions { get; set; } = true;

    /// <summary>The names of all files that everybody may read, also if the storage is not public.</summary>
    public HashSet<string> PublicFiles { get; } = [];

    public int PageSize { get; set; } = 1000;

    public override ServerAddress Address => new(TestServer.User, Host, Port, IsEncrypted ? ServerProtocol.S3 : ServerProtocol.S3Http);

    protected override void Answer(HttpContext context, string path)
    {
        var (request, query) = (context.Request, context.Request.Query);
        string method = request.Method, name = path.TrimStart('/');
        string[] parts = name.Split('/', 2);
        var (bucket, key) = (parts[0], parts.Length > 1 ? parts[1] : "");
        byte[] body = method is "PUT" or "POST" ? ReadBody(context) : [];
        if (!IsAllowed(context, method, body)) return;
        if (bucket.Length == 0)
        {
            ReplyXml(context, new XElement("ListAllMyBucketsResult", new XElement("Buckets", Buckets.Order().Select(item => new XElement("Bucket", new XElement("Name", item), new XElement("CreationDate", "2024-05-01T12:00:00.000Z"))))));
            return;
        }

        if (!Buckets.Contains(bucket))
        {
            Fail(context, 404, "NoSuchBucket");
        }
        else if (key.Length == 0)
        {
            List(context, bucket);
        }
        else if (method == "POST" && query.ContainsKey("uploads"))
        {
            string id = $"{UploadPrefix}{Interlocked.Increment(ref _lastUpload)}/+=";
            Uploads[id] = [];
            Store(context, id, new StoredFile([], DateTime.UtcNow, ReadHeaders(request)), IsForAll(request));
            ReplyXml(context, new XElement("InitiateMultipartUploadResult", new XElement("UploadId", id)));
        }
        else if (query["uploadId"].ToString() is { Length: > 0 } upload)
        {
            ContinueUpload(context, name, upload, body);
        }
        else if (method == "PUT")
        {
            Write(context, name, body);
        }
        else if (method == "DELETE")
        {
            Files.TryRemove(name, out _);
            Reply(context, 204);
        }
        else if (!Files.TryGetValue(name, out var file))
        {
            Fail(context, 404, "NoSuchKey");
        }
        else if (query.ContainsKey("acl"))
        {
            XNamespace instance = "http://www.w3.org/2001/XMLSchema-instance";
            ReplyXml(context, new XElement("AccessControlPolicy", new XElement("AccessControlList", !PublicFiles.Contains(name) ? null
                : new XElement("Grant", new XElement("Grantee", new XAttribute(instance + "type", "Group"), new XElement("URI", "http://acs.amazonaws.com/groups/global/AllUsers")), new XElement("Permission", "READ")))));
        }
        else
        {
            foreach (var (header, value) in file.Headers) context.Response.Headers[header] = value;
            context.Response.Headers.ETag = file.Tag;
            context.Response.Headers.LastModified = file.Arrived.ToString("R", CultureInfo.InvariantCulture);
            context.Response.ContentLength = file.Contents.Length;
            if (method == "GET") context.Response.Body.Write(file.Contents);
        }
    }

    private void Write(HttpContext context, string name, byte[] body)
    {
        var request = context.Request;
        if (request.Headers["x-amz-copy-source"].ToString() is { Length: > 0 } source)
        {
            if (!Files.TryGetValue(Uri.UnescapeDataString(source).TrimStart('/'), out var old))
            {
                Fail(context, 404, "NoSuchKey");
                return;
            }

            Files[name] = old with { Arrived = DateTime.UtcNow };
            ReplyXml(context, new XElement("CopyObjectResult", new XElement("ETag", old.Tag)));
            return;
        }

        if (request.Headers.ContentMD5.ToString() is { Length: > 0 } checksum && checksum != Convert.ToBase64String(MD5.HashData(body))) Fail(context, 400, "BadDigest");
        else if (MayCreate(context, name)) Store(context, name, new StoredFile(body, DateTime.UtcNow, ReadHeaders(request)), IsForAll(request));
    }

    private bool MayCreate(HttpContext context, string name)
    {
        if (context.Request.Headers.IfNoneMatch != "*") return true;
        if (!KnowsConditions) Fail(context, 501, "NotImplemented");
        else if (Files.ContainsKey(name)) Fail(context, 412, "PreconditionFailed");
        else return true;
        return false;
    }

    private void Store(HttpContext context, string name, StoredFile file, bool isPublic)
    {
        Files[name] = file;
        if (isPublic) PublicFiles.Add(name);
        else PublicFiles.Remove(name);
        context.Response.Headers.ETag = file.Tag;
    }

    private void ContinueUpload(HttpContext context, string name, string id, byte[] body)
    {
        var request = context.Request;
        if (!Uploads.TryGetValue(id, out var parts))
        {
            Fail(context, 404, "NoSuchUpload");
        }
        else if (request.Method == "PUT")
        {
            bool isCopy = request.Headers["x-amz-copy-source"].ToString() is { Length: > 0 };
            if (isCopy)
            {
                long[] range = [.. request.Headers["x-amz-copy-source-range"].ToString()["bytes=".Length..].Split('-').Select(long.Parse)];
                body = Files[Uri.UnescapeDataString(request.Headers["x-amz-copy-source"].ToString()).TrimStart('/')].Contents[(int)range[0]..((int)range[1] + 1)];
            }

            lock (parts) parts[int.Parse(request.Query["partNumber"]!, CultureInfo.InvariantCulture)] = body;
            string tag = $"\"{Convert.ToHexStringLower(MD5.HashData(body))}\"";
            context.Response.Headers.ETag = tag;
            if (isCopy) ReplyXml(context, new XElement("CopyPartResult", new XElement("ETag", tag)));
        }
        else if (request.Method == "DELETE")
        {
            Uploads.TryRemove(id, out _);
            Files.TryRemove(id, out _);
            Reply(context, 204);
        }
        else if (MayCreate(context, name))
        {
            var tags = XElement.Load(new MemoryStream(body)).Descendants("ETag").Select(tag => tag.Value);
            if (!tags.SequenceEqual(parts.Values.Select(part => $"\"{Convert.ToHexStringLower(MD5.HashData(part))}\"")))
            {
                Fail(context, 400, "InvalidPart");
                return;
            }

            Files.TryRemove(id, out var start);
            Uploads.TryRemove(id, out _);
            Store(context, name, new StoredFile([.. parts.Values.SelectMany(part => part)], DateTime.UtcNow, start!.Headers) { Tag = $"\"many-{parts.Count}\"" }, PublicFiles.Remove(id));
            ReplyXml(context, new XElement("CompleteMultipartUploadResult", new XElement("ETag", Files[name].Tag)));
        }
    }

    private void List(HttpContext context, string bucket)
    {
        var query = context.Request.Query;
        string prefix = query["prefix"].ToString(), delimiter = query["delimiter"].ToString(), start = query["continuation-token"].ToString();
        int count = Math.Min(PageSize, int.Parse(query["max-keys"]!, CultureInfo.InvariantCulture));
        var entries = Files.Keys.Where(name => name.StartsWith($"{bucket}/{prefix}", StringComparison.Ordinal)).Select(name => name[(bucket.Length + 1)..])
            .Select(key => delimiter.Length > 0 && key.IndexOf(delimiter, prefix.Length, StringComparison.Ordinal) is >= 0 and var end ? key[..(end + 1)] + "\0" : key)
            .Distinct().Order(StringComparer.Ordinal).Where(key => start.Length == 0 || string.CompareOrdinal(key, start[1..]) > 0).ToList();
        ReplyXml(context, new XElement("ListBucketResult",
            new XElement("EncodingType", "url"), new XElement("IsTruncated", entries.Count > count ? "true" : "false"),
            entries.Count > count ? new XElement("NextContinuationToken", "/" + entries[count - 1].TrimEnd('\0') + (entries[count - 1].EndsWith('\0') ? "~" : "")) : null,
            entries.Take(count).Select(key => key.EndsWith('\0')
                ? new XElement("CommonPrefixes", new XElement("Prefix", Encode(key.TrimEnd('\0'))))
                : new XElement("Contents", new XElement("Key", Encode(key)), new XElement("LastModified", Files[$"{bucket}/{key}"].Arrived.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)),
                    new XElement("Size", Files[$"{bucket}/{key}"].Contents.Length)))));

        static string Encode(string key) => WebUtility.UrlEncode(key).Replace("%2F", "/", StringComparison.Ordinal);
    }

    /// <summary>Checks the signature by signing the same request again.</summary>
    private bool IsAllowed(HttpContext context, string method, byte[] body)
    {
        var request = context.Request;
        string actual = request.Headers.Authorization.ToString();
        if (actual.Length == 0) return (IsPublic && method is "GET" or "HEAD") || !Fail(context, 403, "AccessDenied");
        string[] scope = actual[(actual.IndexOf('=') + 1)..actual.IndexOf(',')].Split('/');
        if (scope[0] != TestServer.User) return !Fail(context, 403, "InvalidAccessKeyId");
        if (scope[2] != Region) return !Fail(context, 400, "AuthorizationHeaderMalformed", new XElement("Region", Region));
        string hash = request.Headers["x-amz-content-sha256"].ToString();
        if (hash != S3Signer.Hash(body) && (hash != S3Signer.Unsigned || !IsEncrypted)) return !Fail(context, 400, "XAmzContentSHA256Mismatch");
        var date = DateTime.ParseExact(request.Headers["x-amz-date"].ToString(), "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        var copy = new HttpRequestMessage(new HttpMethod(method), $"{request.Scheme}://{request.Host}{context.Features.Get<IHttpRequestFeature>()!.RawTarget}");
        foreach (var header in request.Headers.Where(header => header.Key.StartsWith("x-amz-", StringComparison.OrdinalIgnoreCase) && header.Key.ToLowerInvariant() is not ("x-amz-date" or "x-amz-content-sha256")))
        {
            copy.Headers.TryAddWithoutValidation(header.Key, header.Value.ToString());
        }

        new S3Signer(TestServer.User, Password).Sign(copy, Region, hash, date);
        return copy.Headers.Authorization!.ToString() == actual || !Fail(context, 403, "SignatureDoesNotMatch");
    }

    private static bool IsForAll(HttpRequest request) => request.Headers["x-amz-acl"] == "public-read";

    private static Dictionary<string, string> ReadHeaders(HttpRequest request) => request.Headers
        .Where(header => KeptHeaders.Contains(header.Key, StringComparer.OrdinalIgnoreCase) || header.Key.StartsWith("x-amz-meta-", StringComparison.OrdinalIgnoreCase) || header.Key.Equals("x-amz-storage-class", StringComparison.OrdinalIgnoreCase))
        .ToDictionary(header => header.Key, header => header.Value.ToString(), StringComparer.OrdinalIgnoreCase);

    public static bool Fail(HttpContext context, int status, string code, params XElement[] more)
    {
        context.Response.Headers.RetryAfter = "0"; // Tests have no time.
        return Reply(context, status, context.Request.Method == "HEAD" ? "" : new XElement("Error", new XElement("Code", code), new XElement("Message", "This is " + code + "."), more).ToString(SaveOptions.DisableFormatting));
    }

    private static void ReplyXml(HttpContext context, XElement element)
    {
        XNamespace space = "http://s3.amazonaws.com/doc/2006-03-01/";
        foreach (var item in element.DescendantsAndSelf()) item.Name = space + item.Name.LocalName;
        Reply(context, 200, "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" + element.ToString(SaveOptions.DisableFormatting));
    }
}
