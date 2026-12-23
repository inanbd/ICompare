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

    /// <summary>Low for boundaries before an unindented line that follows a blank line.</summary>
    private static int BoundaryCost(TextDocument document, int line)
    {
        if (line == 0 || line == document.LineCount) return 0;
        int previous = Indentation(document.GetLineText(line - 1, 256));
        int next = Indentation(document.GetLineText(line, 256));
        if (next == Blank) return previous == Blank ? 20 : 20 + previous * 10;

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
