using System.Runtime.CompilerServices;
using ICompare.Core.Archives;
using ICompare.Core.Servers;
using ICompare.Core.Text;

namespace ICompare.Core.Folders;

/// <summary>How the two sides of an item relate.</summary>
public enum ItemStatus : byte
{
    /// <summary>The contents still have to be compared.</summary>
    Pending,
    Same,

    /// <summary>Different, and both have the same date or cannot be ordered.</summary>
    Different,
    LeftNewer,
    RightNewer,
    LeftOnly,
    RightOnly,

    /// <summary>Could not be read, so nothing is known about it.</summary>
    Unreadable,

    /// <summary>The user does not care about it, whatever it contains.</summary>
    Ignored,
}

/// <summary>What is known about one side of an item without opening it.</summary>
/// <param name="Checksum">The CRC-32 of the contents. Only archives store it.</param>
/// <param name="CreatedTicks">When it was created. Only known for files that Windows can open itself.</param>
public readonly record struct FileDetails(
    long Size, long ModifiedTicks, FileAttributes Attributes, bool IsLink = false, uint? Checksum = null, long CreatedTicks = 0)
{
    public DateTime ModifiedUtc => new(ModifiedTicks, DateTimeKind.Utc);

    public DateTime CreatedUtc => new(CreatedTicks, DateTimeKind.Utc);

    /// <summary>Some file servers do not know this date and send a very old one instead.</summary>
    public bool HasCreated => CreatedTicks > ArchiveTree.NoDate.Ticks;

    /// <summary>False for example for a folder that is only part of the paths in an archive.</summary>
    public bool HasDate => ModifiedTicks > 0 && ModifiedTicks != ArchiveTree.NoDate.Ticks;

    /// <summary>What changes when the file gets another version.</summary>
    internal FileStamp GetStamp() => new(Size, ModifiedUtc);

    /// <summary>True for folders, but not for links to folders unless they were followed.</summary>
    internal bool IsFolder() => !IsLink && Attributes.HasFlag(FileAttributes.Directory);

    /// <summary>Reads the current details, or returns null if there is no such file or folder.</summary>
    /// <remarks>Links are described themselves and not what they point to.</remarks>
    public static FileDetails? Read(string path)
    {
        FileSystemInfo info = new FileInfo(path);
        if (!info.Exists) info = new DirectoryInfo(path);
        return info.Exists || info.LinkTarget is not null ? From(info) : null;
    }

    internal static FileDetails From(FileSystemInfo info)
    {
        // Cloud files and deduplicated files are also reparse points, but have no target and are read as usual.
        bool isLink = info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.LinkTarget is not null;
        long size = info is FileInfo file && !isLink ? file.Length : 0;
        return new FileDetails(size, info.LastWriteTimeUtc.Ticks, info.Attributes, isLink, CreatedTicks: info.CreationTimeUtc.Ticks);
    }
}

/// <summary>A file or link that exists on one or both sides.</summary>
public class FolderItem
{
    internal FolderItem(FolderNode? parent, string? leftName, string? rightName)
    {
        Parent = parent;
        LeftName = leftName;
        RightName = rightName;
    }

    /// <summary>The folder that contains the item. Null for the compared folders themselves.</summary>
    public FolderNode? Parent { get; internal set; }

    /// <summary>The name on the left, or null if there is no such item. Names can differ in case.</summary>
    public string? LeftName { get; internal set; }

    public string? RightName { get; internal set; }

    public FileDetails Left { get; internal set; }

    public FileDetails Right { get; internal set; }

    /// <summary>For folders on both sides this is a summary of what they contain.</summary>
    public virtual ItemStatus Status
    {
        get;
        internal set
        {
            field = value;
            IsSameText = false;
        }
    }

    /// <summary>True if both sides are the same only because the user compared them as text. Their bytes are different.</summary>
    public bool IsSameText { get; internal set; }

    /// <summary>Why the item could not be read or compared.</summary>
    public string? Problem { get; internal set; }

    /// <summary>True if the user does not care about this item, or about a folder around it.</summary>
    public bool IsIgnored { get; internal set; }

    public string Name => LeftName ?? RightName!;

    public bool IsLink => (LeftName is not null && Left.IsLink) || (RightName is not null && Right.IsLink);

    public string? GetName(CompareSide side) => side == CompareSide.Left ? LeftName : RightName;

    public bool Exists(CompareSide side) => GetName(side) is not null;

    public FileDetails GetDetails(CompareSide side) => side == CompareSide.Left ? Left : Right;

    /// <summary>The size of a file, or of all files in a folder.</summary>
    public virtual long GetSize(CompareSide side) => GetDetails(side).Size;

    /// <summary>The full path on a side. If the item does not exist there, this is where a copy would go.</summary>
    public string GetPath(CompareSide side)
    {
        string name = GetName(side) ?? Name;
        return Parent is null ? name : JoinPath(Parent.GetPath(side), name);
    }

    internal static string JoinPath(string folder, string name) => ServerPath.Is(folder) ? ServerPath.Join(folder, name) : Path.Join(folder, name);

    /// <summary>True if a path leads to something in a folder.</summary>
    public static bool Contains(string folder, string path)
    {
        if (!path.StartsWith(folder, ServerPath.Is(folder) ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)) return false;
        return path.Length > folder.Length && (folder[^1] is '/' or '\\' || path[folder.Length] is '/' or '\\');
    }

    /// <summary>The names from the compared folders down to this item, to find it again in another comparison.</summary>
    internal string GetRelativePath() => Parent is null ? "" : Parent.Parent is null ? Name : $"{Parent.GetRelativePath()}/{Name}";

    internal void Set(CompareSide side, string? name, FileDetails details)
    {
        if (side == CompareSide.Left) (LeftName, Left) = (name, details);
        else (RightName, Right) = (name, details);
    }
}

/// <summary>A folder that exists on one or both sides.</summary>
public sealed class FolderNode : FolderItem
{
    private StatusCounts _counts;
    private long _leftSize;
    private long _rightSize;

    internal FolderNode(FolderNode? parent, string? leftName, string? rightName)
        : base(parent, leftName, rightName)
    {
    }

    /// <summary>Folders first, then files, each sorted by name.</summary>
    public IReadOnlyList<FolderItem> Children { get; internal set; } = [];

    public override ItemStatus Status
    {
        get
        {
            if (IsIgnored) return ItemStatus.Ignored;
            if (LeftName is null) return ItemStatus.RightOnly;
            if (RightName is null) return ItemStatus.LeftOnly;
            if (HasDifferences) return ItemStatus.Different;
            if (Problem is not null || GetCount(ItemStatus.Unreadable) > 0) return ItemStatus.Unreadable;
            return GetCount(ItemStatus.Pending) > 0 ? ItemStatus.Pending : ItemStatus.Same;
        }
    }

    /// <summary>True if anything inside is known to be different.</summary>
    public bool HasDifferences
    {
        get
        {
            for (var status = ItemStatus.Different; status <= ItemStatus.RightOnly; status++)
            {
                if (GetCount(status) > 0) return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Counts everything below this folder with a status. A folder counts as an item itself only if it exists
    /// on one side or could not be read.
    /// </summary>
    public int GetCount(ItemStatus status) => _counts[(int)status];

    internal void Add(ItemStatus status, int count) => _counts[(int)status] += count;

    /// <summary>The size of all files in this folder that are part of the comparison.</summary>
    public override long GetSize(CompareSide side) => side == CompareSide.Left ? _leftSize : _rightSize;

    /// <summary>Adds the sizes of something in this folder to its own.</summary>
    internal void AddSizes(FolderItem child)
    {
        if (child.LeftName is not null) _leftSize += child.GetSize(CompareSide.Left);
        if (child.RightName is not null) _rightSize += child.GetSize(CompareSide.Right);
    }

    internal void ClearCounts() => (_counts, _leftSize, _rightSize) = (default, 0, 0);

    /// <summary>Changes the status of a file in this folder, and the counts of all folders around it.</summary>
    internal void SetStatus(FolderItem file, ItemStatus status)
    {
        if (file.Status == status) return;
        for (var folder = this; folder is not null; folder = folder.Parent)
        {
            folder.Add(file.Status, -1);
            folder.Add(status, 1);
        }

        file.Status = status;
    }

    [InlineArray(9)]
    private struct StatusCounts
    {
        private int _first;
    }
}
