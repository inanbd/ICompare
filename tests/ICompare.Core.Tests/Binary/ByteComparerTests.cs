using ICompare.Core.Binary;
using ICompare.Core.Text;

namespace ICompare.Core.Tests.Binary;

public class ByteComparerTests
{
    [Theory]
    [InlineData(4 * 1024 * 1024)]
    [InlineData(2048)] // Forces the way that is meant for files that do not fit into memory.
    public void FindsAllDifferencesAfterRandomEdits(int loadedSize)
    {
        var random = new Random(1);
        for (int round = 0; round < 300; round++)
        {
            byte[] left = Generate(random, random.Next(30_000), random.Next(3));
            byte[] right = Edit(random, left, random.Next(8), keepsSize: round % 3 == 0);
            Check(left, right, Compare(left, right, loadedSize));
        }
    }

    [Theory]
    [InlineData(4 * 1024 * 1024)]
    [InlineData(2048)]
    public void HandlesUnrelatedFiles(int loadedSize)
    {
        var random = new Random(2);
        foreach (var (leftSize, rightSize) in new[] { (0, 0), (0, 5000), (5000, 0), (1, 1), (5000, 5000), (5000, 20_000), (20_000, 5000) })
        {
            byte[] left = Generate(random, leftSize, 0), right = Generate(random, rightSize, 0);
            var diff = Compare(left, right, loadedSize);
            Check(left, right, diff);
            Assert.InRange(diff.Hunks.Length, 0, 2);
        }
    }

    [Fact]
    public void KeepsFollowingBytesAlignedAfterAnInsertion()
    {
        byte[] left = Generate(new Random(3), 100_000, 0);
        byte[] right = [.. left[..5000], 1, 2, 3, .. left[5000..70_000], .. left[70_010..]];
        var diff = Compare(left, right);
        Assert.Equal(2, diff.Hunks.Length);
        Assert.Equal((0, 3), (diff.Hunks[0].LeftCount, diff.Hunks[0].RightCount));
        Assert.Equal((10, 0), (diff.Hunks[1].LeftCount, diff.Hunks[1].RightCount));
    }

    [Theory]
    [InlineData(4 * 1024 * 1024)]
    [InlineData(4096)]
    public void FindsShiftsInFilesOfTheSameSize(int loadedSize)
    {
        // Something is inserted near the start and something else is removed further down.
        byte[] left = Generate(new Random(4), 200_000, 0);
        byte[] right = [.. left[..300], 7, 8, 9, 10, .. left[300..150_000], .. left[150_004..]];
        var diff = Compare(left, right, loadedSize);
        Assert.Equal(2, diff.Hunks.Length);
        Assert.Equal(8, diff.Hunks.Sum(hunk => hunk.CellCount));
        Check(left, right, diff);
    }

    [Fact]
    public void ShowsAChangedNumberAsOneDifference()
    {
        byte[] left = Generate(new Random(5), 1000, 0);
        byte[] right = [.. left];
        foreach (int offset in new[] { 100, 103, 110, 500 }) right[offset] ^= 0xFF;
        Assert.Equal([new ByteHunk(100, 11, 100, 11, 11), new ByteHunk(500, 1, 500, 1, 1)], Compare(left, right).Hunks.ToArray());
    }

    [Fact]
    public void LinesUpWhatIsBeforeAndAfterAGap()
    {
        // Changed bytes on both sides of an insertion belong to their old values, not to the inserted ones.
        byte[] left = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];
        byte[] right = [99, 2, 3, 4, 5, 6, 50, 51, 52, 7, 8, 9, 10, 11, 98];
        Assert.Equal([new ByteHunk(0, 12, 0, 15, 6)], Compare(left, right).Hunks.ToArray());
    }

    [Fact]
    public void DoesNotTearReplacedBytesApart()
    {
        // Unrelated values share some bytes by chance. Lining those up would need two gaps for each of them.
        var random = new Random(6);
        for (int round = 0; round < 50; round++)
        {
            byte[] left = Generate(random, 600, 0);
            byte[] right = [.. left[..200], .. Generate(random, 100, 0), .. left[300..]];
            Assert.All(Compare(left, right).Hunks, hunk => Assert.False(hunk.HasGap));
        }
    }

    [Fact]
    public void FindsEditsAcrossLargeBlocks()
    {
        var random = new Random(7);
        byte[] left = Generate(random, 12_000_000, 0);
        using var output = new MemoryStream();
        int position = 0;
        for (int i = 1; i <= 100; i++)
        {
            int next = i * 119_000;
            output.Write(left, position, next - position);
            position = next;
            if (i % 3 == 0) output.Write(Generate(random, 5, 0));
            else if (i % 3 == 1) position += 7;
            else output.WriteByte((byte)(left[position++] ^ 0xFF));
        }

        output.Write(left, position, left.Length - position);
        byte[] right = output.ToArray();
        var diff = Compare(left, right, 1024 * 1024);
        Check(left, right, diff);
        Assert.Equal(100, diff.Hunks.Length);
        Assert.InRange(diff.Hunks.Sum(hunk => hunk.CellCount), 400, 460);
    }

    [Fact]
    public void ManyZerosDoNotTakeForever()
    {
        // Sparse files are the worst case for looking up chunks, because all of them are the same.
        byte[] left = new byte[6_000_000], right = new byte[6_000_100];
        var random = new Random(8);
        for (int i = 0; i < 2000; i++)
        {
            left[random.Next(left.Length)] = (byte)random.Next(256);
            right[random.Next(right.Length)] = (byte)random.Next(256);
        }

        Check(left, right, Compare(left, right));
        Check(left, right, Compare(left, right, 1024 * 1024));
    }

    [Fact]
    public void ChunksDoNotDependOnHowTheyAreRead()
    {
        var random = new Random(9);
        byte[] bytes = [.. Generate(random, 5_000_000, 0), .. new byte[5_000_000], .. Generate(random, 3_000_000, 1)];
        var chunker = new ByteChunker(256, 0);
        var (starts, hashes) = chunker.Cut(bytes.AsSpan(1000));
        var (blockStarts, blockHashes) = chunker.Cut(new MemoryByteSource(bytes), 1000, bytes.Length - 1000, null, default);
        Assert.Equal(starts.Select(start => (long)start), blockStarts);
        Assert.Equal(hashes, blockHashes);
        Assert.InRange(starts.Count, 20_000, 60_000);
    }

    [Fact]
    public void LayoutFindsEveryByteAgain()
    {
        var random = new Random(10);
        for (int round = 0; round < 50; round++)
        {
            byte[] left = Generate(random, 3000, 0), right = Edit(random, left, 6, false);
            var layout = new ByteLayout(Compare(left, right), left.Length, right.Length);
            var shown = (Left: new List<byte>(), Right: new List<byte>());
            for (long cell = 0; cell < layout.CellCount; cell++)
            {
                var (leftOffset, rightOffset, hasLeft, hasRight, _) = layout.GetRun(cell);
                Assert.True(hasLeft || hasRight);
                Assert.Equal((leftOffset, hasLeft), layout.GetOffset(CompareSide.Left, cell));
                Assert.Equal((rightOffset, hasRight), layout.GetOffset(CompareSide.Right, cell));
                if (hasLeft) Assert.Equal(cell, layout.GetCell(CompareSide.Left, leftOffset));
                if (hasRight) Assert.Equal(cell, layout.GetCell(CompareSide.Right, rightOffset));
                if (hasLeft) shown.Left.Add(left[leftOffset]);
                if (hasRight) shown.Right.Add(right[rightOffset]);
                if (layout.GetHunk(cell) < 0) Assert.Equal(left[leftOffset], right[rightOffset]);
            }

            Assert.Equal(left, shown.Left);
            Assert.Equal(right, shown.Right);
            Assert.Equal((left.Length, false), layout.GetOffset(CompareSide.Left, layout.CellCount));
        }
    }

    [Fact]
    public void HidesRowsFarFromDifferences()
    {
        byte[] left = Generate(new Random(11), 16 * 100, 0);
        byte[] right = [.. left];
        right[16 * 50] ^= 1;
        var layout = new ByteLayout(Compare(left, right), left.Length, right.Length);
        var rows = new ByteRows(layout, 16, context: 2, visibleCell: 16 * 10 + 3);

        // 8 hidden rows, 5 around the cell, 35 hidden, 5 around the difference, 47 hidden.
        Assert.Equal(13, rows.RowCount);
        Assert.Equal((0, 8 * 16, true), rows[0]);
        Assert.Equal((10 * 16, 16, false), rows[3]);
        Assert.Equal((13 * 16, 35 * 16, true), rows[6]);
        Assert.Equal((50 * 16, 16, false), rows[9]);
        Assert.Equal((53 * 16, 47 * 16, true), rows[12]);
        Assert.Equal(9, rows.GetRow(50 * 16 + 5));
        Assert.Equal(6, rows.GetRow(20 * 16));
        Assert.Equal(100, new ByteRows(layout, 16).RowCount);
        Assert.Equal(200, new ByteRows(layout, 8).RowCount);
    }

    private static ByteDiff Compare(byte[] left, byte[] right, int loadedSize = 4 * 1024 * 1024) =>
        ByteComparer.Compare(new MemoryByteSource(left), new MemoryByteSource(right), loadedSize: loadedSize);

    /// <summary>Everything outside of the differences must be equal, and they must be in order.</summary>
    private static void Check(byte[] left, byte[] right, ByteDiff diff)
    {
        long leftEnd = 0, rightEnd = 0;
        foreach (var hunk in diff.Hunks.Append(new ByteHunk(left.Length, 0, right.Length, 0, 0)))
        {
            Assert.True(hunk.LeftStart >= leftEnd && hunk.RightStart >= rightEnd);
            Assert.True(left.AsSpan((int)leftEnd..(int)hunk.LeftStart).SequenceEqual(right.AsSpan((int)rightEnd..(int)hunk.RightStart)));
            Assert.InRange(hunk.Head, 0, Math.Min(hunk.LeftCount, hunk.RightCount));
            if (!hunk.HasGap) Assert.Equal(hunk.LeftCount, hunk.Head);
            leftEnd = hunk.LeftEnd;
            rightEnd = hunk.RightEnd;
        }

        Assert.Equal(left.AsSpan().SequenceEqual(right), diff.IsIdentical);
        Assert.All(diff.Hunks, hunk => Assert.True(hunk.CellCount > 0));
    }

    /// <param name="kind">0 for random bytes, 1 for few different ones, 2 for mostly zeros.</param>
    private static byte[] Generate(Random random, int size, int kind)
    {
        var bytes = new byte[size];
        if (kind == 0) random.NextBytes(bytes);
        for (int i = 0; i < size && kind > 0; i++)
        {
            bytes[i] = kind == 1 ? (byte)random.Next(3) : random.Next(50) == 0 ? (byte)random.Next(256) : (byte)0;
        }

        return bytes;
    }

    private static byte[] Edit(Random random, byte[] bytes, int count, bool keepsSize)
    {
        var result = bytes.ToList();
        for (int i = 0; i < count; i++)
        {
            int start = random.Next(result.Count + 1), size = Math.Min(random.Next(1, 100), result.Count - start);
            int kind = random.Next(3);
            if (kind != 1) result.RemoveRange(start, size);
            if (kind != 0) result.InsertRange(start, Generate(random, kind == 1 ? random.Next(1, 100) : size, 0));
        }

        if (!keepsSize) return [.. result];
        while (result.Count < bytes.Length) result.Insert(random.Next(result.Count + 1), (byte)random.Next(256));
        return [.. result.Take(bytes.Length)];
    }
}
