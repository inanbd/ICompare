using ICompare.Core;
using ICompare.Core.Folders;

namespace ICompare.App.ViewModels;

/// <summary>Words for folder comparisons that are used in more than one place.</summary>
internal static class FolderTexts
{
    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes:N0} bytes",
        < 1024 * 1024 => $"{bytes / 1024.0:N1} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):N1} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):N2} GB",
    };

    public static string Count(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count:N0} {noun}s";

    /// <summary>How many files an item stands for on a side.</summary>
    public static int CountFiles(FolderItem item, CompareSide side) => item is FolderNode folder
        ? FolderCompareSession.EnumerateItems(folder).Count(child => child is not FolderNode && child.Exists(side))
        : 1;

    /// <summary>Explains the status of one item, for the status bar and for screen readers.</summary>
    public static string Describe(FolderItem item)
    {
        if (item.Problem is { } problem) return problem;
        string kind = item is FolderNode ? "folder" : item.IsLink ? "link" : "file";
        return item.Status switch
        {
            ItemStatus.Pending => "Not compared yet",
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
