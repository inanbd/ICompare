using ICompare.Core.Folders;

namespace ICompare.Core.Automation;

/// <summary>Days of the week.</summary>
[Flags]
public enum SyncDays
{
    None = 0,
    Monday = 1,
    Tuesday = 2,
    Wednesday = 4,
    Thursday = 8,
    Friday = 16,
    Saturday = 32,
    Sunday = 64,
    All = 127,
}

/// <summary>When folders are synchronised without anybody asking for it.</summary>
public sealed record SyncSchedule
{
    /// <summary>The minutes from one time to the next, all day long. Zero for once a day.</summary>
    public int EveryMinutes { get; init; }

    /// <summary>The time of day, if it happens once a day.</summary>
    public TimeOnly Time { get; init; } = new(20, 0);

    /// <summary>On which days, if it happens once a day.</summary>
    public SyncDays Days { get; init; } = SyncDays.All;
}

/// <summary>How the folders of a saved comparison are synchronised without a window.</summary>
/// <param name="Id">Stays the same if the comparison gets another name.</param>
public sealed record SyncJob(Guid Id, SyncMode Mode)
{
    public const int DefaultMaxLost = 50;

    /// <summary>
    /// How many files may be deleted or replaced by older ones. If it were more, nothing is done at all, because
    /// mostly something has gone wrong on the other side then.
    /// </summary>
    public int MaxLost { get; init; } = DefaultMaxLost;

    /// <summary>True to keep old versions for some days, so that it can be undone.</summary>
    public bool KeepsOldVersions { get; init; } = true;

    /// <summary>Null if it only starts from the command line or with a click.</summary>
    public SyncSchedule? Schedule { get; init; }

    /// <summary>True if files can disappear in a way of synchronising, or be replaced by older ones.</summary>
    public static bool CanLose(SyncMode mode) => mode is SyncMode.MirrorToLeft or SyncMode.MirrorToRight;

    /// <summary>What a way of synchronising does, as a title.</summary>
    public static string Describe(SyncMode mode) => mode switch
    {
        SyncMode.UpdateLeft => "Update the left side",
        SyncMode.UpdateRight => "Update the right side",
        SyncMode.UpdateBoth => "Update both sides",
        SyncMode.MirrorToLeft => "Make the left side like the right side",
        _ => "Make the right side like the left side",
    };

    /// <summary>False if somebody has edited the file by hand in a way that makes no sense.</summary>
    internal bool IsValid => Id != Guid.Empty && Enum.IsDefined(Mode) && MaxLost >= 0
        && Schedule is null or { EveryMinutes: > 0 and <= 24 * 60 } or { EveryMinutes: 0, Days: > SyncDays.None and <= SyncDays.All };
}
