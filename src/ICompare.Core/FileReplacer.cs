namespace ICompare.Core;

internal static class FileReplacer
{
    /// <summary>Puts a finished temporary file in the place of an existing one.</summary>
    /// <param name="kept">Where the old file goes, on the same drive, or null to delete it.</param>
    public static void Replace(string temporary, string target, string? kept = null)
    {
        try
        {
            // Keeps the target's permissions, attributes and creation time.
            File.Replace(temporary, target, kept, ignoreMetadataErrors: true);
        }
        catch (Exception e) when (e is PlatformNotSupportedException or IOException && File.Exists(temporary))
        {
            // Some network and FAT volumes do not support replacing.
            if (kept is not null && !File.Exists(kept)) File.Copy(target, kept);
            File.Move(temporary, target, overwrite: true);
        }
    }
}
