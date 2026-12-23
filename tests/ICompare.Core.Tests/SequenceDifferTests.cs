using ICompare.Core.Diff;

namespace ICompare.Core.Tests;

public class SequenceDifferTests
{
    [Fact]
    public void MyersFindsShortestEditScript()
    {
        var random = new Random(3);
        for (int round = 0; round < 5000; round++)
        {
            int symbols = random.Next(1, 6);
            var left = RandomSequence(random, 14, symbols);
            var right = RandomSequence(random, 14, symbols);
            var (leftChanged, rightChanged) = MyersDiff.Diff(left, right, default);

            Assert.Equal(left.Where((_, i) => !leftChanged[i]), right.Where((_, i) => !rightChanged[i]));
            Assert.Equal(LongestCommonSubsequence(left, right), leftChanged.Count(changed => !changed));
        }
    }

    [Fact]
    public void MyersStaysCorrectWhenTheSearchIsCutOff()
    {
        var random = new Random(4);
        for (int round = 0; round < 20; round++)
        {
            var left = RandomSequence(random, 4000, 4);
            var right = RandomSequence(random, 4000, 4);
            var (leftChanged, rightChanged) = MyersDiff.Diff(left, right, default, budget: 1);
            Assert.Equal(left.Where((_, i) => !leftChanged[i]), right.Where((_, i) => !rightChanged[i]));
        }
    }

    [Theory]
    [InlineData(1 << 20)]
    [InlineData(4)] // Forces the sampled anchor search that is meant for huge files.
    public void HunksAlwaysTurnLeftIntoRight(int samplingThreshold)
    {
        var random = new Random(5);
        for (int round = 0; round < 5000; round++)
        {
            int symbols = random.Next(1, 200);
            var left = RandomSequence(random, 60, symbols);
            var right = round % 2 == 0 ? RandomSequence(random, 60, symbols) : Mutate(random, left, symbols);
            AssertValid(left, right, SequenceDiffer.Diff(left, right, default, samplingThreshold));
        }
    }

    [Fact]
    public void KeepsMovedBlocksTogether()
    {
        ulong[] left = [1, 2, 3, 4, 5, 6, 7, 8, 9];
        ulong[] right = [7, 8, 1, 2, 3, 4, 5, 6, 9];
        Assert.Equal([new DiffHunk(0, 0, 0, 2), new DiffHunk(6, 2, 8, 0)], SequenceDiffer.Diff(left, right));
    }

    [Fact]
    public void HandlesEmptyAndEqualInput()
    {
        Assert.Empty(SequenceDiffer.Diff([], []));
        Assert.Empty(SequenceDiffer.Diff([1, 2], [1, 2]));
        Assert.Equal([new DiffHunk(0, 0, 0, 2)], SequenceDiffer.Diff([], [1, 2]));
    }

    [Fact]
    public void CanBeCancelled() => Assert.Throws<OperationCanceledException>(
        () => SequenceDiffer.Diff([1, 2, 3], [3, 2, 1], new CancellationToken(true)));

    internal static void AssertValid(ulong[] left, ulong[] right, List<DiffHunk> hunks)
    {
        int leftLine = 0, rightLine = 0;
        foreach (var hunk in hunks)
        {
            Assert.True(hunk.LeftCount + hunk.RightCount > 0);
            Assert.True(leftLine == 0 && rightLine == 0 || hunk.LeftStart > leftLine, "Hunks must not touch.");
            Assert.Equal(left[leftLine..hunk.LeftStart], right[rightLine..hunk.RightStart]);
            leftLine = hunk.LeftEnd;
            rightLine = hunk.RightEnd;
        }

        Assert.Equal(left[leftLine..], right[rightLine..]);
    }

    private static ulong[] RandomSequence(Random random, int maxLength, int symbols) =>
        Enumerable.Range(0, random.Next(maxLength + 1)).Select(_ => (ulong)random.Next(symbols)).ToArray();

    private static ulong[] Mutate(Random random, ulong[] values, int symbols)
    {
        var result = values.ToList();
        for (int i = random.Next(6); i > 0; i--)
        {
            int position = random.Next(result.Count + 1);
            if (random.Next(2) == 0 || position == result.Count) result.Insert(position, (ulong)random.Next(symbols));
            else result.RemoveAt(position);
        }

        return [.. result];
    }

    private static int LongestCommonSubsequence(ulong[] left, ulong[] right)
    {
        var table = new int[left.Length + 1, right.Length + 1];
        for (int l = left.Length - 1; l >= 0; l--)
        {
            for (int r = right.Length - 1; r >= 0; r--)
            {
                table[l, r] = left[l] == right[r] ? table[l + 1, r + 1] + 1 : Math.Max(table[l + 1, r], table[l, r + 1]);
            }
        }

        return table[0, 0];
    }
}
