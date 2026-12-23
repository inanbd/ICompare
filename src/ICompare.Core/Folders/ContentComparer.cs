using System.Buffers;
using Microsoft.Win32.SafeHandles;

namespace ICompare.Core.Folders;

/// <summary>Compares files byte by byte.</summary>
internal static class ContentComparer
{
    private const int BlockSize = 256 * 1024;

    /// <param name="read">Called with the number of bytes compared since the last call.</param>
    public static bool AreEqual(string left, string right, Action<long>? read, CancellationToken cancellationToken)
    {
        using var leftFile = Open(left);
        using var rightFile = Open(right);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(2 * BlockSize);
        try
        {
            for (long offset = 0; ;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int leftCount = Fill(leftFile, buffer.AsSpan(0, BlockSize), offset);
                int rightCount = Fill(rightFile, buffer.AsSpan(BlockSize, BlockSize), offset);
                if (!buffer.AsSpan(0, leftCount).SequenceEqual(buffer.AsSpan(BlockSize, rightCount))) return false;
                read?.Invoke(leftCount);
                if (leftCount < BlockSize) return true;
                offset += leftCount;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static SafeFileHandle Open(string path) =>
        File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);

    private static int Fill(SafeFileHandle file, Span<byte> buffer, long offset)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int count = RandomAccess.Read(file, buffer[total..], offset + total);
            if (count == 0) break;
            total += count;
        }

        return total;
    }
}
