using ICompare.Core.Archives;
using ICompare.Core.Folders;

namespace ICompare.Core.Snapshots;

/// <summary>A file or folder as it was when a snapshot was made.</summary>
internal sealed class SnapshotNode(string name, bool isFolder, FileDetails details) : ArchiveNode(name, isFolder, details)
{
    /// <summary>The SHA-256 of the contents, or null if they were not read.</summary>
    public byte[]? Hash { get; init; }

    /// <summary>Where a link leads to.</summary>
    public string? LinkTarget { get; init; }
}
