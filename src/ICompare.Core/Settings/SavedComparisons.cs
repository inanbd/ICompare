using System.Collections.Immutable;
using System.Text.Json;
using ICompare.Core.Automation;
using ICompare.Core.Diff;
using ICompare.Core.Folders;
using ICompare.Core.Servers;
using ICompare.Core.Tidying;

namespace ICompare.Core.Settings;

/// <summary>A comparison that the user has given a name, with all that is needed to see it in the same way again.</summary>
/// <param name="Name">Upper and lower case make no difference.</param>
public sealed record SavedComparison(string Name, HistoryEntry Comparison)
{
    /// <summary>True if what is the same is hidden.</summary>
    public bool ShowsOnlyDifferences { get; init; }

    /// <summary>True if the numbers of lists count in Word files.</summary>
    public bool ComparesNumbers { get; init; }

    /// <summary>What counts in a text. Null if this is about something else, or if nobody has chosen it.</summary>
    public CompareOptions? Text { get; init; }

    /// <summary>How a text is tidied up before it is compared. Null if it is compared as it is.</summary>
    public TidyOptions? Tidy { get; init; }

    /// <summary>How folders are compared. Null like <see cref="Text"/>.</summary>
    public SavedFolderOptions? Folders { get; init; }

    /// <summary>How pictures are compared. Null like <see cref="Text"/>.</summary>
    public SavedPictureOptions? Pictures { get; init; }

    /// <summary>How the folders are synchronised without a window. Null if they are only compared.</summary>
    public SyncJob? Sync { get; init; }

    /// <summary>True if both are about the same files or folders, and show them in the same way with the same options.</summary>
    public bool IsSame(SavedComparison other) =>
        Comparison.IsSame(other.Comparison) && Comparison.Kind == other.Comparison.Kind && this == other with { Name = Name, Comparison = Comparison, Sync = Sync };
}

/// <summary>What the user chose in a comparison of folders.</summary>
public sealed record SavedFolderOptions
{
    public FolderCompareMode Mode { get; init; } = FolderCompareOptions.Default.Mode;

    /// <summary>Which names to compare, see <see cref="NameFilter"/>.</summary>
    public string Filter { get; init; } = "";

    /// <summary>Which sizes and dates to compare, or null for all.</summary>
    public DetailFilter? Details { get; init; }

    /// <summary>Which items are in the list.</summary>
    public ItemFilter Shown { get; init; }

    public FolderSort Sort { get; init; }

    /// <summary>The relative paths of items that do not count.</summary>
    public IReadOnlyList<string> Ignored { get; init; } = [];

    /// <summary>Items with different names that belong together.</summary>
    public IReadOnlyList<SavedPair> Aligned { get; init; } = [];

    public static SavedFolderOptions Create(FolderCompareOptions options, ItemFilter shown, FolderSort sort) => new()
    {
        Mode = options.Mode,
        Filter = options.Filter,
        Details = options.Details.IsEmpty ? null : options.Details,
        Shown = shown,
        Sort = sort,

        // In an order that does not depend on when they were chosen.
        Ignored = [.. options.Ignored.Order(StringComparer.OrdinalIgnoreCase)],
        Aligned = [.. options.Aligned.SelectMany(folder => folder.Value, (folder, pair) => new SavedPair(folder.Key, pair.Left, pair.Right))
            .OrderBy(pair => pair.Folder, StringComparer.OrdinalIgnoreCase).ThenBy(pair => pair.Left, StringComparer.Ordinal)],
    };

    public FolderCompareOptions ToCompareOptions() => FolderCompareOptions.Default with
    {
        Mode = Mode,
        Filter = Filter,
        Details = Details ?? DetailFilter.None,
        Ignored = FolderCompareOptions.Default.Ignored.Union(Ignored),
        Aligned = FolderCompareOptions.Default.Aligned.SetItems(
            Aligned.GroupBy(pair => pair.Folder, StringComparer.OrdinalIgnoreCase).Select(folder => KeyValuePair.Create(folder.Key, folder.Select(pair => new NamePair(pair.Left, pair.Right)).ToImmutableList()))),
    };

    // Lists are only equal to themselves otherwise.
    public bool Equals(SavedFolderOptions? other) => other is not null
        && (Mode, Filter, Details, Shown, Sort) == (other.Mode, other.Filter, other.Details, other.Shown, other.Sort)
        && Ignored.SequenceEqual(other.Ignored) && Aligned.SequenceEqual(other.Aligned);

    public override int GetHashCode() => HashCode.Combine(Mode, Filter, Shown, Sort, Ignored.Count, Aligned.Count);
}

/// <summary>Two items that belong together, although their names are different.</summary>
/// <param name="Folder">The relative path of the folder that they are in.</param>
public sealed record SavedPair(string Folder, string Left, string Right);

/// <summary>What the user chose in a comparison of pictures.</summary>
/// <param name="Layout">How both are shown. Only the app knows what this means.</param>
public sealed record SavedPictureOptions(string Layout, int Tolerance, bool HighlightsDifferences);

/// <summary>Keeps comparisons that have a name, until the user removes them.</summary>
public sealed class SavedComparisons(string path)
{
    private readonly JsonFile<Content> _file = new(path);

    /// <summary>The comparisons of the current user.</summary>
    public static SavedComparisons Default { get; } = new(SettingsFile.Default.GetPath("saved.json"));

    /// <summary>All comparisons in the order of their names.</summary>
    public IReadOnlyList<SavedComparison> Read() => [.. GetElements(_file.Read()).Select(Parse).OfType<SavedComparison>().OrderBy(comparison => comparison.Name, ServerListing.NameOrder)];

    /// <summary>
    /// Keeps a comparison, in the place of the one with the same name if there is one. If both are about the same folders,
    /// they are still synchronised in the same way. Otherwise files could be deleted that nobody had thought of.
    /// </summary>
    /// <exception cref="IOException">The comparisons cannot be saved.</exception>
    /// <exception cref="UnauthorizedAccessException">The comparisons cannot be saved.</exception>
    public void Save(SavedComparison comparison) => Change(elements =>
    {
        int index = elements.FindIndex(other => IsNamed(other, comparison.Name));
        if (comparison.Sync is null && index >= 0 && Parse(elements[index]) is { Sync: { } job } old && old.Comparison.IsSame(comparison.Comparison)) comparison = comparison with { Sync = job };
        var element = JsonSerializer.SerializeToElement(comparison, JsonFile.Options);
        if (index < 0) elements.Add(element);
        else elements[index] = element;
    });

    /// <summary>Changes how folders are synchronised without a window.</summary>
    /// <param name="job">Null to do that no longer.</param>
    /// <exception cref="IOException">The comparisons cannot be saved.</exception>
    /// <exception cref="UnauthorizedAccessException">The comparisons cannot be saved.</exception>
    public void SetSync(string name, SyncJob? job) => Change(elements =>
    {
        int index = elements.FindIndex(other => IsNamed(other, name));
        if (index >= 0) elements[index] = JsonSerializer.SerializeToElement(Parse(elements[index])! with { Sync = job }, JsonFile.Options);
    });

    /// <summary>Finds a comparison by its name, or by the number of its job. Returns null if there is none.</summary>
    public SavedComparison? Find(string nameOrJob)
    {
        var all = Read();
        return all.FirstOrDefault(comparison => AreEqual(comparison.Name, nameOrJob)) ?? (Guid.TryParse(nameOrJob, out var job) ? all.FirstOrDefault(comparison => comparison.Sync?.Id == job) : null);
    }

    /// <summary>Gives a comparison another name. One that had this name before is gone.</summary>
    /// <exception cref="IOException">The comparisons cannot be saved.</exception>
    /// <exception cref="UnauthorizedAccessException">The comparisons cannot be saved.</exception>
    public void Rename(string name, string newName) => Change(elements =>
    {
        if (elements.Select(Parse).FirstOrDefault(comparison => comparison is not null && AreEqual(comparison.Name, name)) is not { } found) return;
        elements.RemoveAll(other => IsNamed(other, name) || IsNamed(other, newName));
        elements.Add(JsonSerializer.SerializeToElement(found with { Name = newName }, JsonFile.Options));
    });

    /// <exception cref="IOException">The comparisons cannot be saved.</exception>
    /// <exception cref="UnauthorizedAccessException">The comparisons cannot be saved.</exception>
    public void Remove(string name) => Change(elements => elements.RemoveAll(other => IsNamed(other, name)));

    /// <summary>True if two names mean the same comparison.</summary>
    public static bool AreEqual(string name, string other) => string.Equals(name, other, StringComparison.CurrentCultureIgnoreCase);

    private void Change(Action<List<JsonElement>> change) => _file.Change(content =>
    {
        List<JsonElement> elements = [.. GetElements(content)];
        change(elements);
        return new Content { Comparisons = elements };
    });

    private static IReadOnlyList<JsonElement> GetElements(Content content) => content.Comparisons ?? [];

    private static bool IsNamed(JsonElement element, string name) => Parse(element) is { } comparison && AreEqual(comparison.Name, name);

    /// <summary>
    /// Returns null for something that this version does not understand. It comes from a newer one, or somebody edited the
    /// file by hand. Then it stays in the file as it is, and does not take the other comparisons with it.
    /// </summary>
    private static SavedComparison? Parse(JsonElement element)
    {
        try
        {
            return element.Deserialize<SavedComparison>(JsonFile.Options) is { Name.Length: > 0, Comparison: { Kind: not null, Left: not null, Right: not null, Base: not null, Output: not null } } comparison
                && comparison is { Text: null or { Unimportant: null or { Patterns: not null } }, Pictures: null or { Layout: not null } }
                && comparison.Folders is null or { Filter: not null, Ignored: not null, Aligned: not null }
                && comparison.Folders?.Ignored.Contains(null!) != true
                && comparison.Sync?.IsValid != false
                && comparison.Folders?.Aligned.All(pair => pair is { Folder: not null, Left: not null, Right: not null }) != false
                ? comparison : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record Content
    {
        public IReadOnlyList<JsonElement> Comparisons { get; init; } = [];
    }
}
