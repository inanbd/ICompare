using ICompare.Core.Folders;

namespace ICompare.Core.Tests.Folders;

/// <summary>Two folders on disk, and a stand-in for the Recycle Bin.</summary>
public sealed class TestFolders : IDisposable, IRecycleBin
{
    public static readonly DateTime Noon = new(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly string _base = Directory.CreateTempSubdirectory("icompare-folders").FullName;

    public TestFolders()
    {
        Left = Directory.CreateDirectory(Path.Combine(_base, "left")).FullName;
        Right = Directory.CreateDirectory(Path.Combine(_base, "right")).FullName;
        Outside = Directory.CreateDirectory(Path.Combine(_base, "outside")).FullName;
    }

    public string Left { get; }
    public string Right { get; }
    public string Outside { get; }

    /// <summary>What was moved to the Recycle Bin, as paths relative to the folder that holds both sides.</summary>
    public List<string> Recycled { get; } = [];

    /// <summary>False to delete files for good, as on a network drive.</summary>
    public bool HasRecycleBin { get; set; } = true;

    /// <summary>Paths that the Recycle Bin refuses.</summary>
    public HashSet<string> Locked { get; } = [];

    public void Dispose()
    {
        // Links must be skipped, because Windows would follow them, even in circles.
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var info in new DirectoryInfo(_base).EnumerateFileSystemInfos("*", options)) info.Attributes &= ~FileAttributes.ReadOnly;

        Directory.Delete(_base, recursive: true);
    }

    public string GetRoot(CompareSide side) => side == CompareSide.Left ? Left : Right;

    /// <param name="minutes">Modification time, relative to noon.</param>
    public string Write(CompareSide side, string path, string text, double minutes = 0)
    {
        string full = Path.Combine(GetRoot(side), path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
        File.SetLastWriteTimeUtc(full, Noon.AddMinutes(minutes));
        return full;
    }

    public void WriteBoth(string path, string text, double minutes = 0)
    {
        Write(CompareSide.Left, path, text, minutes);
        Write(CompareSide.Right, path, text, minutes);
    }

    public async Task<FolderCompareSession> Open(FolderCompareOptions? options = null)
    {
        var session = await FolderCompareSession.OpenAsync(Left, Right, options ?? FolderCompareOptions.Default);
        await session.CompareContentsAsync();
        return session;
    }

    /// <summary>Every file with its text and date, and every folder with a null text.</summary>
    public SortedDictionary<string, (string? Text, DateTime Modified)> Read(CompareSide side)
    {
        string root = GetRoot(side);
        var result = new SortedDictionary<string, (string?, DateTime)>(StringComparer.Ordinal);
        foreach (var info in new DirectoryInfo(root).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            string path = Path.GetRelativePath(root, info.FullName).Replace('\\', '/');
            result[path] = info is FileInfo ? (File.ReadAllText(info.FullName), info.LastWriteTimeUtc) : (null, default);
        }

        return result;
    }

    public static FolderItem Find(FolderCompareSession session, string path)
    {
        FolderItem item = session.Root;
        foreach (string name in path.Split('/')) item = ((FolderNode)item).Children.Single(child => child.Name == name);
        return item;
    }

    /// <summary>Describes the whole tree, to compare one session with another.</summary>
    public static string Describe(FolderCompareSession session)
    {
        var lines = FolderCompareSession.EnumerateItems(session.Root).Prepend(session.Root).Select(item =>
        {
            string counts = item is FolderNode folder
                ? $"{string.Join(',', Enum.GetValues<ItemStatus>().Select(folder.GetCount))} {folder.GetSize(CompareSide.Left)} {folder.GetSize(CompareSide.Right)}"
                : $"{(item.LeftName is null ? "-" : $"{item.Left.Size}@{item.Left.ModifiedTicks}")} {(item.RightName is null ? "-" : $"{item.Right.Size}@{item.Right.ModifiedTicks}")}";
            return $"{item.GetPath(CompareSide.Left)} | {item.LeftName} | {item.RightName} | {item.Status} | {counts}";
        });

        // Together, all files are as large as the compared folders.
        var files = FolderCompareSession.EnumerateItems(session.Root).Where(item => item is not FolderNode).ToList();
        Assert.Equal(files.Where(file => file.LeftName is not null).Sum(file => file.Left.Size), session.Root.GetSize(CompareSide.Left));
        Assert.Equal(files.Where(file => file.RightName is not null).Sum(file => file.Right.Size), session.Root.GetSize(CompareSide.Right));
        return string.Join('\n', lines);
    }

    bool IRecycleBin.IsAvailable(string folder) => HasRecycleBin;

    void IRecycleBin.Recycle(IReadOnlyList<string> paths)
    {
        foreach (string path in paths)
        {
            if (Locked.Contains(path)) continue;
            Recycled.Add(Path.GetRelativePath(_base, path).Replace('\\', '/'));
            string target = Path.Combine(_base, $"bin{Recycled.Count}");
            if (File.Exists(path)) File.Move(path, target);
            else Directory.Move(path, target);
        }
    }

    IReadOnlyList<PlanProblem> IRecycleBin.Restore(IReadOnlyCollection<RecycledItem> items)
    {
        var problems = new List<PlanProblem>();
        foreach (var item in items)
        {
            string bin = Path.Combine(_base, $"bin{Recycled.LastIndexOf(Path.GetRelativePath(_base, item.Path).Replace('\\', '/')) + 1}");
            if (File.Exists(bin)) File.Move(bin, item.Path);
            else if (Directory.Exists(bin)) Directory.Move(bin, item.Path);
            else problems.Add(new PlanProblem(item.Path, "It is not in the Recycle Bin any more."));
        }

        return problems;
    }
}
