namespace ICompare.Core;

internal static class FileReplacer
{
    /// <summary>Puts a finished temporary file in the place of an existing one.</summary>
    public static void Replace(string temporary, string target)
    {
        try
        {
            // Keeps the target's permissions, attributes and creation time.
            File.Replace(temporary, target, null, ignoreMetadataErrors: true);
        }
        catch (Exception e) when (e is PlatformNotSupportedException or IOException && File.Exists(temporary))
        {
            // Some network and FAT volumes do not support replacing.
            File.Move(temporary, target, overwrite: true);
        }
    }
}
