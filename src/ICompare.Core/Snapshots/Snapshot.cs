using System.IO.Hashing;
using System.Security.Cryptography;
using ICompare.Core.Archives;
using ICompare.Core.Folders;
using ICompare.Core.Servers;

namespace ICompare.Core.Snapshots;

/// <summary>What to remember of a folder.</summary>
public sealed record SnapshotOptions
{
    /// <summary>True to read all files, so that every change can be found later, even if size and date stay the same.</summary>
    public bool ReadsContents { get; init; } = true;

    /// <summary>Which names to remember, see <see cref="NameFilter"/>.</summary>
    public string Filter { get; init; } = "";
}

/// <summary>What a new snapshot contains.</summary>
/// <param name="Problems">Files that could not be read, of which only size and date are known, and folders that could not be opened.</param>
public sealed record SnapshotResult(int Files, int Folders, long Size, IReadOnlyList<PlanProblem> Problems);

/// <summary>
/// How a folder looked at a certain time: the names, sizes, dates and fingerprints of everything in it, but not the contents.
/// It is a small file that can be compared with a folder like an archive.
/// </summary>
public sealed class Snapshot
{
    public const string Extension = ".icsnap";

    /// <summary>What to say if somebody wants more from a snapshot than it has.</summary>
    internal const string NoContents = "A snapshot does not contain the files themselves.";

    private static readonly char[] Separators = ['/', '\\'];

    internal Snapshot(string folder, DateTime createdUtc, bool hasContents, string filter, SnapshotNode root) =>
        (Folder, CreatedUtc, HasContents, Filter, Root) = (folder, createdUtc, hasContents, filter, root);

    /// <summary>The folder that it was made of.</summary>
    public string Folder { get; }

    public DateTime CreatedUtc { get; }

    /// <summary>True if it knows the fingerprints of the files.</summary>
    public bool HasContents { get; }

    /// <summary>The names that it was limited to, or empty.</summary>
    public string Filter { get; }

    internal SnapshotNode Root { get; }

    /// <param name="start">The first bytes of a file.</param>
    internal static bool Is(ReadOnlySpan<byte> start) => SnapshotFormat.Is(start);

    /// <summary>True if a path leads to a snapshot, or to a folder in one.</summary>
    public static bool Is(string path, CancellationToken cancellationToken = default) => Locate(path, cancellationToken) is not null;

    /// <summary>The snapshot that a path leads to or into, and the path in there. Null for all other paths.</summary>
    internal static (string File, string Inside)? Locate(string path, CancellationToken cancellationToken)
    {
        // Looking at the name first saves a question to the disk or a server.
        for (int start = 0; path.IndexOf(Extension, start, StringComparison.OrdinalIgnoreCase) is var found and >= 0; start = found + 1)
        {
            int end = found + Extension.Length;
            if (end < path.Length && !Separators.Contains(path[end])) continue;
            if (AnyPath.IsFile(path[..end], cancellationToken)) return (path[..end], path[end..].Trim(Separators));
        }

        return null;
    }

    /// <summary>The folder that a snapshot on this computer was made of. Empty for everything else.</summary>
    public static string FindFolder(string path)
    {
        if (ServerPath.Is(path) || Locate(path, default) is not { Inside.Length: 0 }) return "";
        try
        {
            return Open(path).Folder;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Opening it tells what is wrong.
            return "";
        }
    }

    /// <exception cref="NotSupportedException">It is no snapshot, or damaged.</exception>
    /// <exception cref="IOException">The file cannot be read.</exception>
    public static Snapshot Open(string path, CancellationToken cancellationToken = default)
    {
        using var stream = new FileStream(AnyPath.OpenFile(path, cancellationToken), FileAccess.Read);
        return SnapshotFormat.Read(stream, Path.GetFileName(path));
    }

    /// <summary>A folder in the snapshot.</summary>
    internal SnapshotNode? Find(string path)
    {
        ArchiveNode? folder = Root;
        foreach (string name in path.Split(Separators, StringSplitOptions.RemoveEmptyEntries)) folder = folder?.Find(name) is { IsFolder: true } child ? child : null;
        return (SnapshotNode?)folder;
    }

    /// <summary>Writes down how a folder looks now.</summary>
    /// <param name="folder">A folder, also in an archive or on a server.</param>
    /// <param name="file">Where to save the snapshot. An existing file is replaced as soon as the new one is complete.</param>
    /// <param name="progress">Receives the finished part, by bytes.</param>
    public static Task<SnapshotResult> CreateAsync(string folder, string file, SnapshotOptions options, IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => Create(folder, file, options, progress, cancellationToken), cancellationToken);

    private static SnapshotResult Create(string folder, string file, SnapshotOptions options, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var source = FolderSource.Open(CompareSide.Left, folder, cancellationToken);
        if (!source.CanOpen) throw new NotSupportedException("This is a snapshot already.");
        var root = FolderScanner.Scan(source, new NoFolder(CompareSide.Right), FolderCompareOptions.Default with { Filter = options.Filter }, null, cancellationToken);
        var createdUtc = DateTime.UtcNow;
        var items = FolderCompareSession.EnumerateItems(root).ToList();
        var reader = new Reader(source, progress, cancellationToken);
        if (options.ReadsContents) reader.Read([.. items.Where(item => item is not FolderNode && !item.IsLink && item.Problem is null)]);
        var snapshot = new Snapshot(source.Path, createdUtc, options.ReadsContents, options.Filter, reader.CreateNode(root));

        string target = Path.GetFullPath(file);
        string temporary = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew)) SnapshotFormat.Write(stream, snapshot);
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(target)) FileReplacer.Replace(temporary, target);
            else File.Move(temporary, target);
        }
        finally
        {
            File.Delete(temporary);
        }

        var problems = items.Where(item => item.Problem is not null).Select(item => new PlanProblem(item.GetPath(CompareSide.Left), item.Problem!));
        return new SnapshotResult(
            items.Count(item => item is not FolderNode), items.Count(item => item is FolderNode), root.GetSize(CompareSide.Left),
            [.. problems.Concat(reader.Problems).OrderBy(problem => problem.Path, StringComparer.OrdinalIgnoreCase)]);
    }

    /// <summary>Reads the files of a folder for a snapshot.</summary>
    private sealed class Reader(FolderSource source, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        // A file that somebody is just writing to never comes to an end.
        private const int MaxTries = 3;

        private readonly Dictionary<FolderItem, (FileDetails Details, byte[] Hash)> _contents = [];
        private readonly List<PlanProblem> _problems = [];
        private long _done;
        private long _total;

        public IReadOnlyList<PlanProblem> Problems => _problems;

        public void Read(IReadOnlyList<FolderItem> files)
        {
            _total = Math.Max(1, files.Sum(file => file.Left.Size));
            if (source.ReadsInOrder) source.OpenEach(files, (file, stream) => Read(file, () => stream, 1), cancellationToken);
            else
            {
                int threads = source.ParallelCalls ?? Math.Clamp(Environment.ProcessorCount, 2, 8);
                WorkQueue.ForEach(files, threads, file => Read(file, () => source.Open(file, cancellationToken), MaxTries), cancellationToken);
            }
        }

        private void Read(FolderItem file, Func<Stream> open, int tries)
        {
            try
            {
                var details = file.Left;
                for (int attempt = 1; ; attempt++)
                {
                    using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var crc = new Crc32();
                    using (var stream = open())
                    {
                        ContentComparer.ForEachBlock(
                            stream,
                            block =>
                            {
                                sha.AppendData(block);
                                crc.Append(block);
                            },
                            attempt == 1 ? bytes => progress?.Report(Math.Min(1, (double)Interlocked.Add(ref _done, bytes) / _total)) : null,
                            cancellationToken);
                    }

                    // Size, date and fingerprint have to belong to the same version.
                    var now = source.ReadDetails(file, cancellationToken) ?? throw new FileNotFoundException("The file was deleted meanwhile.");
                    if (now.GetStamp() != details.GetStamp())
                    {
                        if (attempt == tries) throw new IOException("Another program changes the file all the time.");
                        details = now;
                        continue;
                    }

                    lock (_contents) _contents.Add(file, (details with { Checksum = crc.GetCurrentHashAsUInt32() }, sha.GetHashAndReset()));
                    return;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                lock (_problems) _problems.Add(new PlanProblem(file.GetPath(CompareSide.Left), e.Message));
            }
        }

        public SnapshotNode CreateNode(FolderItem item)
        {
            string name = item.Parent is null ? "" : item.LeftName!;
            if (item is FolderNode folder) return new SnapshotNode(name, true, item.Left) { Problem = item.Problem, Children = [.. folder.Children.Select(CreateNode)] };
            if (_contents.TryGetValue(item, out var contents)) return new SnapshotNode(name, false, contents.Details) { Hash = contents.Hash };
            return new SnapshotNode(name, false, item.Left) { Problem = item.Problem, LinkTarget = item.IsLink ? source.GetLinkTarget(item, cancellationToken) : null };
        }
    }
}
