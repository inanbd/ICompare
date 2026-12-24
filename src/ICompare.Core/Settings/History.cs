namespace ICompare.Core.Settings;

/// <summary>A comparison that the user has opened.</summary>
/// <param name="Kind">How the files were shown. Only the app knows what this means.</param>
/// <param name="Base">For a merge, the file that both sides started from, or empty.</param>
/// <param name="Output">For a merge, where the result goes, or empty.</param>
/// <param name="IsKindChosen">True if the user chose the kind, and not the files.</param>
public sealed record HistoryEntry(string Kind, string Left, string Right, string Base = "", string Output = "", bool IsKindChosen = false)
{
    public DateTime LastUsedUtc { get; init; }

    /// <summary>True if another entry is about the same files or folders, whenever and however they were compared.</summary>
    public bool IsSame(HistoryEntry other) =>
        AreEqual(Left, other.Left) && AreEqual(Right, other.Right) && AreEqual(Base, other.Base) && AreEqual(Output, other.Output);

    private static bool AreEqual(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return a.Length == b.Length;
        try
        {
            return AnyPath.AreEqual(a, b);
        }
        catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException)
        {
            return a == b;
        }
    }
}

/// <summary>Remembers what the user has compared, the latest first.</summary>
public sealed class History(string path)
{
    /// <summary>Enough to find something again, and few enough to look through.</summary>
    public const int Capacity = 100;

    private readonly JsonFile<Content> _file = new(path);

    /// <summary>The history of the current user.</summary>
    public static History Default { get; } = new(SettingsFile.Default.GetPath("history.json"));

    public IReadOnlyList<HistoryEntry> Read() => GetEntries(_file.Read());

    /// <summary>Puts a comparison at the front. If it was there already, it only moves.</summary>
    public void Add(HistoryEntry entry)
    {
        try
        {
            _file.Change(content => new Content { Comparisons = [entry, .. GetEntries(content).Where(other => !other.IsSame(entry)).Take(Capacity - 1)] });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not worth to interrupt what the user is doing.
        }
    }

    /// <exception cref="IOException">The history cannot be saved.</exception>
    /// <exception cref="UnauthorizedAccessException">The history cannot be saved.</exception>
    public void Remove(HistoryEntry entry) =>
        _file.Change(content => new Content { Comparisons = [.. GetEntries(content).Where(other => !other.IsSame(entry))] });

    /// <exception cref="IOException">The history cannot be saved.</exception>
    /// <exception cref="UnauthorizedAccessException">The history cannot be saved.</exception>
    public void Clear() => _file.Change(_ => new Content());

    // The file can be damaged, or come from another version.
    private static HistoryEntry[] GetEntries(Content content) =>
        [.. (content.Comparisons ?? []).Where(entry => entry is { Kind: not null, Left: not null, Right: not null, Base: not null, Output: not null })];

    private sealed record Content
    {
        public IReadOnlyList<HistoryEntry> Comparisons { get; init; } = [];
    }
}
