using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml.Linq;
using ICompare.Core.Servers;
using Microsoft.AspNetCore.Http;

namespace ICompare.Core.Tests.Servers;

/// <summary>A small WebDAV server with files in memory.</summary>
internal sealed class TestDavServer(TestDavServer.Kind style = TestDavServer.Kind.Simple, X509Certificate2? certificate = null) : TestWebServer(certificate)
{
    private static readonly XNamespace Dav = "DAV:";

    private readonly Dictionary<TestTree.Node, HashSet<string>> _notes = [];

    public enum Kind
    {
        /// <summary>Gives files the date of their arrival.</summary>
        Simple,

        /// <summary>Lets others set the date like the servers of Microsoft.</summary>
        Windows,

        /// <summary>Takes the date together with a file, and dislikes temporary files.</summary>
        Cloud,
    }

    public TestTree Files { get; } = new();

    /// <summary>The user name and password that are necessary, or null if nobody has to sign in.</summary>
    public string? Login { get; set; } = $"{TestServer.User}:{TestServer.Password}";

    /// <summary>True if everybody may read, and only users may change something.</summary>
    public bool IsOpenForReading { get; set; }

    /// <summary>True to calculate with the password instead of sending it.</summary>
    public bool UsesDigest { get; set; }

    /// <summary>The folder with the files. Everything else is a website.</summary>
    public string Home { get; set; } = "/";

    public override ServerAddress Address => new(TestServer.User, Host, Port, IsEncrypted ? ServerProtocol.WebDavs : ServerProtocol.WebDav);

    protected override void Answer(HttpContext context, string path)
    {
        string method = context.Request.Method;
        if (!IsAllowed(context, method is "GET" or "PROPFIND" or "OPTIONS" or "HEAD"))
        {
            context.Response.Headers.WWWAuthenticate = UsesDigest ? "Digest realm=\"test\", nonce=\"abc\", qop=\"auth\", algorithm=MD5" : "Basic realm=\"test\"";
            Reply(context, 401);
            return;
        }

        if (!(path + "/").StartsWith(Home, StringComparison.Ordinal))
        {
            Reply(context, method is "PROPFIND" ? 405 : 404, "<html>A website</html>", "text/html");
            return;
        }

        if (style == Kind.Cloud) context.Response.Headers["DAV"] = "1, 3, nextcloud-checksum-update";
        else if (method == "OPTIONS") context.Response.Headers["DAV"] = "1";
        byte[] body = method is "PUT" or "PROPPATCH" ? ReadBody(context) : [];
        (int Status, byte[] Contents) answer;
        lock (Files) answer = Handle(context, method, path, body); // Nobody else should have to wait while the answer is on its way.
        context.Response.StatusCode = answer.Status;
        if (answer.Status == 207) context.Response.ContentType = "application/xml; charset=utf-8";
        if (answer.Contents.Length == 0) return; // Many answers must not have contents, not even empty ones.
        context.Response.ContentLength = answer.Contents.Length;
        context.Response.Body.Write(answer.Contents);
    }

    private (int Status, byte[] Contents) Handle(HttpContext context, string method, string path, byte[] body)
    {
        var node = Files.Find(path, true);
        var parent = path == "/" ? null : Files.FindParent(path, out _);
        switch (method)
        {
            case "OPTIONS":
                return (200, []);
            case "PROPFIND":
                return node is null ? (404, []) : (207, Describe(context, path.TrimEnd('/'), node));
            case "GET" when node?.Kind == TestTree.FileKind:
                return (200, node.Contents);
            case "GET":
                return (node is null ? 404 : 405, []);
            case "MKCOL":
                if (node is not null) return (405, []);
                if (parent is null) return (409, []);
                Files.CreateFolder(path);
                return (201, []);
            case "DELETE":
                if (node is null) return (404, []);
                Files.Delete(path);
                return (204, []);
            case "PUT":
                if (parent is null) return (409, []);
                if (node?.Kind == TestTree.FolderKind) return (405, []);
                if (node is not null && context.Request.Headers.IfNoneMatch == "*") return (412, []);
                var file = new TestTree.Node(TestTree.FileKind | 0x1A4) { Contents = body };
                if (style == Kind.Cloud && context.Request.Headers["X-OC-Mtime"].ToString() is { Length: > 0 } date)
                {
                    file.Modified = uint.Parse(date, CultureInfo.InvariantCulture);
                    context.Response.Headers["X-OC-Mtime"] = "accepted";
                }

                Files.Add(path, file);
                return (node is null ? 201 : 204, []);
            case "MOVE":
                string target = Uri.UnescapeDataString(new Uri(context.Request.Headers["Destination"]!).AbsolutePath);
                if (node is null) return (404, []);
                if (Files.FindParent(target, out _) is null) return (409, []);
                bool exists = Files.Find(target, true) is not null;
                if (exists && context.Request.Headers["Overwrite"] == "F") return (412, []);
                Files.Delete(path);
                Files.Add(target, node);
                return (exists ? 204 : 201, []);
            case "PROPPATCH":
                return node is null ? (404, []) : (207, Change(path, node, body));
            default:
                return (405, []);
        }
    }

    private byte[] Describe(HttpContext context, string path, TestTree.Node node)
    {
        var items = new List<XElement> { Describe(path, node) };
        if (context.Request.Headers["Depth"] == "1") items.AddRange(node.Children.Select(child => Describe($"{path}/{child.Key}", child.Value)));
        return Write(items);
    }

    private static XElement Describe(string path, TestTree.Node node)
    {
        bool isFolder = node.Kind == TestTree.FolderKind;
        return new XElement(Dav + "response",
            new XElement(Dav + "href", string.Join('/', path.Split('/').Select(Uri.EscapeDataString)) + (isFolder ? "/" : "")),
            new XElement(Dav + "propstat",
                new XElement(Dav + "prop",
                    new XElement(Dav + "resourcetype", isFolder ? new XElement(Dav + "collection") : null),
                    isFolder ? null : new XElement(Dav + "getcontentlength", node.Contents.Length),
                    new XElement(Dav + "getlastmodified", DateTimeOffset.FromUnixTimeSeconds(node.Modified).ToString("R", CultureInfo.InvariantCulture))),
                new XElement(Dav + "status", "HTTP/1.1 200 OK")));
    }

    private byte[] Change(string path, TestTree.Node node, byte[] body)
    {
        foreach (var property in XElement.Load(new MemoryStream(body)).Descendants(Dav + "prop").Elements())
        {
            var notes = _notes.TryGetValue(node, out var known) ? known : _notes[node] = [];
            if (property.Parent!.Parent!.Name == Dav + "remove") notes.Remove(property.Name.LocalName);
            else if (style == Kind.Windows && property.Name.LocalName == "Win32LastModifiedTime") node.Modified = TestTree.ToSeconds(DateTime.ParseExact(property.Value, "R", CultureInfo.InvariantCulture));
            else notes.Add(property.Name.LocalName);
        }

        return Write([new XElement(Dav + "response", new XElement(Dav + "href", path), new XElement(Dav + "status", "HTTP/1.1 200 OK"))]);
    }

    /// <summary>The names of all properties that somebody has left behind.</summary>
    public string[] GetNotes()
    {
        lock (Files) return [.. _notes.Values.SelectMany(notes => notes)];
    }

    private static byte[] Write(List<XElement> items) => Encoding.UTF8.GetBytes(
        new XDeclaration("1.0", "utf-8", null) + new XElement(Dav + "multistatus", new XAttribute(XNamespace.Xmlns + "d", "DAV:"), items).ToString(SaveOptions.DisableFormatting));

    private bool IsAllowed(HttpContext context, bool isReading)
    {
        if (Login is null || (isReading && IsOpenForReading)) return true;
        string header = context.Request.Headers.Authorization.ToString();
        if (!UsesDigest) return header == "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Login));
        if (!header.StartsWith("Digest ", StringComparison.Ordinal)) return false;
        var fields = header[7..].Split(',').Select(field => field.Trim().Split('=', 2)).ToDictionary(field => field[0], field => field[1].Trim('"'));
        string[] login = Login.Split(':', 2);
        string first = Hash($"{login[0]}:test:{login[1]}"), second = Hash($"{context.Request.Method}:{fields["uri"]}");
        return fields["username"] == login[0] && fields["response"] == Hash($"{first}:abc:{fields["nc"]}:{fields["cnonce"]}:auth:{second}");

        static string Hash(string text) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(text)));
    }
}
