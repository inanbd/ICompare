using ICompare.Core.Text;

namespace ICompare.Core.Diff;

/// <summary>
/// An inserted or deleted block can often be drawn in several places with the same meaning, for example
/// starting at a closing brace or at the function after it. This picks the position that reads best.
/// </summary>
internal static class HunkSlider
{
    private const int MaxHunks = 20_000;
    private const int MaxShift = 100;
    private const int Blank = -1;

    public static void Slide(
        List<DiffHunk> hunks, ulong[] left, ulong[] right, TextDocument leftDocument, TextDocument rightDocument,
        CancellationToken cancellationToken)
    {
        if (hunks.Count > MaxHunks) return;
        for (int i = 0; i < hunks.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hunk = hunks[i];
            if ((hunk.LeftCount == 0) == (hunk.RightCount == 0)) continue;

            bool inRight = hunk.LeftCount == 0;
            var hashes = inRight ? right : left;
            var document = inRight ? rightDocument : leftDocument;
            int start = inRight ? hunk.RightStart : hunk.LeftStart;
            int count = inRight ? hunk.RightCount : hunk.LeftCount;

            // Keep at least one equal line between neighbours so that hunks never touch.
            int lowest = i == 0 ? 0 : (inRight ? hunks[i - 1].RightEnd : hunks[i - 1].LeftEnd) + 1;
            int highest = i == hunks.Count - 1
                ? hashes.Length - count
                : (inRight ? hunks[i + 1].RightStart : hunks[i + 1].LeftStart) - count - 1;
            lowest = Math.Max(lowest, start - MaxShift);
            highest = Math.Min(highest, start + MaxShift);

            int first = start, last = start;
            while (first > lowest && hashes[first - 1] == hashes[first + count - 1]) first--;
            while (last < highest && hashes[last] == hashes[last + count]) last++;
            if (first == last) continue;

            int best = start, bestCost = int.MaxValue;
            for (int position = first; position <= last; position++)
            {
                int cost = BoundaryCost(document, position) + BoundaryCost(document, position + count);
                if (cost <= bestCost) (best, bestCost) = (position, cost);
            }

            int shift = best - start;
            hunks[i] = hunk with { LeftStart = hunk.LeftStart + shift, RightStart = hunk.RightStart + shift };
        }
    }

    /// <summary>
    /// Separates an edited line from a block that was inserted or deleted right next to it. That works when
    /// the block can move away, because it ends (or starts) with the same lines as its surroundings.
    /// </summary>
    public static List<DiffHunk> Split(
        List<DiffHunk> hunks, ulong[] left, ulong[] right, TextDocument leftDocument, TextDocument rightDocument,
        CancellationToken cancellationToken)
    {
        if (hunks.Count > MaxHunks) return hunks;
        var alignments = LineAligner.Align(leftDocument, rightDocument, hunks, cancellationToken);
        var result = new List<DiffHunk>(hunks.Count);
        for (int i = 0; i < hunks.Count; i++)
        {
            var hunk = hunks[i];
            if (alignments[i].IsEmpty)
            {
                result.Add(hunk);
                continue;
            }

            var first = alignments[i][0];
            var last = alignments[i][^1];
            int previousEnd = result.Count == 0 ? 0 : result[^1].LeftEnd + 1;
            int nextStart = i == hunks.Count - 1 ? left.Length : hunks[i + 1].LeftStart - 1;

            // Lines before the first edited line, if only one side has any.
            if (first.Left == 0 != (first.Right == 0))
            {
                bool inLeft = first.Left > 0;
                var hashes = inLeft ? left : right;
                int start = inLeft ? hunk.LeftStart : hunk.RightStart;
                int count = inLeft ? first.Left : first.Right;
                int limit = hunk.LeftStart - previousEnd;
                int shift = FindBestShift(hashes, inLeft ? leftDocument : rightDocument, start, count, limit, -1);
                if (shift > 0)
                {
                    result.Add(new DiffHunk(hunk.LeftStart - shift, first.Left, hunk.RightStart - shift, first.Right));
                    hunk = new DiffHunk(hunk.LeftStart + first.Left, hunk.LeftCount - first.Left,
                        hunk.RightStart + first.Right, hunk.RightCount - first.Right);
                    last = new LinePair(last.Left - first.Left, last.Right - first.Right);
                }
            }

            // Lines after the last edited line, if only one side has any.
            int leftRest = hunk.LeftCount - last.Left - 1, rightRest = hunk.RightCount - last.Right - 1;
            if (leftRest == 0 != (rightRest == 0))
            {
                bool inLeft = leftRest > 0;
                var hashes = inLeft ? left : right;
                int count = inLeft ? leftRest : rightRest;
                int start = (inLeft ? hunk.LeftEnd : hunk.RightEnd) - count;
                int limit = nextStart - hunk.LeftEnd;
                int shift = FindBestShift(hashes, inLeft ? leftDocument : rightDocument, start, count, limit, 1);
                if (shift > 0)
                {
                    result.Add(hunk with { LeftCount = hunk.LeftCount - leftRest, RightCount = hunk.RightCount - rightRest });
                    hunk = new DiffHunk(hunk.LeftEnd - leftRest + shift, leftRest, hunk.RightEnd - rightRest + shift, rightRest);
                }
            }

            result.Add(hunk);
        }

        return result;
    }

    /// <summary>How far to move a block up (-1) or down (1). Returns 0 if it cannot move.</summary>
    private static int FindBestShift(ulong[] hashes, TextDocument document, int start, int count, int limit, int direction)
    {
        int best = 0, bestCost = int.MaxValue;
        for (int shift = 1; shift <= Math.Min(limit, MaxShift); shift++)
        {
            int position = start + shift * direction;
            bool movable = direction > 0
                ? hashes[position - 1] == hashes[position - 1 + count]
                : hashes[position] == hashes[position + count];
            if (!movable) break;

            int cost = BoundaryCost(document, position) + BoundaryCost(document, position + count);
            if (cost <= bestCost) (best, bestCost) = (shift, cost);
        }

        return best;
    }

    /// <summary>
    /// Lowest before an unindented line that follows a blank line, and next lowest right after an
    /// unindented line such as a closing brace.
    /// </summary>
    private static int BoundaryCost(TextDocument document, int line)
    {
        if (line == 0 || line == document.LineCount) return 0;
        int previous = Indentation(document.GetLineText(line - 1, 256));
        int next = Indentation(document.GetLineText(line, 256));
        if (next == Blank) return previous == Blank ? 20 : 4 + previous * 10;

        int cost = next * 10;
        if (previous != Blank) cost += 3;
        if (previous > next) cost += 5;
        return cost;
    }

    private static int Indentation(string text)
    {
        int width = 0;
        foreach (char c in text)
        {
            if (c == '\t') width += 4;
            else if (char.IsWhiteSpace(c)) width++;
            else return width;
        }

        return Blank;
    }
}
