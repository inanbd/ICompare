using ICompare.Core.Images;
using ICompare.Core.Text;

namespace ICompare.Core;

/// <summary>What a file contains, as far as it matters for showing it.</summary>
public enum FileKind
{
    Text,
    Image,

    /// <summary>Everything else.</summary>
    Binary,
}

/// <summary>Looks into files to find out how to show them.</summary>
public static class FileKinds
{
    /// <summary>The best way to compare two files. Files that cannot be read count as text, and opening them reports the problem.</summary>
    public static FileKind Detect(string left, string right)
    {
        var (leftKind, rightKind) = (Detect(left), Detect(right));
        if (leftKind is null || rightKind is null) return leftKind ?? rightKind ?? FileKind.Text;

        // The bytes are all that files of different kinds have in common.
        return leftKind == rightKind ? leftKind.Value : FileKind.Binary;
    }

    /// <summary>Returns null if there is no file, or nothing in it.</summary>
    private static FileKind? Detect(string path)
    {
        if (NoFile.Is(path)) return null;
        try
        {
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var sample = new byte[Math.Min(RandomAccess.GetLength(file), EncodingDetector.SampleSize)];
            int length = 0;
            while (length < sample.Length && RandomAccess.Read(file, sample.AsSpan(length), length) is > 0 and var count) length += count;
            if (length == 0) return null;
            var start = sample.AsSpan(0, length);
            return ImageFormats.Detect(start) is not null ? FileKind.Image : EncodingDetector.Detect(start).LooksBinary ? FileKind.Binary : FileKind.Text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
