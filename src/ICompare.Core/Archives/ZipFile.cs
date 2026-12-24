using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using ICompare.Core.Folders;
using ICompare.Core.Text;
using Microsoft.Win32.SafeHandles;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Compressors.Deflate64;
using SharpCompress.Compressors.LZMA;
using SharpCompress.Compressors.PPMd;
using SharpCompress.Compressors.Xz;
using SharpCompress.Compressors.ZStandard;
using CompressionMode = SharpCompress.Compressors.CompressionMode;
using Crc32 = System.IO.Hashing.Crc32;

namespace ICompare.Core.Archives;

/// <summary>
/// Reads ZIP archives. .NET has a class for that too, but it can read only one file at a time and does not tell the
/// exact dates.
/// </summary>
/// <remarks>The format is described at https://pkware.cachefly.net/webdocs/casestudies/APPNOTE.TXT.</remarks>
internal sealed class ZipFile : Archive
{
    private const uint EndSignature = 0x06054b50;
    private const uint End64Signature = 0x06064b50;
    private const uint LocatorSignature = 0x07064b50;
    private const uint EntrySignature = 0x02014b50;
    private const uint LocalSignature = 0x04034b50;

    private const int EndSize = 22;
    private const int End64Size = 56;
    private const int LocatorSize = 20;
    private const int EntrySize = 46;
    private const int LocalSize = 30;

    private const int DirectoryBufferSize = 1024 * 1024;
    private const int MaxFileBufferSize = 64 * 1024;

    // General purpose flags.
    private const int IsEncryptedFlag = 1;
    private const int IsUtf8Flag = 1 << 11;

    private const ushort AesMethod = 99;

    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);
    private static readonly Lazy<Encoding> OldEncoding = new(GetOldEncoding);

    private ZipFile(string filePath, FileStamp stamp, ArchiveNode root)
        : base(filePath, stamp, root)
    {
    }

    public override string Description => "ZIP";

    public override bool ReadsInOrder => false;

    public static ZipFile Read(string filePath, SafeFileHandle file, FileStamp stamp, CancellationToken cancellationToken)
    {
        var (start, size, count, shift) = FindDirectory(file, stamp.Length);
        var tree = new ArchiveTree();
        var buffer = ArrayPool<byte>.Shared.Rent(EntrySize + 3 * ushort.MaxValue);
        try
        {
            // The buffer belongs to the section, but the handle does not.
            var directory = new BufferedStream(new FileSection(file, start, size), DirectoryBufferSize);
            long entries = 0;
            for (long left = size; left >= EntrySize; entries++)
            {
                if (entries % 1024 == 0) cancellationToken.ThrowIfCancellationRequested();
                directory.ReadExactly(buffer, 0, EntrySize);
                var header = new EntryHeader(buffer);
                if (header.Signature != EntrySignature) break;
                directory.ReadExactly(buffer, EntrySize, header.VariableSize);
                left -= EntrySize + header.VariableSize;
                AddEntry(tree, header, buffer.AsSpan(EntrySize, header.VariableSize), shift);
            }

            // The number is cut off in archives of old programs with more than 65,535 files.
            if ((ushort)entries != (ushort)count) throw new InvalidDataException();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return new ZipFile(filePath, stamp, tree.Build());
    }

    public override void ReadEach(IEnumerable<ArchiveNode> files, Action<ArchiveNode, Stream> read, CancellationToken cancellationToken)
    {
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = OpenEach(file);
            read(file, stream);
        }

        Stream OpenEach(ArchiveNode file)
        {
            try
            {
                return OpenRead(file, cancellationToken);
            }
            catch (IOException e)
            {
                return new UnpackedStream(file, e);
            }
        }
    }

    public override Stream OpenRead(ArchiveNode file, CancellationToken cancellationToken = default)
    {
        if (file.Problem is { } problem) throw new IOException(problem);
        if (file.IsProtected) throw Protected();
        var archive = OpenUnchangedFile();
        try
        {
            Span<byte> header = stackalloc byte[LocalSize];
            ReadExactly(archive, header, file.Position);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != LocalSignature) throw new InvalidDataException();

            // The name and the extra field are here once more, and can have another length than in the directory.
            long start = file.Position + LocalSize
                + BinaryPrimitives.ReadUInt16LittleEndian(header[26..]) + BinaryPrimitives.ReadUInt16LittleEndian(header[28..]);
            if (file.PackedSize > Stamp.Length - start) throw new InvalidDataException();
            var packed = new BufferedStream(new FileSection(archive, start, file.PackedSize), (int)Math.Clamp(file.PackedSize, 1, MaxFileBufferSize));
            var unpacked = Unpack(file, packed);
            return new UnpackedStream(file, unpacked) { Owned = [unpacked, packed, archive] };
        }
        catch (Exception e)
        {
            archive.Dispose();
            throw Explain(e);
        }
    }

    private static Stream Unpack(ArchiveNode file, Stream packed)
    {
        switch (file.Method)
        {
            case 0: return packed;
            case 8: return new DeflateStream(packed, System.IO.Compression.CompressionMode.Decompress);
            case 9: return new Deflate64Stream(packed, CompressionMode.Decompress); // What Explorer uses for files over 2 GB.
            case 12: return new BZip2Stream(packed, CompressionMode.Decompress, decompressConcatenated: false);
            case 14:
                Span<byte> start = stackalloc byte[4];
                packed.ReadExactly(start);
                var properties = new byte[BinaryPrimitives.ReadUInt16LittleEndian(start[2..])];
                packed.ReadExactly(properties);
                return new LzmaStream(properties, packed, file.PackedSize - start.Length - properties.Length, file.Details.Size);
            case 20 or 93: return new DecompressionStream(packed);
            case 95: return new XZStream(packed);
            case 98:
                var model = new byte[2];
                packed.ReadExactly(model);
                return new PpmdStream(new PpmdProperties(model), packed, compress: false);
            default: throw new NotSupportedException();
        }
    }

    /// <summary>Finds the table of contents, which is at the end of the file.</summary>
    /// <returns>Where it is, how many entries it has, and how many bytes were put in front of the archive.</returns>
    private static (long Start, long Size, long Count, long Shift) FindDirectory(SafeFileHandle file, long length)
    {
        // Only a comment of up to 64 KB can come after the end record.
        var tail = new byte[Math.Min(length, EndSize + ushort.MaxValue)];
        ReadExactly(file, tail, length - tail.Length);
        for (int i = tail.Length - EndSize; i >= 0; i--)
        {
            var end = tail.AsSpan(i);
            if (BinaryPrimitives.ReadUInt32LittleEndian(end) != EndSignature) continue;
            if (EndSize + BinaryPrimitives.ReadUInt16LittleEndian(end[20..]) > end.Length) continue;

            long endPosition = length - tail.Length + i;
            if (BinaryPrimitives.ReadUInt16LittleEndian(end[4..]) is not (0 or ushort.MaxValue)) throw IsSplit();
            return FindDirectory64(file, endPosition) ?? Locate(
                file, endPosition,
                BinaryPrimitives.ReadUInt32LittleEndian(end[16..]), BinaryPrimitives.ReadUInt32LittleEndian(end[12..]), BinaryPrimitives.ReadUInt16LittleEndian(end[10..]));
        }

        throw new InvalidDataException();
    }

    /// <summary>Large archives have a second end record with larger numbers.</summary>
    private static (long, long, long, long)? FindDirectory64(SafeFileHandle file, long endPosition)
    {
        if (endPosition < LocatorSize + End64Size) return null;
        Span<byte> locator = stackalloc byte[LocatorSize], end = stackalloc byte[End64Size];
        ReadExactly(file, locator, endPosition - LocatorSize);
        if (BinaryPrimitives.ReadUInt32LittleEndian(locator) != LocatorSignature) return null;

        // Try the place that the locator tells, and then right in front of it, in case the archive was moved.
        foreach (long position in new[] { BinaryPrimitives.ReadInt64LittleEndian(locator[8..]), endPosition - LocatorSize - End64Size })
        {
            if (position < 0 || position > endPosition - LocatorSize - End64Size) continue;
            ReadExactly(file, end, position);
            if (BinaryPrimitives.ReadUInt32LittleEndian(end) != End64Signature) continue;
            if (BinaryPrimitives.ReadUInt32LittleEndian(end[16..]) != 0) throw IsSplit();
            return Locate(
                file, position,
                BinaryPrimitives.ReadInt64LittleEndian(end[48..]), BinaryPrimitives.ReadInt64LittleEndian(end[40..]), BinaryPrimitives.ReadInt64LittleEndian(end[32..]));
        }

        throw new InvalidDataException();
    }

    private static (long, long, long, long) Locate(SafeFileHandle file, long end, long start, long size, long count)
    {
        if (size < 0 || start < 0 || count < 0 || size > end) throw new InvalidDataException();

        // A self-extracting archive has a program in front, and often all positions in it are too small then.
        long realStart = end - size;
        if (size == 0 || StartsWithEntry(realStart)) return (realStart, size, count, realStart - start);
        if (start <= realStart && StartsWithEntry(start)) return (start, size, count, 0);
        throw new InvalidDataException();

        bool StartsWithEntry(long position)
        {
            Span<byte> signature = stackalloc byte[4];
            return RandomAccess.Read(file, signature, position) == signature.Length && BinaryPrimitives.ReadUInt32LittleEndian(signature) == EntrySignature;
        }
    }

    private static NotSupportedException IsSplit() => new("ICompare cannot open archives that are split into several files.");

    private static void AddEntry(ArchiveTree tree, EntryHeader header, ReadOnlySpan<byte> variable, long shift)
    {
        var extra = new ExtraFields(header, variable.Slice(header.NameSize, header.ExtraSize), variable[..header.NameSize]);
        string path = DecodeName(header, variable[..header.NameSize], extra);
        bool isFolder = path.EndsWith('/') || path.EndsWith('\\');
        if (isFolder)
        {
            tree.AddFolder(path, extra.ModifiedUtc ?? header.ModifiedUtc);
            return;
        }

        if (extra.Size < 0 || extra.PackedSize < 0 || extra.Position + shift < 0) throw new InvalidDataException();
        var details = new FileDetails(
            extra.Size, ArchiveTree.GetTicks(extra.ModifiedUtc ?? header.ModifiedUtc), FileAttributes.Normal, header.IsLink,
            header.Method == AesMethod && header.Checksum == 0 ? null : header.Checksum);
        tree.AddFile(path, (name, problem) => new ArchiveNode(name, false, details)
        {
            Problem = problem,
            Position = extra.Position + shift,
            PackedSize = extra.PackedSize,
            Method = header.Method,
            IsProtected = (header.Flags & IsEncryptedFlag) != 0,
        });
    }

    private static string DecodeName(in EntryHeader header, ReadOnlySpan<byte> bytes, in ExtraFields extra)
    {
        if ((header.Flags & IsUtf8Flag) != 0) return Encoding.UTF8.GetString(bytes);
        if (extra.Name is { } name) return name;
        if (Ascii.IsValid(bytes)) return Encoding.ASCII.GetString(bytes);
        try
        {
            // Many programs use UTF-8 without saying so. Text in an old code page is hardly ever valid UTF-8.
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return OldEncoding.Value.GetString(bytes);
        }
    }

    /// <summary>What Explorer uses for names: the code page of the command line in the user's country.</summary>
    private static Encoding GetOldEncoding()
    {
        const int unitedStates = 437;
        try
        {
            return CodePagesEncodingProvider.Instance.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage)
                ?? CodePagesEncodingProvider.Instance.GetEncoding(unitedStates)!;
        }
        catch (ArgumentException)
        {
            return CodePagesEncodingProvider.Instance.GetEncoding(unitedStates)!;
        }
    }

    private static void ReadExactly(SafeFileHandle file, Span<byte> buffer, long position)
    {
        if (position < 0) throw new InvalidDataException();
        for (int count; !buffer.IsEmpty; buffer = buffer[count..], position += count)
        {
            count = RandomAccess.Read(file, buffer, position);
            if (count == 0) throw new EndOfStreamException();
        }
    }

    /// <summary>The part of an entry in the table of contents that always has the same length.</summary>
    private readonly struct EntryHeader(ReadOnlySpan<byte> bytes)
    {
        private const int Unix = 3;
        private const int Mac = 19;

        private readonly byte _system = bytes[5];
        private readonly ushort _time = BinaryPrimitives.ReadUInt16LittleEndian(bytes[12..]);
        private readonly ushort _date = BinaryPrimitives.ReadUInt16LittleEndian(bytes[14..]);
        private readonly ushort _commentSize = BinaryPrimitives.ReadUInt16LittleEndian(bytes[32..]);
        private readonly uint _attributes = BinaryPrimitives.ReadUInt32LittleEndian(bytes[38..]);

        public uint Signature { get; } = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        public ushort Flags { get; } = BinaryPrimitives.ReadUInt16LittleEndian(bytes[8..]);
        public ushort Method { get; } = BinaryPrimitives.ReadUInt16LittleEndian(bytes[10..]);
        public uint Checksum { get; } = BinaryPrimitives.ReadUInt32LittleEndian(bytes[16..]);
        public uint PackedSize { get; } = BinaryPrimitives.ReadUInt32LittleEndian(bytes[20..]);
        public uint Size { get; } = BinaryPrimitives.ReadUInt32LittleEndian(bytes[24..]);
        public ushort NameSize { get; } = BinaryPrimitives.ReadUInt16LittleEndian(bytes[28..]);
        public ushort ExtraSize { get; } = BinaryPrimitives.ReadUInt16LittleEndian(bytes[30..]);
        public uint Position { get; } = BinaryPrimitives.ReadUInt32LittleEndian(bytes[42..]);

        public int VariableSize => NameSize + ExtraSize + _commentSize;

        /// <summary>True for a symbolic link. The contents are the path that it leads to.</summary>
        public bool IsLink => _system is Unix or Mac && (_attributes >> 28) == 0xA;

        /// <summary>The date in local time and steps of two seconds, or null if it is not a valid one.</summary>
        public DateTime? ModifiedUtc
        {
            get
            {
                int year = 1980 + (_date >> 9), month = (_date >> 5) & 15, day = _date & 31, hour = _time >> 11, minute = (_time >> 5) & 63, second = (_time & 31) * 2;
                if (month is 0 or > 12 || day == 0 || day > DateTime.DaysInMonth(year, month) || hour > 23 || minute > 59 || second > 59) return null;
                return new DateTime(year, month, day, hour, minute, second, DateTimeKind.Local).ToUniversalTime();
            }
        }
    }

    /// <summary>Values that do not fit into the header, and better ones than those in the header.</summary>
    private readonly struct ExtraFields
    {
        private const ushort Zip64 = 0x0001;
        private const ushort WindowsDates = 0x000A;
        private const ushort UnixDates = 0x5455;
        private const ushort Utf8Name = 0x7075;

        public ExtraFields(in EntryHeader header, ReadOnlySpan<byte> extra, ReadOnlySpan<byte> rawName)
        {
            (Size, PackedSize, Position) = (header.Size, header.PackedSize, header.Position);
            while (extra.Length >= 4)
            {
                ushort id = BinaryPrimitives.ReadUInt16LittleEndian(extra), size = BinaryPrimitives.ReadUInt16LittleEndian(extra[2..]);
                if (size > extra.Length - 4) break; // Some programs leave rubbish here, and other programs ignore it.
                var field = extra.Slice(4, size);
                extra = extra[(4 + size)..];
                switch (id)
                {
                    case Zip64:
                        // Holds only the values that did not fit.
                        if (header.Size == uint.MaxValue) Size = Next(ref field);
                        if (header.PackedSize == uint.MaxValue) PackedSize = Next(ref field);
                        if (header.Position == uint.MaxValue) Position = Next(ref field);
                        break;
                    case WindowsDates when field.Length >= 16 && BinaryPrimitives.ReadUInt16LittleEndian(field[4..]) == 1:
                        long fileTime = BinaryPrimitives.ReadInt64LittleEndian(field[8..]);
                        if (fileTime > 0 && fileTime < DateTime.MaxValue.Ticks - DateTime.FromFileTimeUtc(0).Ticks) ModifiedUtc = DateTime.FromFileTimeUtc(fileTime);
                        break;
                    case UnixDates when field.Length >= 5 && (field[0] & 1) != 0:
                        ModifiedUtc ??= DateTime.UnixEpoch.AddSeconds(BinaryPrimitives.ReadInt32LittleEndian(field[1..]));
                        break;
                    case Utf8Name when field.Length > 5 && field[0] == 1 && BinaryPrimitives.ReadUInt32LittleEndian(field[1..]) == Crc32.HashToUInt32(rawName):
                        Name = Encoding.UTF8.GetString(field[5..]);
                        break;
                }
            }
        }

        public long Size { get; }
        public long PackedSize { get; }
        public long Position { get; }
        public DateTime? ModifiedUtc { get; }
        public string? Name { get; }

        private static long Next(ref ReadOnlySpan<byte> field)
        {
            if (field.Length < sizeof(long)) throw new InvalidDataException();
            long value = BinaryPrimitives.ReadInt64LittleEndian(field);
            field = field[sizeof(long)..];
            return value;
        }
    }
}
