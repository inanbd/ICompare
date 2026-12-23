using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace ICompare.Core.Binary;

/// <summary>Fast loops over two runs of bytes.</summary>
internal static class ByteMath
{
    /// <summary>How many positions hold different bytes. Both runs must be equally long.</summary>
    public static int CountDifferences(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        int equal = 0;
        var leftBlocks = MemoryMarshal.Cast<byte, Vector128<byte>>(left);
        var rightBlocks = MemoryMarshal.Cast<byte, Vector128<byte>>(right);
        for (int i = 0; i < leftBlocks.Length && i < rightBlocks.Length; i++)
        {
            equal += BitOperations.PopCount(Vector128.Equals(leftBlocks[i], rightBlocks[i]).ExtractMostSignificantBits());
        }

        for (int i = leftBlocks.Length * Vector128<byte>.Count; i < left.Length; i++)
        {
            if (left[i] == right[i]) equal++;
        }

        return left.Length - equal;
    }

    /// <summary>How many bytes at the end are the same.</summary>
    public static int CommonSuffixLength(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        const int blockSize = 512;
        int limit = Math.Min(left.Length, right.Length), length = 0;
        while (limit - length >= blockSize && left[^(length + blockSize)..^length].SequenceEqual(right[^(length + blockSize)..^length])) length += blockSize;
        while (length < limit && left[^(length + 1)] == right[^(length + 1)]) length++;
        return length;
    }
}
