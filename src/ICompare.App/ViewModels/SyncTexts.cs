using System.Globalization;
using ICompare.Core.Automation;

namespace ICompare.App.ViewModels;

/// <summary>Words for automatic synchronising that are used in more than one place.</summary>
internal static class SyncTexts
{
    private const SyncDays Weekdays = SyncDays.Monday | SyncDays.Tuesday | SyncDays.Wednesday | SyncDays.Thursday | SyncDays.Friday;

    /// <summary>All days of the week, beginning with the one that the user is used to.</summary>
    public static IReadOnlyList<SyncDays> Days { get; } =
        [.. Enumerable.Range(0, 7).Select(i => (SyncDays)(1 << ((i + (int)CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek + 6) % 7)))];

    /// <summary>For example "every day at 22:00".</summary>
    public static string Describe(SyncSchedule? schedule) => schedule switch
    {
        null => "only when you start it",
        { EveryMinutes: > 0 } => DescribeInterval(schedule.EveryMinutes),
        { Days: SyncDays.All } => $"every day at {schedule.Time:t}",
        { Days: Weekdays } => $"from Monday to Friday at {schedule.Time:t}",
        _ => $"on {JoinWords(Days.Where(day => schedule.Days.HasFlag(day)).Select(day => day.ToString()))} at {schedule.Time:t}",
    };

    /// <summary>For example "every 2 hours".</summary>
    public static string DescribeInterval(int minutes) => minutes switch
    {
        1 => "every minute",
        60 => "every hour",
        _ when minutes % 60 == 0 => $"every {minutes / 60} hours",
        _ => $"every {minutes} minutes",
    };

    /// <summary>When a job was at work and what came out of it.</summary>
    public static string Describe(SyncRun? run) => run switch
    {
        null => "It has not run yet",
        { Outcome: SyncOutcome.Running } => $"Running since {FolderTexts.FormatTime(run.StartedUtc)}",
        _ => $"Last run {FolderTexts.FormatTime(run.StartedUtc)}: {run.Summary}",
    };

    private static string JoinWords(IEnumerable<string> words) => words.ToList() switch
    {
        [.. var first, var last] when first.Count > 0 => $"{string.Join(", ", first)} and {last}",
        var one => string.Concat(one),
    };
}
