using System.Buffers.Binary;
using System.Text;

namespace ICompare.Core.Documents;

/// <summary>
/// Reads the container that Office files before 2007 are in: a small file system with sectors, and tables that
/// chain them together.
/// </summary>
internal sealed class CompoundFile
{
    private const int HeaderSize = 512;
    private const int EntrySize = 128;
    private const uint EndOfChain = 0xFFFFFFFE;

    private readonly byte[] _file;
    private readonly int _sectorSize;
    private readonly int _smallSectorSize;
    private readonly uint _smallLimit;
    private readonly uint[] _next;
    private readonly uint[] _nextSmall;
    private readonly byte[] _smallSectors;
    private readonly Dictionary<string, (uint Start, long Size)> _streams = new(StringComparer.OrdinalIgnoreCase);

    /// <exception cref="InvalidDataException">The file is damaged.</exception>
    public CompoundFile(byte[] file)
    {
        _file = file;
        var header = Slice(0, HeaderSize);
        int shift = BinaryPrimitives.ReadUInt16LittleEndian(header[0x1E..]), smallShift = BinaryPrimitives.ReadUInt16LittleEndian(header[0x20..]);
        if (shift is < 7 or > 16 || smallShift is < 4 or > 12) throw new InvalidDataException("The size of the sectors is wrong.");
        _sectorSize = 1 << shift;
        _smallSectorSize = 1 << smallShift;
        _smallLimit = ReadUInt32(header, 0x38);
        _next = ReadTable(FindTableSectors(header));
        _nextSmall = ReadTable(FollowChain(ReadUInt32(header, 0x3C), _next));

        // The first entry is the root, which holds the small streams.
        byte[] directory = ReadSectors(ReadUInt32(header, 0x30), long.MaxValue);
        uint smallStart = EndOfChain;
        long smallSize = 0;
        for (int offset = 0; offset + EntrySize <= directory.Length; offset += EntrySize)
        {
            var entry = directory.AsSpan(offset, EntrySize);
            uint start = ReadUInt32(entry, 0x74), size = ReadUInt32(entry, 0x78);
            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(entry[0x40..]);
            if (entry[0x42] == 5) (smallStart, smallSize) = (start, size);
            else if (entry[0x42] == 2 && nameLength is >= 2 and <= 64) _streams.TryAdd(Encoding.Unicode.GetString(entry[..(nameLength - 2)]), (start, size));
        }

        _smallSectors = ReadSectors(smallStart, smallSize);
    }

    /// <summary>Returns null if there is no stream with this name.</summary>
    public byte[]? Read(string name)
    {
        if (!_streams.TryGetValue(name, out var stream)) return null;
        if (stream.Size >= _smallLimit) return ReadSectors(stream.Start, stream.Size);

        using var output = new MemoryStream();
        foreach (uint sector in FollowChain(stream.Start, _nextSmall))
        {
            long offset = (long)sector * _smallSectorSize;
            if (offset >= _smallSectors.Length || output.Length >= stream.Size) break;
            output.Write(_smallSectors, (int)offset, (int)Math.Min(_smallSectorSize, _smallSectors.Length - offset));
        }

        return Cut(output, stream.Size);
    }

    private byte[] ReadSectors(uint start, long size)
    {
        using var output = new MemoryStream();
        foreach (uint sector in FollowChain(start, _next))
        {
            // The last sector of a file can be incomplete.
            long offset = GetOffset(sector);
            if (offset >= _file.Length || output.Length >= size) break;
            output.Write(_file, (int)offset, (int)Math.Min(_sectorSize, _file.Length - offset));
        }

        return Cut(output, size);
    }

    private static byte[] Cut(MemoryStream stream, long size)
    {
        if (stream.Length > size) stream.SetLength(size);
        return stream.ToArray();
    }

    private List<uint> FindTableSectors(ReadOnlySpan<byte> header)
    {
        var sectors = new List<uint>();
        for (int offset = 0x4C; offset < HeaderSize; offset += 4) Add(ReadUInt32(header, offset));

        // Files over 7 MB need more of these.
        var seen = new HashSet<uint>();
        for (uint more = ReadUInt32(header, 0x44); more < EndOfChain - 1 && GetOffset(more) < _file.Length && seen.Add(more);)
        {
            var sector = Slice(GetOffset(more), _sectorSize);
            for (int offset = 0; offset < _sectorSize - 4; offset += 4) Add(ReadUInt32(sector, offset));
            more = ReadUInt32(sector, _sectorSize - 4);
        }

        return sectors;

        void Add(uint sector)
        {
            if (sector < EndOfChain - 1) sectors.Add(sector);
        }
    }

    private uint[] ReadTable(IEnumerable<uint> sectors)
    {
        var table = new List<uint>();
        foreach (uint number in sectors)
        {
            var sector = Slice(GetOffset(number), _sectorSize);
            for (int offset = 0; offset < _sectorSize; offset += 4) table.Add(ReadUInt32(sector, offset));
        }

        return [.. table];
    }

    private static IEnumerable<uint> FollowChain(uint start, uint[] next)
    {
        // A damaged file can have a chain that never ends.
        int steps = 0;
        for (uint sector = start; sector < next.Length && steps <= next.Length; sector = next[sector], steps++) yield return sector;
    }

    private long GetOffset(uint sector) => (sector + 1L) * _sectorSize;

    private ReadOnlySpan<byte> Slice(long offset, int length) =>
        offset + length <= _file.Length ? _file.AsSpan((int)offset, length) : throw new InvalidDataException("The file is too short.");

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
}
