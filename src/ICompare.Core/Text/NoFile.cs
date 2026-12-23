namespace ICompare.Core.Text;

/// <summary>
/// Stands for a side without a file. Git passes the null device for a file that was added or deleted, and it
/// is shown as an empty text that cannot be edited.
/// </summary>
public static class NoFile
{
    public const string Path = "nul";

    /// <summary>True for all the names of the null device that programs use.</summary>
    public static bool Is(string path) =>
        path.Equals(Path, StringComparison.OrdinalIgnoreCase) || path is "/dev/null" || path.Equals(@"\\.\nul", StringComparison.OrdinalIgnoreCase);
}
