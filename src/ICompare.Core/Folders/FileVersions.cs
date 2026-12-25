using ICompare.Core.Text;

namespace ICompare.Core.Folders;

/// <summary>
/// The versions of the files in a comparison. Every file has to be opened for them, so they are read in the background,
/// and only when somebody wants to see them.
/// </summary>
/// <remarks>Files on servers and in archives have none, because they would have to be downloaded or unpacked.</remarks>
public sealed class FileVersions
{
    private const int BatchSize = 64;
    private const int Threads = 8;

    // Often enough to look as if it went on all the time.
    private static readonly TimeSpan UpdateInterval = TimeSpan.FromMilliseconds(150);

    private readonly FolderCompareSession _session;
    private readonly Lock _gate = new();

    // Without a version as long as a file is waiting.
    private readonly Dictionary<(FolderItem Item, CompareSide Side), (FileStamp Stamp, FileVersion? Version)> _known = [];

    // The last one comes first, because it is the one that the user looks at now.
    private readonly Stack<WaitingFile> _waiting = [];
    private bool _isReading;
    private bool _isStopped;

    internal FileVersions(FolderCompareSession session) => _session = session;

    /// <summary>Raised when more versions are known, where <see cref="Get"/> was called.</summary>
    public event EventHandler? Changed;

    /// <summary>True until all versions are known that somebody wanted.</summary>
    public bool IsReading
    {
        get
        {
            lock (_gate) return _isReading;
        }
    }

    /// <summary>Returns null if the version is not known yet. Then it is read, and <see cref="Changed"/> is raised.</summary>
    public FileVersion? Get(FolderItem item, CompareSide side)
    {
        lock (_gate)
        {
            if (Find(item, side) is { } version) return version;
            if (!Request(item, side)) return null;
        }

        Start();
        return null;
    }

    /// <summary>What is known about a file already. That is <see cref="FileVersion.None"/> if it was not read yet.</summary>
    internal FileVersion Peek(FolderItem item, CompareSide side)
    {
        lock (_gate) return Find(item, side) ?? FileVersion.None;
    }

    /// <summary>Reads the versions of all files that are not known yet.</summary>
    internal void RequestAll()
    {
        bool any = false;
        lock (_gate)
        {
            foreach (var item in FolderCompareSession.EnumerateItems(_session.Root))
            {
                foreach (var side in (ReadOnlySpan<CompareSide>)[CompareSide.Left, CompareSide.Right]) any |= Find(item, side) is null && Request(item, side);
            }
        }

        if (any) Start();
    }

    /// <summary>Does not read any more files, because nobody looks at this comparison any more.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            _isStopped = true;
            _waiting.Clear();
        }
    }

    private FileVersion? Find(FolderItem item, CompareSide side)
    {
        if (item is FolderNode || item.GetName(side) is not { } name || !FileVersion.IsPossible(name, item.GetDetails(side))) return FileVersion.None;
        return _known.TryGetValue((item, side), out var known) && known.Stamp == item.GetDetails(side).GetStamp() ? known.Version : null;
    }

    /// <summary>Returns false if the file is waiting already.</summary>
    private bool Request(FolderItem item, CompareSide side)
    {
        var stamp = item.GetDetails(side).GetStamp();
        if (_isStopped || (_known.TryGetValue((item, side), out var known) && known.Stamp == stamp)) return false;
        string? path = _session.GetPathOnDisk(item, side);
        _known[(item, side)] = (stamp, path is null ? FileVersion.None : null);
        if (path is not null) _waiting.Push(new WaitingFile(item, side, stamp, path));
        return true;
    }

    private async void Start()
    {
        lock (_gate)
        {
            if (_isReading) return;
            _isReading = true;
        }

        // Everything that is on the screen is asked for one after the other, and should be read together.
        await Task.Yield();
        long shown = 0;
        while (Take() is { Count: > 0 } files)
        {
            var versions = new FileVersion[files.Count];
            await Task.Run(() => Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = Threads }, i => versions[i] = FileVersion.Read(files[i].Path)));
            lock (_gate)
            {
                for (int i = 0; i < versions.Length; i++) _known[(files[i].Item, files[i].Side)] = (files[i].Stamp, versions[i]);
            }

            if (shown > 0 && Environment.TickCount64 - shown < UpdateInterval.TotalMilliseconds) continue;
            shown = Environment.TickCount64;
            Changed?.Invoke(this, EventArgs.Empty);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private List<WaitingFile> Take()
    {
        lock (_gate)
        {
            var files = new List<WaitingFile>();
            while (files.Count < BatchSize && _waiting.TryPop(out var file)) files.Add(file);
            if (files.Count == 0) _isReading = false;
            return files;
        }
    }

    private readonly record struct WaitingFile(FolderItem Item, CompareSide Side, FileStamp Stamp, string Path);
}
