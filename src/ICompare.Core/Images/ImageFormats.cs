using System.Buffers.Binary;

namespace ICompare.Core.Images;

/// <summary>Recognises pictures by the first bytes of a file. Names can be wrong, for example those of temporary files from Git.</summary>
public static class ImageFormats
{
    /// <summary>Returns the name of the format, or null if the file is not a picture that Windows may be able to read.</summary>
    /// <param name="start">The first bytes of the file; 32 are enough.</param>
    public static string? Detect(ReadOnlySpan<byte> start)
    {
        if (start.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return "PNG";
        if (start.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])) return "JPEG";
        if (start.StartsWith("GIF87a"u8) || start.StartsWith("GIF89a"u8)) return "GIF";
        if (start.StartsWith("II*\0"u8) || start.StartsWith("MM\0*"u8)) return "TIFF";
        if (start.StartsWith((ReadOnlySpan<byte>)[0, 0, 1, 0]) && start.Length >= 22 && start[4] > 0 && start[5] == 0) return "ICO";
        if (start.StartsWith((ReadOnlySpan<byte>)[0x49, 0x49, 0xBC, 0x01])) return "JPEG XR";
        if (start.StartsWith("RIFF"u8) && start.Length >= 12 && start[8..].StartsWith("WEBP"u8)) return "WebP";

        // Two letters are not much, so also check that a header of a known size follows.
        if (start.StartsWith("BM"u8) && start.Length >= 18 && BinaryPrimitives.ReadUInt32LittleEndian(start[14..]) is 12 or 40 or 52 or 56 or 64 or 108 or 124) return "BMP";
        if (start.Length >= 12 && start[4..].StartsWith("ftyp"u8))
        {
            var brand = start.Slice(8, 4);
            if (brand.SequenceEqual("avif"u8)) return "AVIF";
            if (brand.SequenceEqual("heic"u8) || brand.SequenceEqual("heix"u8) || brand.SequenceEqual("mif1"u8)) return "HEIF";
        }

        return null;
    }
}
