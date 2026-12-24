using System.Text.Json;

namespace ICompare.Core.Folders;

/// <summary>An old version of a file that was kept.</summary>
internal readonly record struct KeptFile(string Name, UndoState State);

/// <summary>
/// Writes down what an action does while it is running, so that it can be undone. Old versions of files are kept. Can be
/// used by many threads at the same time.
/// </summary>
public sealed class UndoRecorder : IDisposable
{
    private readonly UndoStore _store;
    private readonly StreamWriter _steps;
    private readonly bool _isNew;
    private readonly string _prefix = "";
    private readonly Lock _gate = new();
    private UndoEntry _entry;
    private int _keptCount;
    private int _files;
    private int _folders;
    private bool _isEmpty = true;

    /// <summary>Records a new action.</summary>
    internal UndoRecorder(UndoStore store, UndoEntry entry)
    {
        (_store, _entry, _isNew) = (store, entry, true);
        Directory.CreateDirectory(store.GetFilesFolder(entry));
        store.Write(entry);

        // Nobody can throw it away while this is open.
        _steps = new StreamWriter(new FileStream(store.GetStepsPath(entry), FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
    }

    /// <summary>Adds to a file what happens while an action is undone or done again.</summary>
    internal UndoRecorder(UndoStore store, UndoEntry entry, FileStream steps)
    {
        // Other old versions of the same action are still there.
        (_store, _entry, _prefix) = (store, entry, $"{Guid.NewGuid():N}-");
        _steps = new StreamWriter(steps, leaveOpen: true) { AutoFlush = true };
        steps.Seek(0, SeekOrigin.End);
        if (steps.Length > 0) _steps.WriteLine(); // The computer can have stopped in the middle of the last line.
    }

    /// <summary>Why something that was done cannot be undone, or null if everything can.</summary>
    internal string? Problem { get; private set; }

    /// <summary>Forgets the action if nothing was done.</summary>
    public void Dispose()
    {
        _steps.Dispose();
        if (!_isNew) return;
        try
        {
            if (_isEmpty) _store.Remove(_entry);
            else _store.Write(_entry = _entry with { Files = _files, Folders = _folders });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Then the list does not know how many files it was, but it can still be undone.
        }
    }

    /// <summary>True if the old version does not need more space, because it only has to be moved.</summary>
    internal bool CanTakeFrom(string path) => _store.CanTakeFrom(path);

    internal string GetPath(KeptFile kept) => Path.Join(_store.GetFilesFolder(_entry), kept.Name);

    /// <summary>Prepares a place for a file that will be moved there.</summary>
    internal KeptFile Reserve(FileDetails details, int? mode = null) => new($"{_prefix}{Interlocked.Increment(ref _keptCount)}", UndoState.From(details, mode));

    /// <summary>Copies a file that is about to be replaced or deleted.</summary>
    /// <param name="copied">Called with the number of bytes copied since the last call.</param>
    /// <exception cref="IOException">It could not be kept.</exception>
    internal KeptFile Keep(ChangeableFolder folder, string path, FileDetails details, Action<long> copied, CancellationToken cancellationToken)
    {
        var kept = Reserve(details, folder.ReadMode(path, cancellationToken));
        try
        {
            folder.Export(path, details, GetPath(kept), copied, cancellationToken);
            if (!UndoState.AreEqual(kept.State, folder.ReadDetails(path, cancellationToken))) throw new IOException("It was changed at the same time.");
            return kept;
        }
        catch (Exception e)
        {
            Discard(kept);
            if (e is not (IOException or UnauthorizedAccessException)) throw;
            throw new IOException($"The old version could not be kept, so the file was left alone. {e.Message}", e.HResult);
        }
    }

    /// <summary>Removes an old version that is not needed after all.</summary>
    internal void Discard(KeptFile kept) => DiskFolder.TryDelete(GetPath(kept));

    /// <param name="old">The version that was replaced, or null for a new file.</param>
    /// <param name="copyOf">Where the same contents still are, or null.</param>
    /// <param name="origin">Where the file was moved from, or null if it was copied.</param>
    internal void Written(string path, KeptFile? old, FileDetails now, UndoSource? copyOf, string? origin, FileDetails originDetails) =>
        Add(new UndoStep(UndoKind.File, UndoPhase.Copy, path)
        {
            Before = old?.State,
            Kept = old?.Name,
            After = UndoState.From(now),
            CopyOf = copyOf,
            Origin = origin,
            OriginState = origin is null ? null : UndoState.From(originDetails),
        });

    internal void Deleted(string path, KeptFile old) => Add(new UndoStep(UndoKind.File, UndoPhase.Delete, path) { Before = old.State, Kept = old.Name });

    internal void Lost(string path) => Add(new UndoStep(UndoKind.Lost, UndoPhase.Delete, path));

    internal void Moved(string origin, UndoState details, string path) =>
        Add(new UndoStep(UndoKind.Moved, UndoPhase.DeleteOriginals, path) { Origin = origin, OriginState = details }, files: 0); // It was counted when it was copied.

    internal void CreatedFolder(string path) => Add(new UndoStep(UndoKind.NewFolder, UndoPhase.CreateFolders, path), isFolder: true);

    internal void DeletedFolder(string path, FileDetails details, int? mode, UndoPhase phase) =>
        Add(new UndoStep(UndoKind.DeletedFolder, phase, path) { Before = UndoState.From(details, mode) }, isFolder: true);

    /// <param name="files">How many files are in it, if it is a folder.</param>
    internal void Recycled(string path, DateTime timeUtc, bool isFolder, int files) => Add(new UndoStep(UndoKind.Recycled, UndoPhase.Delete, path) { TimeUtc = timeUtc }, files, isFolder);

    internal void Renamed(string path, string newPath, bool isFolder) => Add(new UndoStep(UndoKind.Renamed, UndoPhase.Copy, newPath) { Origin = path }, isFolder ? 0 : 1, isFolder);

    internal void Changed(string path, FileDetails before, FileDetails after) =>
        Add(new UndoStep(UndoKind.Details, UndoPhase.Copy, path) { Before = UndoState.From(before), After = UndoState.From(after) }, before.IsFolder() ? 0 : 1, before.IsFolder());

    internal void Add(UndoStep step, int? files = null, bool isFolder = false)
    {
        string line = JsonSerializer.Serialize(step, UndoStore.LineOptions);
        lock (_gate)
        {
            _files += files ?? (isFolder ? 0 : 1);
            _folders += isFolder ? 1 : 0;
            _isEmpty = false;
            try
            {
                _steps.WriteLine(line);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // What was done is done.
                Problem ??= $"Not everything can be undone. {e.Message}";
            }
        }
    }
}
