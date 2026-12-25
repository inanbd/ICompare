using ICompare.Core;
using ICompare.Core.Folders;

namespace ICompare.App.ViewModels;

/// <summary>Words for folder comparisons that are used in more than one place.</summary>
internal static class FolderTexts
{
    public static string FormatSize(long bytes) => SizeText.Format(bytes);

    public static string Name(FolderColumn column) => column == FolderColumn.ProductVersion ? "Product version" : column.ToString();

    /// <summary>Which sizes and dates are compared, in a few words. Empty if all of them are.</summary>
    public static string Describe(DetailFilter filter)
    {
        string count = $"{filter.Count:N0} ", unit = filter.Unit.ToString().ToLowerInvariant();
        string date = filter.Limit switch
        {
            DateLimit.Within when filter.Count == 1 => $"last {unit[..^1]}",
            DateLimit.Within => $"last {count}{unit}",
            DateLimit.Before => $"older than {count}{(filter.Count == 1 ? unit[..^1] : unit)}",
            DateLimit.Days when filter.FirstDay == filter.LastDay && filter.FirstDay is { } day => $"{day:d}",
            DateLimit.Days => JoinLimits(filter.FirstDay?.ToString("d"), filter.LastDay?.ToString("d"), "since"),
            _ => "",
        };
        return string.Join(", ", new[] { date, JoinLimits(Format(filter.MinSize), Format(filter.MaxSize), "from") }.Where(text => text.Length > 0));

        // Exactly as it was typed.
        static string? Format(long? size) => size is null ? null : FilterViewModel.Split(size) is var (text, unit) ? $"{text} {FilterViewModel.SizeUnits.First(known => known.Key == unit).Value}" : null;

        static string JoinLimits(string? first, string? last, string start) =>
            first is null ? last is null ? "" : $"up to {last}" : last is null ? $"{start} {first}" : $"{first} – {last}";
    }

    public static string Count(int count, string noun) => CountText.Format(count, noun);

    /// <summary>A time in the last days, as short as possible.</summary>
    public static string FormatTime(DateTime utc)
    {
        var time = utc.ToLocalTime();
        return time.Date == DateTime.Today ? $"today at {time:t}" : time.Date == DateTime.Today.AddDays(-1) ? $"yesterday at {time:t}" : $"{time:d} at {time:t}";
    }

    /// <summary>The same as the beginning of a sentence.</summary>
    public static string FormatTimeAlone(DateTime utc) => FormatTime(utc) is var text && char.IsLower(text[0]) ? $"{char.ToUpperInvariant(text[0])}{text[1..]}" : text;

    /// <summary>Leaves out the middle of a long path, because its end says the most.</summary>
    public static string Shorten(string path, int length = 44)
    {
        if (path.Length <= length) return path;
        ReadOnlySpan<char> separators = ['/', '\\'];
        path = path.TrimEnd('/', '\\');

        // The drive or server stays, and as many of the last folders as there is room for.
        int scheme = path.IndexOf("://", StringComparison.Ordinal), start = scheme >= 0 ? scheme + 3 : path.StartsWith(@"\\", StringComparison.Ordinal) ? 2 : 0;
        int head = path.AsSpan(start).IndexOfAny(separators) + start;
        if (head < start) return path;
        int first = Math.Clamp(path.Length - (length - head - 2), head + 1, path.Length - 1), tail = path.AsSpan(first).IndexOfAny(separators);
        tail = tail < 0 ? path.AsSpan().LastIndexOfAny(separators) : tail + first;
        return tail <= head ? path : $"{path[..(head + 1)]}…{path[tail..]}";
    }

    /// <summary>How much an action has changed. Empty if that is not known.</summary>
    public static string Describe(UndoEntry entry) =>
        string.Join(", ", new[] { entry.Files > 0 ? Count(entry.Files, "file") : "", entry.Folders > 0 ? Count(entry.Folders, "folder") : "" }.Where(text => text.Length > 0));

    /// <summary>How many files an item stands for on a side.</summary>
    public static int CountFiles(FolderItem item, CompareSide side) => item is FolderNode folder
        ? FolderCompareSession.EnumerateItems(folder).Count(child => child is not FolderNode && child.Exists(side))
        : 1;

    /// <summary>What came out of comparing contents, in parts.</summary>
    public static IEnumerable<string> Describe(ContentSummary summary)
    {
        if (summary.Total == 0) yield return "There was nothing to compare";
        if (summary.Different > 0) yield return $"{summary.Different:N0} different";
        if (summary.Same > 0) yield return $"{summary.Same:N0} the same";
        if (summary.SameText > 0) yield return $"{summary.SameText:N0} with the same text, but not equal byte by byte";
        if (summary.Unreadable > 0) yield return $"{summary.Unreadable:N0} could not be read";
    }

    /// <summary>Explains the status of one item, for the status bar and for screen readers.</summary>
    public static string Describe(FolderItem item)
    {
        if (item.Problem is { } problem) return problem;
        string kind = item is FolderNode ? "folder" : item.IsLink ? "link" : "file";
        return item.Status switch
        {
            ItemStatus.Pending => "Not compared yet",
            ItemStatus.Same when item.IsSameText => "The same text, but not equal byte by byte",
            ItemStatus.Same => "The same on both sides",
            ItemStatus.LeftNewer => $"Different, the left {kind} is newer",
            ItemStatus.RightNewer => $"Different, the right {kind} is newer",
            ItemStatus.LeftOnly => $"This {kind} exists only on the left",
            ItemStatus.RightOnly => $"This {kind} exists only on the right",
            ItemStatus.Ignored => "Ignored, whatever it contains",
            ItemStatus.Unreadable => "Something in this folder could not be read",
            _ => item is FolderNode ? "Contains differences" : "Different",
        };
    }
}
