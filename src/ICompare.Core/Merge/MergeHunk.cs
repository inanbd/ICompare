using System.Collections.Immutable;
using ICompare.Core.Diff;

namespace ICompare.Core.Merge;

/// <summary>Who changed a part of the text since the common base.</summary>
public enum MergeKind
{
    /// <summary>Neither side. The part is there because the user edited it in the result.</summary>
    Unchanged,
    Left,
    Right,

    /// <summary>Both sides, without getting in each other's way. Usually they made the same change.</summary>
    Both,

    /// <summary>Both sides changed the same lines, or lines next to each other, in different ways.</summary>
    Conflict,
}

/// <summary>What the result contains for a part of the text.</summary>
public enum MergeChoice
{
    /// <summary>Not decided yet. The result shows the base until then.</summary>
    None,
    Left,
    Right,
    Base,
    LeftThenRight,
    RightThenLeft,

    /// <summary>The user typed something of their own.</summary>
    Edited,
}

/// <summary>How far the work on a part of the text is.</summary>
public enum MergeState
{
    /// <summary>A conflict that the user has to decide.</summary>
    Open,

    /// <summary>The changes fit together, so they were merged without asking.</summary>
    Automatic,

    /// <summary>The user chose a version, or typed something.</summary>
    Decided,
}

/// <summary>A run of lines. The count may be zero, and then the start is the next line.</summary>
public readonly record struct LineRange(int Start, int Count)
{
    public int End => Start + Count;

    internal static LineRange FromTo(int start, int end) => new(start, end - start);
}

/// <summary>Rows with lines on the same sides. A side without lines carries the number of its next line.</summary>
internal readonly record struct MergeRun(LineNumbers First, SideSet Sides, int Lines);

/// <summary>A part of the text where the three inputs or the result differ. All lines between two hunks are equal.</summary>
public sealed class MergeHunk
{
    public required LineRange Base { get; init; }
    public required LineRange Left { get; init; }
    public required LineRange Right { get; init; }
    public required MergeKind Kind { get; init; }
    public MergeChoice Choice { get; init; }

    /// <summary>The number of lines in the result.</summary>
    public int ResultCount { get; init; }

    public MergeState State => (Kind, Choice) switch
    {
        (MergeKind.Conflict, MergeChoice.None) => MergeState.Open,
        (MergeKind.Left or MergeKind.Both, MergeChoice.Left) or (MergeKind.Right, MergeChoice.Right) => MergeState.Automatic,
        _ => MergeState.Decided,
    };

    /// <summary>True for a conflict that the user has to decide.</summary>
    public bool IsOpen => State == MergeState.Open;

    /// <summary>How the lines of the inputs are put next to each other.</summary>
    internal ImmutableArray<MergeRun> Runs { get; init; } = [];

    /// <summary>The side whose lines stand next to the lines of the result, or null to start at the top.</summary>
    internal CompareSide? ResultFollows { get; init; }

    /// <summary>True if the result contains the lines of this side.</summary>
    public bool IsTaken(CompareSide side) => Choice switch
    {
        MergeChoice.None or MergeChoice.Edited => false,
        MergeChoice.Left when Kind == MergeKind.Both => side is CompareSide.Left or CompareSide.Right,
        _ => GetSides(Choice).Contains(side),
    };

    /// <summary>The side that a line of the result comes from, or null if there is no answer.</summary>
    /// <param name="line">Counted from the start of the hunk.</param>
    public CompareSide? GetOrigin(int line)
    {
        if (Choice is MergeChoice.None or MergeChoice.Edited) return null;
        foreach (var side in GetSides(Choice))
        {
            int count = GetRange(side).Count;
            if (line < count) return side;
            line -= count;
        }

        return null;
    }

    public LineRange GetRange(CompareSide side) => side switch
    {
        CompareSide.Left => Left,
        CompareSide.Right => Right,
        CompareSide.Base => Base,
        _ => throw new ArgumentOutOfRangeException(nameof(side), "The result moves with every edit. The session knows where it is."),
    };

    internal MergeHunk With(MergeChoice choice, int resultCount, CompareSide? resultFollows) => new()
    {
        Base = Base, Left = Left, Right = Right, Kind = Kind, Runs = Runs,
        Choice = choice, ResultCount = resultCount, ResultFollows = resultFollows,
    };

    /// <summary>The sides whose lines a choice takes, in order.</summary>
    internal static CompareSide[] GetSides(MergeChoice choice) => choice switch
    {
        MergeChoice.None or MergeChoice.Base => [CompareSide.Base],
        MergeChoice.Left => [CompareSide.Left],
        MergeChoice.Right => [CompareSide.Right],
        MergeChoice.LeftThenRight => [CompareSide.Left, CompareSide.Right],
        MergeChoice.RightThenLeft => [CompareSide.Right, CompareSide.Left],
        _ => throw new ArgumentOutOfRangeException(nameof(choice)),
    };
}
