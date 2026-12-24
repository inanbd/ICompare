using ICompare.Core.Folders;

namespace ICompare.Core.Archives;

/// <summary>A file or folder in an archive.</summary>
internal sealed class ArchiveNode(string name, bool isFolder, FileDetails details)
{
    public string Name => name;

    public bool IsFolder => isFolder;

    public FileDetails Details { get; internal set; } = details;

    /// <summary>What a folder contains: folders first, then files, each sorted by name.</summary>
    public IReadOnlyList<ArchiveNode> Children { get; internal set; } = [];

    /// <summary>Why the file must not be used.</summary>
    public string? Problem { get; init; }

    /// <summary>Tells the archive where to find the contents.</summary>
    public long Position { get; init; }

    public long PackedSize { get; init; }

    /// <summary>How a ZIP archive has packed the file.</summary>
    public ushort Method { get; init; }

    /// <summary>True if the contents cannot be read without a password.</summary>
    public bool IsProtected { get; init; }

    /// <summary>Finds a file or folder with exactly this name.</summary>
    public ArchiveNode? Find(string childName, bool isFolder)
    {
        int low = 0, high = Children.Count - 1;
        while (low <= high)
        {
            int middle = (low + high) / 2;
            int order = Compare(Children[middle], childName, isFolder);
            if (order == 0) return Children[middle];
            if (order < 0) low = middle + 1;
            else high = middle - 1;
        }

        return null;
    }

    /// <summary>
    /// Finds a file or folder that is part of a path. If there is none with exactly this name, one counts that is the
    /// same for Windows, which ignores upper and lower case, and dots and spaces at the end.
    /// </summary>
    public ArchiveNode? Find(string childName) =>
        Find(childName, isFolder: true) ?? Find(childName, isFolder: false)
        ?? Children.FirstOrDefault(child => child.Name.Equals(childName, StringComparison.OrdinalIgnoreCase))
        ?? Children.FirstOrDefault(child => child.Name.TrimEnd('.', ' ').Equals(childName, StringComparison.OrdinalIgnoreCase));

    internal static int Compare(ArchiveNode a, ArchiveNode b) => Compare(a, b.Name, b.IsFolder);

    private static int Compare(ArchiveNode a, string name, bool isFolder) =>
        a.IsFolder != isFolder ? (a.IsFolder ? -1 : 1) : FolderScanner.CompareNames(a.Name, name);
}
