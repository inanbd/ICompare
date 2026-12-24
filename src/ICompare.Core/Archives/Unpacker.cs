using System.Buffers;
using Microsoft.Win32.SafeHandles;

namespace ICompare.Core.Archives;

/// <summary>Writes files from archives to disk.</summary>
internal static class Unpacker
{
    private const int BufferSize = 256 * 1024;
    private const string OriginStream = ":Zone.Identifier";

    /// <summary>Unpacks a file into a new one, with its date.</summary>
    /// <param name="archivePath">The archive on disk that it comes from, or null.</param>
    /// <param name="written">Called with the number of bytes written since the last call.</param>
    public static void Unpack(Stream contents, string? archivePath, string target, DateTime modifiedUtc, Action<long>? written, CancellationToken cancellationToken)
    {
        using (var file = File.OpenHandle(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, FileOptions.None, GetPreallocationSize(contents.Length)))
        {
            Write(contents, file, written, cancellationToken);
        }

        CopyOrigin(archivePath, target);
        File.SetLastWriteTimeUtc(target, modifiedUtc);
    }

    public static void Write(Stream contents, SafeFileHandle target, Action<long>? written, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            for (long position = 0; ;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = contents.Read(buffer, 0, buffer.Length);
                if (count == 0) return;
                RandomAccess.Write(target, buffer.AsSpan(0, count), position);
                position += count;
                written?.Invoke(count);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Reserving space avoids fragments, and tells at once if the drive is too full. For small files it only takes time.</summary>
    public static long GetPreallocationSize(long size) => size > BufferSize ? size : 0;

    /// <summary>
    /// Windows remembers which files come from the internet, and warns before it starts one. What is unpacked from
    /// such a file comes from there too.
    /// </summary>
    public static void CopyOrigin(string? archivePath, string target)
    {
        if (!OperatingSystem.IsWindows() || archivePath is null) return;
        try
        {
            if (File.Exists(archivePath + OriginStream)) File.WriteAllBytes(target + OriginStream, File.ReadAllBytes(archivePath + OriginStream));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Not all drives can store this, and Explorer does not insist on it either.
        }
    }
}
