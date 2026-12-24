namespace ICompare.Core.Folders;

/// <summary>What happened to a file or folder.</summary>
public enum UndoKind
{
    /// <summary>A file was created, replaced or deleted.</summary>
    File,

    /// <summary>A file is only at its new place now.</summary>
    Moved,
    NewFolder,
    DeletedFolder,

    /// <summary>A file, or a folder with everything in it, is in the Recycle Bin.</summary>
    Recycled,
    Renamed,

    /// <summary>The date or the attributes are different.</summary>
    Details,

    /// <summary>Something is gone for good, like a link.</summary>
    Lost,
}

/// <summary>Steps of the same action that do not depend on each other. The later ones have to be undone first.</summary>
internal enum UndoPhase
{
    Delete,
    CreateFolders,
    Copy,
    DeleteOriginals,
}

/// <summary>A file or folder at some moment.</summary>
/// <param name="Mode">The permissions on a server, or null.</param>
internal sealed record UndoState(long Size, long ModifiedTicks, FileAttributes Attributes, int? Mode = null)
{
    public static UndoState From(FileDetails details, int? mode = null) => new(details.Size, details.ModifiedTicks, details.Attributes, mode);

    /// <summary>True if a file is still the same one.</summary>
    public static bool AreEqual(UndoState? state, FileDetails? details) => details is not { } now
        ? state is null
        : state is not null && !now.IsLink && !now.IsFolder() && now.Size == state.Size && now.ModifiedTicks == state.ModifiedTicks;
}

/// <summary>One thing that was done, with all that is needed to take it back.</summary>
internal sealed record UndoStep(UndoKind Kind, UndoPhase Phase, string Path)
{
    /// <summary>How it was before, or null if there was nothing.</summary>
    public UndoState? Before { get; init; }

    /// <summary>How it was afterwards, or null if there was nothing.</summary>
    public UndoState? After { get; init; }

    /// <summary>The name of the file that has the old contents.</summary>
    public string? Kept { get; init; }

    /// <summary>The old path of something that was moved or renamed.</summary>
    public string? Origin { get; init; }

    /// <summary>How the file was in its old place.</summary>
    public UndoState? OriginState { get; init; }

    /// <summary>When it went to the Recycle Bin.</summary>
    public DateTime? TimeUtc { get; init; }
}
