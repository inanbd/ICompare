namespace ICompare.Core.Binary;

/// <summary>
/// A range of bytes with differences. If one side is longer, the bytes in excess stand together: the first
/// <see cref="Head"/> bytes of both sides belong next to each other, and so do the ones after the excess.
/// </summary>
/// <remarks>A difference may contain some equal bytes, so that a changed number does not become four differences.</remarks>
/// <param name="Head">Equals the number of bytes if both sides are equally long.</param>
public readonly record struct ByteHunk(long LeftStart, long LeftCount, long RightStart, long RightCount, long Head)
{
    public long LeftEnd => LeftStart + LeftCount;
    public long RightEnd => RightStart + RightCount;

    /// <summary>How many places the difference takes up when both sides are shown next to each other.</summary>
    public long CellCount => Math.Max(LeftCount, RightCount);

    /// <summary>True if one side has bytes without a counterpart.</summary>
    public bool HasGap => LeftCount != RightCount;

    /// <summary>
    /// Joins differences with fewer than <paramref name="minimumRun"/> equal bytes between them, unless
    /// bytes were inserted or deleted in both.
    /// </summary>
    internal static void Join(List<ByteHunk> hunks, long minimumRun)
    {
        int count = 0;
        for (int i = 0; i < hunks.Count; i++)
        {
            var hunk = hunks[i];
            if (count > 0 && hunks[count - 1] is var previous && hunk.LeftStart - previous.LeftEnd < minimumRun && !(previous.HasGap && hunk.HasGap))
            {
                long head = previous.HasGap ? previous.Head : hunk.LeftStart - previous.LeftStart + hunk.Head;
                hunks[count - 1] = new ByteHunk(
                    previous.LeftStart, hunk.LeftEnd - previous.LeftStart, previous.RightStart, hunk.RightEnd - previous.RightStart, head);
            }
            else
            {
                hunks[count++] = hunk;
            }
        }

        hunks.RemoveRange(count, hunks.Count - count);
    }
}
