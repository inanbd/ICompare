using System.Collections.Immutable;

namespace ICompare.Core.Folders;

public enum FolderCompareMode
{
    /// <summary>Same size and date mean same contents. Nothing is opened.</summary>
    SizeAndDate,

    /// <summary>Like <see cref="SizeAndDate"/>, but files of the same size with different dates are read.</summary>
    ContentsIfDateDiffers,

    /// <summary>Every pair of files with the same size is read.</summary>
    Contents,
}

/// <summary>The names of two items that belong together.</summary>
internal readonly record struct NamePair(string Left, string Right);

public sealed record FolderCompareOptions
{
    /// <summary>FAT drives and ZIP files store times only to two seconds.</summary>
    internal const long DateTolerance = 2 * TimeSpan.TicksPerSecond;

    private static readonly ImmutableHashSet<string> NoPaths = ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase);
    private static readonly ImmutableDictionary<string, ImmutableList<NamePair>> NoPairs = ImmutableDictionary.Create<string, ImmutableList<NamePair>>(StringComparer.OrdinalIgnoreCase);

    // Has to come after the fields that it needs.
    public static FolderCompareOptions Default { get; } = new();

    public FolderCompareMode Mode { get; init; } = FolderCompareMode.ContentsIfDateDiffers;

    /// <summary>See <see cref="NameFilter"/>.</summary>
    public string Filter { get; init; } = "";

    /// <summary>Which files to compare, by size and date.</summary>
    public DetailFilter Details { get; init; } = DetailFilter.None;

    /// <summary>True if only some files are wanted. Folders without any such file are then of no interest.</summary>
    public bool WantsOnlySomeFiles => !Details.IsEmpty || CreateNameFilter().HasIncludes;

    /// <summary>What the sides themselves are limited to. A snapshot does not know more than what it was made of.</summary>
    internal ImmutableList<string> SourceFilters { get; init; } = [];

    /// <summary>The relative paths of items that the user does not care about.</summary>
    internal ImmutableHashSet<string> Ignored { get; init; } = NoPaths;

    /// <summary>Items with different names that belong together, by the relative path of their folder.</summary>
    internal ImmutableDictionary<string, ImmutableList<NamePair>> Aligned { get; init; } = NoPairs;

    /// <summary>Leaves out what is only on the right, without looking into it.</summary>
    internal bool SkipsRightOnly { get; init; }

    internal NameFilter CreateNameFilter() => new([Filter, .. SourceFilters]);

    /// <summary>The same options for folders that have changed their sides.</summary>
    public FolderCompareOptions Swap() => Aligned.IsEmpty ? this : this with
    {
        Aligned = Aligned.ToImmutableDictionary(folder => folder.Key, folder => folder.Value.ConvertAll(pair => new NamePair(pair.Right, pair.Left)), StringComparer.OrdinalIgnoreCase),
    };

    internal ImmutableList<NamePair> GetAligned(FolderNode folder) =>
        !Aligned.IsEmpty && Aligned.TryGetValue(folder.GetRelativePath(), out var pairs) ? pairs : [];

    /// <summary>Lets two items belong together, or only takes older pairs with their names apart.</summary>
    internal FolderCompareOptions Align(FolderNode folder, NamePair names, bool isPair)
    {
        var pairs = GetAligned(folder).RemoveAll(pair => pair.Left == names.Left || pair.Right == names.Right);
        if (isPair) pairs = pairs.Add(names);
        string path = folder.GetRelativePath();
        return this with { Aligned = pairs.IsEmpty ? Aligned.Remove(path) : Aligned.SetItem(path, pairs) };
    }

    internal bool Ignores(FolderItem item) => Ignored.Count > 0 && Ignored.Contains(item.GetRelativePath());

    /// <summary>The status of a pair of files as far as it can be told without reading them.</summary>
    internal ItemStatus Judge(in FileDetails left, in FileDetails right)
    {
        if (left.Size != right.Size) return JudgeDates(left, right);
        if (left.Size == 0) return ItemStatus.Same;
        bool sameDate = JudgeDates(left, right) == ItemStatus.Different;

        // Two archives know this without reading anything.
        if (left.Checksum is { } leftChecksum && right.Checksum is { } rightChecksum)
        {
            if (leftChecksum != rightChecksum) return JudgeDates(left, right);
            if (Mode == FolderCompareMode.ContentsIfDateDiffers) return ItemStatus.Same;
        }

        return Mode switch
        {
            FolderCompareMode.Contents => ItemStatus.Pending,
            _ when sameDate => ItemStatus.Same,
            FolderCompareMode.ContentsIfDateDiffers => ItemStatus.Pending,
            _ => JudgeDates(left, right),
        };
    }

    /// <summary>The status of two files that are known to be different.</summary>
    internal static ItemStatus JudgeDates(in FileDetails left, in FileDetails right)
    {
        long difference = left.ModifiedTicks - right.ModifiedTicks;
        return Math.Abs(difference) <= DateTolerance ? ItemStatus.Different
            : difference > 0 ? ItemStatus.LeftNewer
            : ItemStatus.RightNewer;
    }
}
