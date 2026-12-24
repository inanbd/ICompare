using ICompare.Core.Text;
using Microsoft.Win32.SafeHandles;

namespace ICompare.Core.Archives;

/// <summary>
/// The table of contents of an archive on disk. The file itself is only open while something is read from it, so
/// other programs can replace it.
/// </summary>
internal abstract class Archive(string filePath, FileStamp stamp, ArchiveNode root)
{
    private const int SignatureSize = 6;

    /// <summary>The archive on disk. For an archive in an archive, this is a temporary copy.</summary>
    public string FilePath => filePath;

    /// <summary>The version of the archive that was read.</summary>
    public FileStamp Stamp => stamp;

    public ArchiveNode Root => root;

    /// <summary>What kind of archive it is, for people.</summary>
    public abstract string Description { get; }

    /// <summary>
    /// True if a file can only be unpacked after those before it. Many files should then be read with
    /// <see cref="ReadEach"/>, and not one by one.
    /// </summary>
    public abstract bool ReadsInOrder { get; }

    /// <summary>For an archive in an archive, the file that has to exist as long as this object.</summary>
    public TemporaryCopy? Copy
    {
        get;
        set
        {
            field = value;
            if (value is not null) value.IsArchive = true;
        }
    }

    /// <summary>True if a file starts like an archive, whatever its name is.</summary>
    public static bool IsArchive(SafeFileHandle file)
    {
        Span<byte> start = stackalloc byte[SignatureSize];
        return IsArchive(start[..RandomAccess.Read(file, start, 0)]);
    }

    /// <param name="start">The first bytes of a file.</param>
    public static bool IsArchive(ReadOnlySpan<byte> start) => IsZip(start) || IsSevenZip(start);

    /// <exception cref="NotSupportedException">The file is not an archive, or one that cannot be read.</exception>
    public static Archive Open(string filePath, CancellationToken cancellationToken = default)
    {
        using var file = OpenFile(filePath);
        var stamp = GetStamp(file);
        try
        {
            // A ZIP archive is recognized by its end, because self-extracting archives start with a program.
            Span<byte> start = stackalloc byte[SignatureSize];
            return IsSevenZip(start[..RandomAccess.Read(file, start, 0)])
                ? SevenZipFile.Read(filePath, file, stamp, cancellationToken)
                : ZipFile.Read(filePath, file, stamp, cancellationToken);
        }
        catch (Exception) when (!IsArchive(file) && !cancellationToken.IsCancellationRequested)
        {
            throw new NotSupportedException($"{Path.GetFileName(filePath)} is not a ZIP or 7z archive.");
        }
        catch (Exception e) when (e is EndOfStreamException or not (IOException or NotSupportedException or OperationCanceledException or UnauthorizedAccessException))
        {
            throw new NotSupportedException($"{Path.GetFileName(filePath)} cannot be opened. {Explain(e).Message}", e);
        }
    }

    /// <summary>Opens a file in the archive. The stream fails if the contents are not what the archive promises.</summary>
    /// <param name="file">A node of this archive that is not a folder.</param>
    public abstract Stream OpenRead(ArchiveNode file, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads many files, in the order that is best for the archive. A file that cannot be unpacked gets a stream that
    /// fails, and the others go on.
    /// </summary>
    /// <param name="read">Does not have to read a file to its end.</param>
    public abstract void ReadEach(IEnumerable<ArchiveNode> files, Action<ArchiveNode, Stream> read, CancellationToken cancellationToken);

    /// <summary>Opens the archive on disk, and makes sure that it is still the one with this table of contents.</summary>
    protected SafeFileHandle OpenUnchangedFile()
    {
        var file = OpenFile(filePath);
        if (GetStamp(file) == stamp) return file;
        file.Dispose();
        throw new SourceChangedException($"{Path.GetFileName(filePath)} was changed by another program. Compare again to see the latest version.");
    }

    /// <summary>Finds words for anything that a decoder can throw. Damaged data makes them fail in all kinds of ways.</summary>
    internal static IOException Explain(Exception e) => e switch
    {
        IOException io and not EndOfStreamException => io,
        NotSupportedException or NotImplementedException => new IOException("It is packed in a way that ICompare cannot read.", e),
        OutOfMemoryException => new IOException("There is not enough memory to unpack it.", e),
        _ => new IOException("The archive is damaged.", e),
    };

    internal static IOException Protected() => new("It is protected with a password.");

    // An archive without files starts with the end of its table of contents.
    private static bool IsZip(ReadOnlySpan<byte> start) => start.StartsWith("PK\x03\x04"u8) || start.StartsWith("PK\x05\x06"u8);

    private static bool IsSevenZip(ReadOnlySpan<byte> start) => start.StartsWith((ReadOnlySpan<byte>)[0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]);

    private static SafeFileHandle OpenFile(string path) =>
        File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static FileStamp GetStamp(SafeFileHandle file) => new(RandomAccess.GetLength(file), File.GetLastWriteTimeUtc(file));
}
