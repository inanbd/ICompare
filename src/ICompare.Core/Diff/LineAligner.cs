using System.Collections.Immutable;
using ICompare.Core.Text;

namespace ICompare.Core.Diff;

/// <summary>Finds lines inside a changed block that were edited rather than replaced, so they can be shown side by side.</summary>
internal static class LineAligner
{
    private const int MaxHunkCells = 40_000;
    private const long MaxTotalCells = 4_000_000;
    private const int MaxLineBytes = 1024;
    private const double MinimumSimilarity = 0.5;

    public static ImmutableArray<ImmutableArray<LinePair>> Align(
        TextDocument left, TextDocument right, List<DiffHunk> hunks, CancellationToken cancellationToken)
    {
        var result = new ImmutableArray<LinePair>[hunks.Count];
        long budget = MaxTotalCells;
        for (int i = 0; i < hunks.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hunk = hunks[i];
            long cells = (long)hunk.LeftCount * hunk.RightCount;

            // Single lines and very large blocks are simply paired from the top.
            if (cells <= 1 || cells > MaxHunkCells || cells > budget)
            {
                result[i] = [];
                continue;
            }

            budget -= cells;
            result[i] = Align(left, right, hunk);
        }

        return ImmutableArray.Create(result);
    }

    private static ImmutableArray<LinePair> Align(TextDocument left, TextDocument right, DiffHunk hunk)
    {
        var leftGrams = Enumerable.Range(hunk.LeftStart, hunk.LeftCount).Select(line => GetBigrams(left, line)).ToArray();
        var rightGrams = Enumerable.Range(hunk.RightStart, hunk.RightCount).Select(line => GetBigrams(right, line)).ToArray();
        int n = leftGrams.Length, m = rightGrams.Length;

        // best[l, r] = highest total similarity for the lines from l and r onwards.
        var best = new double[n + 1, m + 1];
        var similarity = new double[n, m];
        for (int l = n - 1; l >= 0; l--)
        {
            for (int r = m - 1; r >= 0; r--)
            {
                double score = Similarity(leftGrams[l], rightGrams[r]);
                similarity[l, r] = score;
                best[l, r] = Math.Max(best[l + 1, r], best[l, r + 1]);
                if (score >= MinimumSimilarity) best[l, r] = Math.Max(best[l, r], best[l + 1, r + 1] + score);
            }
        }

        var pairs = ImmutableArray.CreateBuilder<LinePair>();
        for (int l = 0, r = 0; l < n && r < m;)
        {
            if (similarity[l, r] >= MinimumSimilarity && best[l, r] == best[l + 1, r + 1] + similarity[l, r])
            {
                pairs.Add(new LinePair(l++, r++));
            }
            else if (best[l, r] == best[l + 1, r])
            {
                l++;
            }
            else
            {
                r++;
            }
        }

        return pairs.ToImmutable();
    }

    /// <summary>The line's pairs of neighbouring non-space characters, sorted.</summary>
    private static int[] GetBigrams(TextDocument document, int line)
    {
        var grams = new List<int>();
        int previous = 0;
        foreach (char c in document.GetLineText(line, MaxLineBytes))
        {
            if (char.IsWhiteSpace(c)) continue;
            grams.Add(previous << 16 | c);
            previous = c;
        }

        grams.Sort();
        return [.. grams];
    }

    /// <summary>Dice coefficient of two sorted multisets: 0 for nothing in common, 1 for equal.</summary>
    private static double Similarity(int[] left, int[] right)
    {
        if (left.Length == 0 || right.Length == 0) return left.Length == right.Length ? 1 : 0;
        if (2.0 * Math.Min(left.Length, right.Length) / (left.Length + right.Length) < MinimumSimilarity) return 0;

        int common = 0;
        for (int l = 0, r = 0; l < left.Length && r < right.Length;)
        {
            if (left[l] == right[r])
            {
                common++;
                l++;
                r++;
            }
            else if (left[l] < right[r]) l++;
            else r++;
        }

        return 2.0 * common / (left.Length + right.Length);
    }
}
