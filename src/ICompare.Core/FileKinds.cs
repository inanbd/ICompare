using ICompare.Core.Archives;
using ICompare.Core.Documents;
using ICompare.Core.Images;
using ICompare.Core.Snapshots;
using ICompare.Core.Tables;
using ICompare.Core.Text;

namespace ICompare.Core;

/// <summary>What a file contains, as far as it matters for showing it.</summary>
public enum FileKind
{
    Text,
    Image,

    /// <summary>A CSV or Excel file.</summary>
    Table,

    /// <summary>A Word or PDF file.</summary>
    Document,

    /// <summary>A ZIP or 7z file, or a snapshot, which can be shown like a folder.</summary>
    Archive,

    /// <summary>Everything else.</summary>
    Binary,
}

/// <summary>Looks into files to find out how to show them.</summary>
public static class FileKinds
{
    /// <summary>The best way to compare two files. Files that cannot be read count as text, and opening them reports the problem.</summary>
    /// <param name="cancellationToken">Stops unpacking files that are in archives.</param>
    public static FileKind Detect(string left, string right, CancellationToken cancellationToken = default)
    {
        var (leftKind, rightKind) = (DetectOne(left, cancellationToken), DetectOne(right, cancellationToken));
        if (leftKind is null || rightKind is null) return leftKind ?? rightKind ?? FileKind.Text;

        // A text file can be a table without a name that says so.
        if ((leftKind, rightKind) is (FileKind.Text, FileKind.Table) or (FileKind.Table, FileKind.Text)) return FileKind.Table;

        // Text is all that matters in documents, so a text file is as good.
        if ((leftKind, rightKind) is (FileKind.Text, FileKind.Document) or (FileKind.Document, FileKind.Text)) return FileKind.Document;

        // The bytes are all that files of different kinds have in common.
        return leftKind == rightKind ? leftKind.Value : FileKind.Binary;
    }

    /// <summary>True if one of the files cannot be shown as text.</summary>
    public static bool IsAnyBinary(string left, string right)
    {
        return IsBinary(left) || IsBinary(right);

        static bool IsBinary(string path)
        {
            try
            {
                return !NoFile.Is(path) && ReadStart(path, EncodingDetector.SampleSize) is { Length: > 0 } start && EncodingDetector.Detect(start).LooksBinary;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    internal static bool IsWorkbook(string path) => Workbook.Is(ReadStart(path, 8), path);

    /// <summary>Returns null if there is no file, or nothing in it.</summary>
    private static FileKind? DetectOne(string path, CancellationToken cancellationToken)
    {
        if (NoFile.Is(path)) return null;
        try
        {
            var start = ReadStart(path, EncodingDetector.SampleSize, cancellationToken);
            if (start.Length == 0) return null;
            if (ImageFormats.Detect(start) is not null) return FileKind.Image;
            if (Workbook.Is(start, path)) return FileKind.Table;
            if (Document.Detect(start, path) is not null) return FileKind.Document;
            if (Archive.IsArchive(start) || Snapshot.Is(start)) return FileKind.Archive;
            if (EncodingDetector.Detect(start).LooksBinary) return FileKind.Binary;
            return Path.GetExtension(path).ToLowerInvariant() is ".csv" or ".tsv" or ".tab" ? FileKind.Table : FileKind.Text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static byte[] ReadStart(string path, int size, CancellationToken cancellationToken = default)
    {
        using var file = AnyPath.OpenFile(path, cancellationToken);
        var start = new byte[Math.Min(RandomAccess.GetLength(file), size)];
        int length = 0;
        while (length < start.Length && RandomAccess.Read(file, start.AsSpan(length), length) is > 0 and var count) length += count;
        return start[..length];
    }
}
