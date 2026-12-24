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

public sealed record FolderCompareOptions
{
    /// <summary>FAT drives and ZIP files store times only to two seconds.</summary>
    internal const long DateTolerance = 2 * TimeSpan.TicksPerSecond;

    public static FolderCompareOptions Default { get; } = new();

    public FolderCompareMode Mode { get; init; } = FolderCompareMode.ContentsIfDateDiffers;

    /// <summary>See <see cref="NameFilter"/>.</summary>
    public string Filter { get; init; } = "";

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
