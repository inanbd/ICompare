using System.Buffers;
using ICompare.Core.Archives;

namespace ICompare.Core.Folders;

/// <summary>Compares and reads files byte by byte.</summary>
public static class ContentComparer
{
    private const int BlockSize = 256 * 1024;

    /// <summary>Handles the next bytes of a file.</summary>
    internal delegate void BlockHandler(ReadOnlySpan<byte> block);

    /// <summary>Compares two files, which can be in archives.</summary>
    public static bool AreEqual(string left, string right, CancellationToken cancellationToken)
    {
        using var leftStream = new FileStream(ArchivePath.OpenFile(left, cancellationToken), FileAccess.Read, bufferSize: 0);
        using var rightStream = new FileStream(ArchivePath.OpenFile(right, cancellationToken), FileAccess.Read, bufferSize: 0);
        return AreEqual(leftStream, rightStream, null, cancellationToken);
    }

    /// <param name="read">Called with the number of bytes compared since the last call.</param>
    internal static bool AreEqual(Stream left, Stream right, Action<long>? read, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(2 * BlockSize);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int leftCount = Fill(left, buffer, 0);
                int rightCount = Fill(right, buffer, BlockSize);
                if (!buffer.AsSpan(0, leftCount).SequenceEqual(buffer.AsSpan(BlockSize, rightCount))) return false;
                read?.Invoke(leftCount);
                if (leftCount < BlockSize) return true;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Reads a file to its end.</summary>
    /// <param name="read">Called with the number of bytes read since the last call.</param>
    internal static void ForEachBlock(Stream stream, BlockHandler handle, Action<long>? read, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BlockSize);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = stream.Read(buffer, 0, buffer.Length);
                if (count == 0) return;
                handle(buffer.AsSpan(0, count));
                read?.Invoke(count);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static int Fill(Stream stream, byte[] buffer, int offset)
    {
        int total = 0;
        while (total < BlockSize)
        {
            int count = stream.Read(buffer, offset + total, BlockSize - total);
            if (count == 0) break;
            total += count;
        }

        return total;
    }
}
