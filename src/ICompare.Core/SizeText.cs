namespace ICompare.Core;

public static class SizeText
{
    /// <summary>A number of bytes, as people like to read it.</summary>
    public static string Format(long bytes) => bytes switch
    {
        1 => "1 byte",
        < 1024 => $"{bytes:N0} bytes",
        < 1024 * 1024 => $"{bytes / 1024.0:N1} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):N1} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):N2} GB",
    };
}
