using System.IO.Compression;
using System.Text.Json;
using ICompare.Core.Archives;
using ICompare.Core.Folders;

namespace ICompare.Core.Snapshots;

/// <summary>
/// How a snapshot is stored: a line that says what it is, and then JSON that is packed with GZip. Other programs can read
/// it too, and nothing in it is needed to understand it.
/// </summary>
internal static class SnapshotFormat
{
    private const int Version = 1;

    // Each folder takes two levels, one for itself and one for what is in it.
    private const int MaxDepth = 1000;

    private static ReadOnlySpan<byte> Signature => "ICompare snapshot\n"u8;

    /// <param name="start">The first bytes of a file.</param>
    public static bool Is(ReadOnlySpan<byte> start) => start.StartsWith(Signature);

    public static void Write(Stream file, Snapshot snapshot)
    {
        file.Write(Signature);
        using var packed = new GZipStream(file, CompressionLevel.Optimal, leaveOpen: true);
        using var json = new Utf8JsonWriter(packed, new JsonWriterOptions { MaxDepth = MaxDepth });
        json.WriteStartObject();
        json.WriteNumber("version", Version);
        json.WriteString("folder", snapshot.Folder);
        json.WriteString("created", snapshot.CreatedUtc);
        json.WriteBoolean("contents", snapshot.HasContents);
        json.WriteString("filter", snapshot.Filter);
        WriteItem(snapshot.Root);
        json.WriteEndObject();

        void WriteItem(SnapshotNode item)
        {
            var details = item.Details;
            if (item.Name.Length > 0) json.WriteString("name", item.Name);
            json.WriteString("date", new DateTime(details.ModifiedTicks, DateTimeKind.Utc));
            if (details.Attributes != 0) json.WriteNumber("attributes", (int)details.Attributes);
            if (item.Problem is not null) json.WriteString("problem", item.Problem);
            if (details.IsLink) json.WriteString("link", item.LinkTarget ?? "");
            if (item.IsFolder)
            {
                json.WriteStartArray("items");
                foreach (var child in item.Children.Cast<SnapshotNode>())
                {
                    json.WriteStartObject();
                    WriteItem(child);
                    json.WriteEndObject();
                }

                json.WriteEndArray();
                if (json.BytesPending > 64 * 1024) json.Flush();
                return;
            }

            json.WriteNumber("size", details.Size);
            if (details.Checksum is { } checksum) json.WriteNumber("crc32", checksum);
            if (item.Hash is not null) json.WriteBase64String("sha256", item.Hash);
        }
    }

    /// <exception cref="NotSupportedException">It is no snapshot, or damaged, or from a newer version of this program.</exception>
    public static Snapshot Read(Stream file, string name)
    {
        byte[] start = new byte[Signature.Length];
        if (file.ReadAtLeast(start, start.Length, throwOnEndOfStream: false) < start.Length || !Is(start)) throw new NotSupportedException($"{name} is not a snapshot.");
        try
        {
            using var unpacked = new MemoryStream();
            using (var packed = new GZipStream(file, CompressionMode.Decompress, leaveOpen: true)) packed.CopyTo(unpacked);
            var json = new Utf8JsonReader(unpacked.GetBuffer().AsSpan(0, (int)unpacked.Length), new JsonReaderOptions { MaxDepth = MaxDepth });
            return Read(ref json);
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException or FormatException or ArgumentException)
        {
            throw new NotSupportedException($"{name} is damaged, or was made with a newer version of ICompare.", e);
        }
    }

    private static Snapshot Read(ref Utf8JsonReader json)
    {
        json.Read();
        int version = 0;
        string folder = "", filter = "";
        var created = default(DateTime);
        bool hasContents = false;
        var root = ReadItem(ref json, (ref Utf8JsonReader value, string property) =>
        {
            switch (property)
            {
                case "version": version = value.GetInt32(); break;
                case "folder": folder = value.GetString()!; break;
                case "created": created = value.GetDateTime().ToUniversalTime(); break;
                case "contents": hasContents = value.GetBoolean(); break;
                case "filter": filter = value.GetString()!; break;
            }
        });
        if (version != Version || !root.IsFolder) throw new JsonException();
        return new Snapshot(folder, created, hasContents, filter, root);
    }

    private delegate void PropertyReader(ref Utf8JsonReader value, string property);

    /// <param name="readOther">Gets properties that items do not have.</param>
    private static SnapshotNode ReadItem(ref Utf8JsonReader json, PropertyReader? readOther = null)
    {
        if (json.TokenType != JsonTokenType.StartObject) throw new JsonException();
        string name = "";
        string? problem = null, link = null;
        long size = 0;
        var date = default(DateTime);
        var attributes = default(FileAttributes);
        uint? checksum = null;
        byte[]? hash = null;
        List<SnapshotNode>? children = null;
        while (json.Read() && json.TokenType == JsonTokenType.PropertyName)
        {
            string property = json.GetString()!;
            json.Read();
            switch (property)
            {
                case "name": name = json.GetString()!; break;
                case "date": date = json.GetDateTime().ToUniversalTime(); break;
                case "attributes": attributes = (FileAttributes)json.GetInt32(); break;
                case "problem": problem = json.GetString(); break;
                case "link": link = json.GetString(); break;
                case "size": size = json.GetInt64(); break;
                case "crc32": checksum = json.GetUInt32(); break;
                case "sha256": hash = json.GetBytesFromBase64(); break;
                case "items":
                    if (json.TokenType != JsonTokenType.StartArray) throw new JsonException();
                    children = [];
                    while (json.Read() && json.TokenType != JsonTokenType.EndArray)
                    {
                        var child = ReadItem(ref json);
                        if (child.Name.Length == 0 || child.Name.Contains('/') || child.Name is "." or "..") throw new JsonException();
                        children.Add(child);
                    }

                    break;
                default:
                    readOther?.Invoke(ref json, property);
                    json.Skip();
                    break;
            }
        }

        var details = new FileDetails(size, date.Ticks, attributes, link is not null, checksum);
        return new SnapshotNode(name, children is not null, details)
        {
            Problem = problem, LinkTarget = link, Hash = hash,
            Children = children is null ? [] : [.. children.Order(Comparer<ArchiveNode>.Create(ArchiveNode.Compare))], // They are found by their order.
        };
    }
}
