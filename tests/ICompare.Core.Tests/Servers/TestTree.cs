using System.Text;

namespace ICompare.Core.Tests.Servers;

/// <summary>Files on a server as Linux has them: names are case-sensitive, there are links, and times have full seconds.</summary>
internal sealed class TestTree
{
    public const uint FolderKind = 0x4000;
    public const uint FileKind = 0x8000;
    public const uint LinkKind = 0xA000;
    public const uint PipeKind = 0x1000;

    /// <summary>The usual date of files, as in <see cref="Folders.TestFolders"/>.</summary>
    public static readonly DateTime BaseTime = new(2024, 5, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly Node _root = new(FolderKind | 0x1ED);

    public sealed class Node(uint mode)
    {
        /// <summary>The kind and the permissions.</summary>
        public uint Mode { get; set; } = mode;

        public uint Kind => Mode & 0xF000;

        public uint Modified { get; set; } = ToSeconds(DateTime.UtcNow);

        /// <summary>The bytes of a file, or where a link leads to.</summary>
        public byte[] Contents { get; set; } = [];

        public SortedDictionary<string, Node> Children { get; } = new(StringComparer.Ordinal);
    }

    public static uint ToSeconds(DateTime time) => (uint)new DateTimeOffset(time, TimeSpan.Zero).ToUnixTimeSeconds();

    /// <summary>Everything in a folder with contents and dates. Links are shown as "-> target" and folders end with a slash.</summary>
    public SortedDictionary<string, (string Text, DateTime Modified)> Read(string folder = "/")
    {
        var result = new SortedDictionary<string, (string, DateTime)>(StringComparer.Ordinal);
        lock (this) Visit(Find(folder, true)!, "");
        return result;

        void Visit(Node node, string prefix)
        {
            foreach (var (name, child) in node.Children)
            {
                string text = Encoding.UTF8.GetString(child.Contents);
                if (child.Kind == FolderKind) result[prefix + name + "/"] = ("", default);
                else result[prefix + name] = (child.Kind == LinkKind ? "-> " + text : text, DateTimeOffset.FromUnixTimeSeconds(child.Modified).UtcDateTime);
                Visit(child, prefix + name + "/");
            }
        }
    }

    public Node Write(string path, string text, int minutes = 0, uint mode = 0x1A4) => Write(path, Encoding.UTF8.GetBytes(text), minutes, mode);

    /// <summary>Creates or replaces a file together with the folders around it.</summary>
    public Node Write(string path, byte[] contents, int minutes = 0, uint mode = 0x1A4) =>
        Add(path, new Node(FileKind | mode) { Contents = contents, Modified = ToSeconds(BaseTime.AddMinutes(minutes)) });

    public Node Link(string path, string target) => Add(path, new Node(LinkKind | 0x1FF) { Contents = Encoding.UTF8.GetBytes(target), Modified = ToSeconds(BaseTime) });

    public Node CreateFolder(string path) => Add(path, new Node(FolderKind | 0x1ED));

    public Node Add(string path, Node node)
    {
        lock (this)
        {
            var folder = _root;
            string[] names = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            foreach (string name in names[..^1])
            {
                if (!folder.Children.TryGetValue(name, out var child)) folder.Children[name] = child = new Node(FolderKind | 0x1ED);
                folder = child;
            }

            return folder.Children[names[^1]] = node;
        }
    }

    public void Delete(string path)
    {
        lock (this) FindParent(path, out string name)!.Children.Remove(name);
    }

    /// <summary>Returns null if there is no such item.</summary>
    /// <param name="followsLast">True to go on if the item itself is a link.</param>
    public Node? Find(string path, bool followsLast, int depth = 0)
    {
        if (depth > 10) return null;
        var node = _root;
        string[] names = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < names.Length; i++)
        {
            if (!node.Children.TryGetValue(names[i], out var child)) return null;
            if (child.Kind == LinkKind && (i < names.Length - 1 || followsLast))
            {
                string target = Encoding.UTF8.GetString(child.Contents);
                string folder = "/" + string.Join('/', names[..i]);
                child = Find(target.StartsWith('/') ? target : $"{folder}/{target}", true, depth + 1);
                if (child is null) return null;
            }

            node = child;
        }

        return node;
    }

    /// <summary>The path without links, as far as it exists.</summary>
    public string Resolve(string path)
    {
        string result = "";
        foreach (string name in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            string next = $"{result}/{name}";
            string? target = Find(next, false) is { Kind: LinkKind } link ? Encoding.UTF8.GetString(link.Contents) : null;
            result = target is null ? next : Resolve(target.StartsWith('/') ? target : $"{result}/{target}");
        }

        return result.Length > 0 ? result : "/";
    }

    public Node? FindParent(string path, out string name)
    {
        int slash = path.TrimEnd('/').LastIndexOf('/');
        name = path.TrimEnd('/')[(slash + 1)..];
        return Find(path[..Math.Max(slash, 0)], true) is { Kind: FolderKind } folder ? folder : null;
    }
}
