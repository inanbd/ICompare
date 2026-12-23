using System.Collections.Immutable;

namespace ICompare.Core.Diff;

/// <summary>A block of differing lines. One count may be zero, for a pure insertion or deletion.</summary>
public readonly record struct DiffHunk(int LeftStart, int LeftCount, int RightStart, int RightCount)
{
    public int LeftEnd => LeftStart + LeftCount;
    public int RightEnd => RightStart + RightCount;
}

/// <summary>Two lines inside a hunk that should be shown side by side, relative to the start of the hunk.</summary>
public readonly record struct LinePair(int Left, int Right);

/// <summary>The differences between two documents, in ascending order. Everything between hunks is equal.</summary>
public sealed class TextDiff
{
    internal TextDiff(
        ImmutableArray<DiffHunk> hunks, ImmutableArray<ImmutableArray<LinePair>> alignments, bool isIdentical)
    {
        Hunks = hunks;
        Alignments = alignments;
        IsIdentical = isIdentical;
    }

    public ImmutableArray<DiffHunk> Hunks { get; }

    /// <summary>For each hunk, the similar lines found in it, in ascending order. May be empty.</summary>
    public ImmutableArray<ImmutableArray<LinePair>> Alignments { get; }

    /// <summary>
    /// True if the files are the same byte for byte. If this is false and there are no hunks, the only
    /// differences are ones the options ignore.
    /// </summary>
    public bool IsIdentical { get; }

    /// <summary>Removes a hunk whose lines were just copied to the right or left, and renumbers what follows.</summary>
    internal TextDiff Resolve(int index, bool toRight)
    {
        var resolved = Hunks[index];
        int shift = resolved.LeftCount - resolved.RightCount;
        var hunks = ImmutableArray.CreateBuilder<DiffHunk>(Hunks.Length - 1);
        hunks.AddRange(Hunks.AsSpan()[..index]);
        foreach (var hunk in Hunks.AsSpan()[(index + 1)..])
        {
            hunks.Add(toRight
                ? hunk with { RightStart = hunk.RightStart + shift }
                : hunk with { LeftStart = hunk.LeftStart - shift });
        }

        return new TextDiff(hunks.MoveToImmutable(), Alignments.RemoveAt(index), false);
    }
}
