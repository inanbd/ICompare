using System.IO.Hashing;
using System.Text;

namespace ICompare.Core.Tests.Archives;

/// <summary>Writes ZIP archives byte by byte, so that they can also be old, strange or wrong.</summary>
public sealed class ZipWriter
{
    private const int StartOfYear2026 = (2026 - 1980) << 9 | 1 << 5 | 1;

    private readonly MemoryStream _files = new();
    private readonly MemoryStream _directory = new();
    private int _count;

    /// <summary>Puts all sizes and positions into fields for large archives, although they are small.</summary>
    public bool IsLarge { get; init; }

    public ZipWriter Add(
        string name, string text = "", ushort flags = 0x800, byte[]? rawName = null, byte[]? extra = null, ushort method = 0, byte[]? packed = null,
        int time = 0, int date = StartOfYear2026, long? size = null, uint? checksum = null, uint attributes = 0, byte system = 0)
    {
        byte[] content = Encoding.UTF8.GetBytes(text), nameBytes = rawName ?? Encoding.UTF8.GetBytes(name);
        packed ??= content;
        uint crc = checksum ?? Crc32.HashToUInt32(content);
        long position = _files.Length, realSize = size ?? content.Length;

        var local = new BinaryWriter(_files);
        local.Write(0x04034b50u);
        Write(local, 45, flags, method, (ushort)time, (ushort)date);
        local.Write(crc);
        local.Write((uint)packed.Length);
        local.Write((uint)realSize);
        Write(local, (ushort)nameBytes.Length, 3);
        local.Write(nameBytes);
        local.Write("xxx"u8); // Not the same as in the directory, on purpose.
        local.Write(packed);

        extra ??= [];
        if (IsLarge) extra = [.. Field(1, [.. BitConverter.GetBytes(realSize), .. BitConverter.GetBytes((long)packed.Length), .. BitConverter.GetBytes(position)]), .. extra];
        var entry = new BinaryWriter(_directory);
        entry.Write(0x02014b50u);
        entry.Write((byte)45);
        entry.Write(system);
        Write(entry, 45, flags, method, (ushort)time, (ushort)date);
        entry.Write(crc);
        entry.Write(IsLarge ? uint.MaxValue : (uint)packed.Length);
        entry.Write(IsLarge ? uint.MaxValue : (uint)realSize);
        Write(entry, (ushort)nameBytes.Length, (ushort)extra.Length, 2, 0, 0);
        entry.Write(attributes);
        entry.Write(IsLarge ? uint.MaxValue : (uint)position);
        entry.Write(nameBytes);
        entry.Write(extra);
        entry.Write("??"u8); // A comment.
        _count++;
        return this;
    }

    public static byte[] Field(ushort id, byte[] data) => [.. BitConverter.GetBytes(id), .. BitConverter.GetBytes((ushort)data.Length), .. data];

    /// <param name="prefix">Bytes in front of the archive. The archive does not know about them.</param>
    public byte[] Build(string comment = "", int prefix = 0)
    {
        var result = new MemoryStream();
        var writer = new BinaryWriter(result);
        writer.Write(new byte[prefix]);
        writer.Write(_files.ToArray());
        writer.Write(_directory.ToArray());
        if (IsLarge)
        {
            writer.Write(0x06064b50u);
            writer.Write(44L);
            Write(writer, 45, 45);
            writer.Write(0L); // Number of this disk, and of the one with the directory.
            writer.Write((long)_count);
            writer.Write((long)_count);
            writer.Write(_directory.Length);
            writer.Write(_files.Length);
            writer.Write(0x07064b50u);
            writer.Write(0);
            writer.Write(_files.Length + _directory.Length);
            writer.Write(1);
        }

        writer.Write(0x06054b50u);
        Write(writer, 0, 0, IsLarge ? ushort.MaxValue : (ushort)_count, IsLarge ? ushort.MaxValue : (ushort)_count);
        writer.Write(IsLarge ? uint.MaxValue : (uint)_directory.Length);
        writer.Write(IsLarge ? uint.MaxValue : (uint)_files.Length);
        writer.Write((ushort)comment.Length);
        writer.Write(Encoding.ASCII.GetBytes(comment));
        return result.ToArray();
    }

    private static void Write(BinaryWriter writer, params ReadOnlySpan<ushort> values)
    {
        foreach (ushort value in values) writer.Write(value);
    }
}
