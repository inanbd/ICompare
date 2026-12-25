using System.Collections.Immutable;

namespace ICompare.Core.Diff;

/// <summary>A block of differing lines. One count may be zero, for a pure insertion or deletion.</summary>
/// <param name="IsUnimportant">True if only something differs that does not matter to the user.</param>
public readonly record struct DiffHunk(int LeftStart, int LeftCount, int RightStart, int RightCount, bool IsUnimportant = false)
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
        ImportantCount = hunks.Length;
        foreach (var hunk in hunks)
        {
            if (hunk.IsUnimportant) ImportantCount--;
        }
    }

    public ImmutableArray<DiffHunk> Hunks { get; }

    /// <summary>For each hunk, the similar lines found in it, in ascending order. May be empty.</summary>
    public ImmutableArray<ImmutableArray<LinePair>> Alignments { get; }

    /// <summary>
    /// True if the files are the same byte for byte. If this is false and there are no hunks, the only
    /// differences are ones the options ignore.
    /// </summary>
    public bool IsIdentical { get; }

    /// <summary>The number of hunks that count.</summary>
    public int ImportantCount { get; }

    public int UnimportantCount => Hunks.Length - ImportantCount;

    /// <summary>The first hunk that counts, looking from an index on in a direction, or -1.</summary>
    /// <param name="direction">1 or -1.</param>
    public int FindImportant(int index, int direction)
    {
        while (index >= 0 && index < Hunks.Length && Hunks[index].IsUnimportant) index += direction;
        return index >= 0 && index < Hunks.Length ? index : -1;
    }

    /// <summary>The number of hunks that count before an index.</summary>
    public int CountImportantBefore(int index)
    {
        if (UnimportantCount == 0) return index;
        int count = 0;
        foreach (var hunk in Hunks.AsSpan()[..index])
        {
            if (!hunk.IsUnimportant) count++;
        }

        return count;
    }

    /// <summary>The same hunks, with other ones that count.</summary>
    /// <param name="areUnimportant">For each hunk, or null if all of them count.</param>
    internal TextDiff WithImportance(bool[]? areUnimportant)
    {
        var hunks = ImmutableArray.CreateBuilder<DiffHunk>(Hunks.Length);
        for (int i = 0; i < Hunks.Length; i++) hunks.Add(Hunks[i] with { IsUnimportant = areUnimportant?[i] == true });
        return new TextDiff(hunks.MoveToImmutable(), Alignments, IsIdentical);
    }

    /// <summary>Removes all hunks that count, whose lines were just copied to the right or left, and renumbers the others.</summary>
    internal TextDiff ResolveImportant(bool toRight)
    {
        var hunks = ImmutableArray.CreateBuilder<DiffHunk>(UnimportantCount);
        var alignments = ImmutableArray.CreateBuilder<ImmutableArray<LinePair>>(UnimportantCount);
        int shift = 0;
        for (int i = 0; i < Hunks.Length; i++)
        {
            var hunk = Hunks[i];
            if (hunk.IsUnimportant)
            {
                hunks.Add(toRight ? hunk with { RightStart = hunk.RightStart + shift } : hunk with { LeftStart = hunk.LeftStart - shift });
                alignments.Add(Alignments[i]);
            }
            else
            {
                shift += hunk.LeftCount - hunk.RightCount;
            }
        }

        return new TextDiff(hunks.MoveToImmutable(), alignments.MoveToImmutable(), false);
    }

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
