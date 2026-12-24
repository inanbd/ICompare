using ICompare.Core.Folders;

namespace ICompare.Core.Archives;

/// <summary>Turns the paths in an archive, which come in any order, into folders with files.</summary>
internal sealed class ArchiveTree
{
    /// <summary>For files without a date, or with one that Windows cannot store. ZIP cannot store earlier dates.</summary>
    internal static readonly DateTime NoDate = new(1980, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private const int MaxDepth = 200;
    private const int MaxLength = 30_000;

    // Folders are found by their path. Archives do not have to mention them.
    private readonly Dictionary<string, (ArchiveNode Node, List<ArchiveNode> Children)> _folders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (ArchiveNode Node, List<ArchiveNode> Children)>.AlternateLookup<ReadOnlySpan<char>> _byPath;
    private readonly ArchiveNode _root = new("", true, FolderDetails(NoDate));

    public ArchiveTree()
    {
        _folders.Add("", (_root, []));
        _byPath = _folders.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    public void AddFolder(string path, DateTime? modifiedUtc)
    {
        // A folder that leads out of the archive is dropped. Its files are kept and marked.
        if (Clean(path) is not { Length: > 0 } clean) return;
        GetFolder(clean).Node.Details = FolderDetails(modifiedUtc);
    }

    /// <param name="create">Makes the file, given its name and why it must not be used.</param>
    public void AddFile(string path, Func<string, string?, ArchiveNode> create)
    {
        if (Clean(path) is { } clean)
        {
            if (clean.Length == 0) return;
            int slash = clean.LastIndexOf('/');
            GetFolder(clean.AsSpan(0, Math.Max(slash, 0))).Children.Add(create(clean[(slash + 1)..], null));
            return;
        }

        // Show the file, so that nobody misses it, but in a way that cannot do harm.
        string name = string.Concat(path.Take(200).Select(c => c is '/' or '\\' or '\0' ? '_' : c));
        _folders[""].Children.Add(create(name, $"The archive has an unsafe path for this file, so ICompare does not open it: {path.Replace('\0', '?')}"));
    }

    public ArchiveNode Build()
    {
        foreach (var (node, children) in _folders.Values)
        {
            // The same path can be there twice, after a file was added again. The last one counts.
            var sorted = children.Order(Comparer<ArchiveNode>.Create(ArchiveNode.Compare)).ToArray();
            int count = 0;
            foreach (var child in sorted)
            {
                if (count > 0 && ArchiveNode.Compare(sorted[count - 1], child) == 0) count--;
                sorted[count++] = child;
            }

            node.Children = count == sorted.Length ? sorted : sorted[..count];
        }

        return _root;
    }

    /// <summary>A date that Windows can store and that this program can calculate with.</summary>
    public static long GetTicks(DateTime? modifiedUtc) => (modifiedUtc is { Year: > 1601 and < 9999 } date ? date : NoDate).Ticks;

    private static FileDetails FolderDetails(DateTime? modifiedUtc) => new(0, GetTicks(modifiedUtc), FileAttributes.Directory);

    private (ArchiveNode Node, List<ArchiveNode> Children) GetFolder(ReadOnlySpan<char> path)
    {
        if (_byPath.TryGetValue(path, out var folder)) return folder;
        int slash = path.LastIndexOf('/');
        var parent = GetFolder(path[..Math.Max(slash, 0)]);
        var node = new ArchiveNode(path[(slash + 1)..].ToString(), true, FolderDetails(null));
        parent.Children.Add(node);
        _folders.Add(path.ToString(), folder = (node, []));
        return folder;
    }

    /// <summary>
    /// Brings a path into the form "folder/file". Returns null if it leads out of the archive or cannot be a path.
    /// A drive like "C:" counts as a folder name, which Windows does not accept later.
    /// </summary>
    private static string? Clean(string path)
    {
        // Some programs for Windows write backslashes, although the ZIP format does not allow them.
        path = path.Replace('\\', '/');
        if (path.Length > MaxLength || path.Contains('\0')) return null;

        bool isClean = true;
        int depth = 0;
        foreach (var part in path.AsSpan().Split('/'))
        {
            var name = path.AsSpan()[part];
            if (name is "..") return null;
            if (name is "" or ".") isClean = false;
            else depth++;
        }

        if (depth > MaxDepth) return null;
        return isClean ? path : string.Join('/', path.Split('/').Where(name => name is not ("" or ".")));
    }
}
