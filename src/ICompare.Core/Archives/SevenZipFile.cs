using ICompare.Core.Folders;
using ICompare.Core.Text;
using Microsoft.Win32.SafeHandles;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Common;
using SharpCompress.IO;
using SharpCompress.Readers;

namespace ICompare.Core.Archives;

/// <summary>
/// Reads 7z archives. They pack many files together as one block, so that a file can only be unpacked after
/// those before it.
/// </summary>
internal sealed class SevenZipFile : Archive
{
    private const int BufferSize = 256 * 1024;

    private SevenZipFile(string filePath, FileStamp stamp, ArchiveNode root)
        : base(filePath, stamp, root)
    {
    }

    public override string Description => "7z";

    public override bool ReadsInOrder => true;

    public static SevenZipFile Read(string filePath, SafeFileHandle file, FileStamp stamp, CancellationToken cancellationToken)
    {
        using var stream = OpenStream(file);
        var (archive, entries) = OpenLibrary(stream, Path.GetFileName(filePath));
        using var closed = archive;
        var tree = new ArchiveTree();
        for (int i = 0; i < entries.Count; i++)
        {
            if (i % 1024 == 0) cancellationToken.ThrowIfCancellationRequested();
            var entry = entries[i];
            if (entry.IsAnti || entry.Key is not { } path) continue; // Says that a file was deleted.
            var modified = entry.LastModifiedTime?.ToUniversalTime();
            if (entry.IsDirectory)
            {
                tree.AddFolder(path, modified);
                continue;
            }

            if (entry.Size < 0) throw new InvalidDataException();
            uint? checksum = entry.Size == 0 ? 0 : entry.Crc == 0 ? null : (uint)entry.Crc;
            var details = new FileDetails(entry.Size, ArchiveTree.GetTicks(modified), FileAttributes.Normal, Checksum: checksum);
            bool isProtected = entry.Size > 0 && entry.IsEncrypted;
            int position = i;
            tree.AddFile(path, (name, problem) => new ArchiveNode(name, false, details) { Problem = problem, Position = position, IsProtected = isProtected });
        }

        return new SevenZipFile(filePath, stamp, tree.Build());
    }

    public override Stream OpenRead(ArchiveNode file, CancellationToken cancellationToken = default)
    {
        if (file.Problem is { } problem) throw new IOException(problem);
        if (file.IsProtected) throw Protected();
        var blocks = new Blocks(OpenUnchangedFile());
        try
        {
            var stream = blocks.MoveTo(file, cancellationToken);
            stream.Owned = [blocks];
            return stream;
        }
        catch
        {
            blocks.Dispose();
            throw;
        }
    }

    public override void ReadEach(IEnumerable<ArchiveNode> files, Action<ArchiveNode, Stream> read, CancellationToken cancellationToken)
    {
        using var blocks = new Blocks(OpenUnchangedFile());
        foreach (var file in files.OrderBy(file => file.Position))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = file.Problem is { } problem ? new UnpackedStream(file, new IOException(problem))
                : file.IsProtected ? new UnpackedStream(file, Protected())
                : blocks.MoveTo(file, cancellationToken);
            read(file, stream);
        }
    }

    // The library reads single bytes, so the buffer matters.
    /// <summary>Starts at the beginning. Windows moves the position with every read, also the one that recognized the archive.</summary>
    private static FileStream OpenStream(SafeFileHandle file) => new(file, FileAccess.Read, BufferSize) { Position = 0 };

    private static (SevenZipArchive Archive, List<SevenZipArchiveEntry> Entries) OpenLibrary(Stream stream, string name)
    {
        try
        {
            var archive = SevenZipArchive.Open(stream);
            return (archive, [.. archive.Entries]);
        }
        catch (Exception e) when (e is CryptographicException or System.Security.Cryptography.CryptographicException)
        {
            // Not only the files are protected, but also their names.
            throw new NotSupportedException($"{name} is protected with a password.", e);
        }
        catch (NotSupportedException e)
        {
            throw new NotSupportedException($"{name} is packed in a way that ICompare cannot read.", e);
        }
    }

    /// <summary>
    /// Unpacks an archive from start to end. The library itself starts the block again for every file, which
    /// takes hours for archives with many files.
    /// </summary>
    private sealed class Blocks : IDisposable
    {
        private readonly FileStream _file;
        private readonly SevenZipArchive _archive;
        private readonly List<SevenZipArchiveEntry> _entries;

        // The file that a block starts with, for every file.
        private readonly int[] _starts;

        private Stream? _block;
        private int _blockStart = -1;
        private int _next;
        private IOException? _problem;
        private UnpackedStream? _current;

        public Blocks(SafeFileHandle file)
        {
            _file = OpenStream(file);
            (_archive, _entries) = OpenLibrary(_file, "The archive");
            _starts = new int[_entries.Count];
            for (int i = 0, start = 0; i < _starts.Length; i++)
            {
                if (HasContents(_entries[i]) && !_entries[i].IsSolid) start = i;
                _starts[i] = start;
            }
        }

        /// <summary>Goes to a file that comes after the last one, and does not have to be read to its end.</summary>
        public UnpackedStream MoveTo(ArchiveNode file, CancellationToken cancellationToken)
        {
            if (file.Details.Size == 0) return new UnpackedStream(file, Stream.Null);
            int index = (int)file.Position;
            if (_starts[index] != _blockStart) OpenBlock(_starts[index]);
            else _problem ??= _current?.Finish(cancellationToken);

            for (; _next < index && _problem is null; _next++)
            {
                if (HasContents(_entries[_next])) _problem = Skip(_entries[_next].Size, cancellationToken);
            }

            _next = index + 1;
            return _current = _problem is null ? new UnpackedStream(file, _block!) : new UnpackedStream(file, _problem);
        }

        public void Dispose()
        {
            _block?.Dispose();
            _archive.Dispose();
            _file.Dispose();
        }

        private static bool HasContents(SevenZipArchiveEntry entry) => !entry.IsDirectory && entry.Size > 0;

        private void OpenBlock(int start)
        {
            _block?.Dispose();
            (_block, _blockStart, _next, _current, _problem) = (null, start, start, null, null);
            try
            {
                // Behind the stream of the first file is that of the whole block.
                _block = ((IStreamStack)_entries[start].OpenEntryStream()).BaseStream();
            }
            catch (Exception e)
            {
                _problem = Explain(e);
            }
        }

        private IOException? Skip(long size, CancellationToken cancellationToken)
        {
            using var skipped = new UnpackedStream(new ArchiveNode("", false, new FileDetails(size, 0, default)), _block!);
            return skipped.Finish(cancellationToken);
        }
    }
}
