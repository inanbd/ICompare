using System.IO.Compression;
using System.Xml;
using ICompare.Core.Archives;
using ICompare.Core.Text;

namespace ICompare.Core.Documents;

/// <summary>Thrown if a document cannot be read without its password.</summary>
internal sealed class PasswordException : Exception;

/// <summary>Reads the text of Word and PDF files, to compare it like the text of other files.</summary>
public static class Document
{
    private static readonly string[] WordExtensions = [".doc", ".dot", ".docx", ".docm", ".dotx", ".dotm"];

    /// <summary>Recognises documents by their first bytes, and the old format also by its name.</summary>
    internal static DocumentFormat? Detect(ReadOnlySpan<byte> start, string path)
    {
        // Some PDF files have a few other bytes at the start.
        if (start[..Math.Min(start.Length, 1024)].IndexOf("%PDF-"u8) >= 0) return DocumentFormat.Pdf;

        // Excel and others use the same old format. Files with a password are in it too, whatever is inside.
        if (start.StartsWith((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0]))
        {
            return WordExtensions.Contains(Path.GetExtension(path).ToLowerInvariant()) ? DocumentFormat.OldWord : null;
        }

        if (!start.StartsWith("PK\x03\x04"u8)) return null;
        try
        {
            using var file = Open(path, default);
            using var archive = new ZipArchive(file);
            return WordFile.Is(archive.Entries.Select(entry => entry.FullName)) ? DocumentFormat.Word : null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Returns null if the file is not a document, or if there is none.</summary>
    public static DocumentFormat? Detect(string path, CancellationToken cancellationToken = default)
    {
        if (NoFile.Is(path)) return null;
        using var file = Open(path, cancellationToken);
        return Detect(ReadStart(file), path);
    }

    /// <param name="path">Can lead into an archive.</param>
    /// <param name="withNumbers">Include the numbers that Word gives to lists and footnotes. PDF files always have them.</param>
    /// <returns>The text, or null if the file is not a document.</returns>
    /// <exception cref="NotSupportedException">The file cannot be read. The message says why.</exception>
    public static DocumentText? Read(string path, bool withNumbers, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        string name = Path.GetFileName(path);
        try
        {
            using var file = Open(path, cancellationToken);
            var format = Detect(ReadStart(file), path);
            return format switch
            {
                DocumentFormat.Word => new DocumentText(DocumentFormat.Word, WordFile.Read(file, withNumbers, progress, cancellationToken).ToUtf8()),
                DocumentFormat.OldWord => new DocumentText(DocumentFormat.OldWord, OldWordFile.Read(ReadAll(file), withNumbers).ToUtf8()),
                DocumentFormat.Pdf => PdfFile.Read(file, progress, cancellationToken),
                _ => null,
            };
        }
        catch (PasswordException e)
        {
            throw new NotSupportedException($"{name} is protected with a password.", e);
        }
        catch (Exception e) when (e is InvalidDataException or XmlException or FormatException or ArgumentException or InvalidOperationException
            or IndexOutOfRangeException or NullReferenceException or KeyNotFoundException or InvalidCastException or OverflowException)
        {
            // Damaged files surprise the readers in many ways.
            throw new NotSupportedException($"{name} is damaged or not a document.", e);
        }
    }

    private static byte[] ReadStart(FileStream file)
    {
        var start = new byte[Math.Min(file.Length, 1024)];
        file.ReadExactly(start);
        file.Position = 0;
        return start;
    }

    private static byte[] ReadAll(FileStream file)
    {
        if (file.Length > Array.MaxLength) throw new NotSupportedException("The file is too large.");
        var content = new byte[file.Length];
        file.ReadExactly(content);
        return content;
    }

    private static FileStream Open(string path, CancellationToken cancellationToken) => new(ArchivePath.OpenFile(path, cancellationToken), FileAccess.Read);
}
