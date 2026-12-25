using System.Text.Json.Serialization;

namespace ICompare.Core.Folders;

public enum DateLimit
{
    None,

    /// <summary>Changed since a certain time before now.</summary>
    Within,

    /// <summary>Not changed since a certain time before now.</summary>
    Before,

    /// <summary>Changed on one of the days from the first to the last one.</summary>
    Days,
}

public enum TimeUnit
{
    Hours,
    Days,
    Weeks,
    Months,
    Years,
}

/// <summary>
/// Chooses files by size and date. A pair of files belongs to the comparison if at least one of the two fits. Otherwise
/// a file with a new and an old version would look as if it was only on one side.
/// </summary>
public sealed record DetailFilter
{
    public static DetailFilter None { get; } = new();

    /// <summary>The fewest bytes that a file has, or null.</summary>
    public long? MinSize { get; init; }

    /// <summary>The most bytes that a file has, or null.</summary>
    public long? MaxSize { get; init; }

    public DateLimit Limit { get; init; }

    /// <summary>How long ago, for <see cref="DateLimit.Within"/> and <see cref="DateLimit.Before"/>.</summary>
    public int Count { get; init; } = 7;

    public TimeUnit Unit { get; init; } = TimeUnit.Days;

    /// <summary>The first day for <see cref="DateLimit.Days"/> in the time zone of the user, or null.</summary>
    public DateOnly? FirstDay { get; init; }

    /// <summary>The last day for <see cref="DateLimit.Days"/>, or null.</summary>
    public DateOnly? LastDay { get; init; }

    /// <summary>True if every file fits.</summary>
    [JsonIgnore]
    public bool IsEmpty => MinSize is null && MaxSize is null && (Limit == DateLimit.None || (Limit == DateLimit.Days && FirstDay is null && LastDay is null));

    /// <summary>Works out what the filter means at a certain moment.</summary>
    internal DetailCheck Resolve(DateTime nowUtc, TimeZoneInfo zone)
    {
        var (from, to) = Limit switch
        {
            DateLimit.Within => (GetStart(nowUtc, zone), DateTime.MaxValue),
            DateLimit.Before => (DateTime.MinValue, GetStart(nowUtc, zone)),
            DateLimit.Days => (FirstDay is { } first ? ToUtc(first, zone) : DateTime.MinValue, LastDay is { } last && last < DateOnly.MaxValue ? ToUtc(last.AddDays(1), zone) : DateTime.MaxValue),
            _ => (DateTime.MinValue, DateTime.MaxValue),
        };
        return new DetailCheck(MinSize ?? 0, MaxSize ?? long.MaxValue, from.Ticks, to.Ticks);
    }

    internal DetailCheck Resolve() => Resolve(DateTime.UtcNow, TimeZoneInfo.Local);

    private DateTime GetStart(DateTime nowUtc, TimeZoneInfo zone)
    {
        try
        {
            // A month and a year have no fixed length, so count in the calendar of the user.
            if (Unit is TimeUnit.Months or TimeUnit.Years)
            {
                var local = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone);
                return ToUtc(Unit == TimeUnit.Months ? local.AddMonths(-Count) : local.AddYears(-Count), zone);
            }

            return nowUtc - Count * (Unit switch { TimeUnit.Hours => TimeSpan.FromHours(1), TimeUnit.Weeks => TimeSpan.FromDays(7), _ => TimeSpan.FromDays(1) });
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or OverflowException)
        {
            return DateTime.MinValue; // Longer ago than anything.
        }
    }

    private static DateTime ToUtc(DateOnly day, TimeZoneInfo zone) => ToUtc(day.ToDateTime(TimeOnly.MinValue), zone);

    private static DateTime ToUtc(DateTime local, TimeZoneInfo zone)
    {
        // Some hours do not exist, because the clocks are put forward. Then the next one is meant.
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(30);
        return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone);
    }
}

/// <summary>A <see cref="DetailFilter"/> at a certain moment.</summary>
/// <param name="From">The first moment that fits, in ticks.</param>
/// <param name="To">The first moment that does not fit any more.</param>
internal readonly record struct DetailCheck(long MinSize, long MaxSize, long From, long To)
{
    public bool Matches(FolderItem item) => item.Problem is not null || (item.LeftName is not null && Matches(item.Left)) || (item.RightName is not null && Matches(item.Right));

    private bool Matches(in FileDetails file) => file.Size >= MinSize && file.Size <= MaxSize

        // It is better to show too much than to hide a file that may have changed.
        && (!file.HasDate || (file.ModifiedTicks >= From && file.ModifiedTicks < To));
}
