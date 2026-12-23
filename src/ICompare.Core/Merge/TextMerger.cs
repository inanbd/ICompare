using System.Collections.Immutable;
using ICompare.Core.Diff;
using ICompare.Core.Text;

namespace ICompare.Core.Merge;

/// <summary>Finds out which changes of two versions fit together and which are in conflict.</summary>
internal static class TextMerger
{
    private const long MaxDirectBytes = 1024 * 1024;

    /// <summary>Lines have to match exactly. Only the kind of line break does not matter.</summary>
    public static CompareOptions Options => CompareOptions.Default;

    /// <summary>All changes, in order, with every change that is not a conflict already decided.</summary>
    public static ImmutableArray<MergeHunk> Merge(
        TextDocument middle, TextDocument left, TextDocument right,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var leftDiff = TextComparer.Compare(middle, left, Options, progress.Part(0, 0.45), cancellationToken);
        var rightDiff = TextComparer.Compare(middle, right, Options, progress.Part(0.45, 0.9), cancellationToken);

        var result = ImmutableArray.CreateBuilder<MergeHunk>();
        int l = 0, r = 0;
        while (l < leftDiff.Hunks.Length || r < rightDiff.Hunks.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int firstLeft = l, firstRight = r;
            int start = Math.Min(GetStart(leftDiff, l), GetStart(rightDiff, r)), end = start;

            // Changes that touch belong together: with no line between them, nobody can tell which comes first.
            while (true)
            {
                if (GetStart(leftDiff, l) <= end) end = Math.Max(end, leftDiff.Hunks[l++].LeftEnd);
                else if (GetStart(rightDiff, r) <= end) end = Math.Max(end, rightDiff.Hunks[r++].LeftEnd);
                else break;
            }

            var range = LineRange.FromTo(start, end);
            var leftPart = new Part(leftDiff, firstLeft, l, range);
            var rightPart = new Part(rightDiff, firstRight, r, range);
            if (rightPart.IsUnchanged || leftPart.IsUnchanged)
            {
                var (kind, choice, side) = rightPart.IsUnchanged
                    ? (MergeKind.Left, MergeChoice.Left, CompareSide.Left)
                    : (MergeKind.Right, MergeChoice.Right, CompareSide.Right);
                result.Add(Create(range, leftPart, rightPart, kind, choice, side));
                continue;
            }

            if (AreEqual(left, leftPart.Lines, right, rightPart.Lines, cancellationToken))
            {
                result.Add(Create(range, leftPart, rightPart, MergeKind.Both, MergeChoice.Left, CompareSide.Left));
            }
            else if (range.Count == 0 || IsEmpty(middle))
            {
                // Both sides added text at the same place, or there is no base at all. What they have in common is
                // not a conflict. With base lines this would be guesswork, because they belong to all of the lines.
                Split(result, range, leftPart.Lines, rightPart.Lines, Compare(left, leftPart.Lines, right, rightPart.Lines, cancellationToken));
            }
            else
            {
                result.Add(Create(range, leftPart, rightPart, MergeKind.Conflict, MergeChoice.None, CompareSide.Base));
            }
        }

        progress?.Report(1);
        return result.ToImmutable();

        static int GetStart(TextDiff diff, int hunk) => hunk < diff.Hunks.Length ? diff.Hunks[hunk].LeftStart : int.MaxValue;

        static bool IsEmpty(TextDocument document) => document.LineCount == 1 && document.GetLineLength(0) == 0;
    }

    private static TextDiff Compare(
        TextDocument left, LineRange leftLines, TextDocument right, LineRange rightLines, CancellationToken cancellationToken) =>
        TextComparer.Compare(
            left.Slice(leftLines.Start, leftLines.Count), right.Slice(rightLines.Start, rightLines.Count), Options, null, cancellationToken);

    private static bool AreEqual(
        TextDocument left, LineRange leftLines, TextDocument right, LineRange rightLines, CancellationToken cancellationToken)
    {
        if (leftLines.Count != rightLines.Count) return false;

        // The comparer is made for large files, and there can be a lot of conflicts.
        long length = 0;
        for (int i = 0; i < leftLines.Count; i++)
        {
            length += left.GetLineLength(leftLines.Start + i) + right.GetLineLength(rightLines.Start + i);
            if (length > MaxDirectBytes) return Compare(left, leftLines, right, rightLines, cancellationToken).Hunks.IsEmpty;
            if (left.GetLineText(leftLines.Start + i) != right.GetLineText(rightLines.Start + i)) return false;
        }

        return true;
    }

    private static MergeHunk Create(LineRange range, Part left, Part right, MergeKind kind, MergeChoice choice, CompareSide side) => new()
    {
        Base = range,
        Left = left.Lines,
        Right = right.Lines,
        Kind = kind,
        Choice = choice,
        ResultCount = side switch { CompareSide.Left => left.Lines.Count, CompareSide.Right => right.Lines.Count, _ => range.Count },
        ResultFollows = side,
        Runs = Arrange([.. left.GetSegments()], [.. right.GetSegments()], new LineNumbers(left.Lines.Start, right.Lines.Start, range.Start)),
    };

    /// <summary>Makes one hunk for each difference between two additions, and one for each stretch they have in common.</summary>
    private static void Split(
        ImmutableArray<MergeHunk>.Builder result, LineRange middle, LineRange left, LineRange right, TextDiff inner)
    {
        int nextLeft = 0, nextRight = 0;
        for (int i = 0; i < inner.Hunks.Length; i++)
        {
            var hunk = inner.Hunks[i];
            AddCommon(hunk.LeftStart - nextLeft, false);

            // The base has at most one line here, which is empty.
            bool isLast = hunk.LeftEnd == left.Count && hunk.RightEnd == right.Count;
            var moved = hunk with { LeftStart = left.Start + hunk.LeftStart, RightStart = right.Start + hunk.RightStart };
            var range = isLast ? middle : new LineRange(middle.Start, 0);
            var runs = RowMap.Arrange(moved, inner.Alignments[i]).Select(row => new MergeRun(
                new LineNumbers(row.Left, row.Right, range.Start),
                row.Kind switch { RowKind.LeftOnly => SideSet.Left, RowKind.RightOnly => SideSet.Right, _ => SideSet.Both },
                row.Lines));
            if (range.Count > 0) runs = runs.Append(new MergeRun(new LineNumbers(moved.LeftEnd, moved.RightEnd, range.Start), SideSet.Base, range.Count));
            result.Add(new MergeHunk
            {
                Base = range,
                Left = new LineRange(moved.LeftStart, moved.LeftCount),
                Right = new LineRange(moved.RightStart, moved.RightCount),
                Kind = MergeKind.Conflict,
                ResultCount = range.Count,
                ResultFollows = CompareSide.Base,
                Runs = [.. runs],
            });
            (nextLeft, nextRight) = (hunk.LeftEnd, hunk.RightEnd);
        }

        AddCommon(left.Count - nextLeft, true);

        void AddCommon(int count, bool isLast)
        {
            if (count == 0) return;
            var first = new LineNumbers(left.Start + nextLeft, right.Start + nextRight, middle.Start);
            var range = isLast ? middle : new LineRange(middle.Start, 0);
            var runs = ImmutableArray.Create(new MergeRun(first, SideSet.Both, count));
            if (range.Count > 0) runs = runs.Add(new MergeRun(first.Skip(SideSet.Both, count), SideSet.Base, range.Count));
            result.Add(new MergeHunk
            {
                Base = range,
                Left = new LineRange(first.Left, count),
                Right = new LineRange(first.Right, count),
                Kind = MergeKind.Both,
                Choice = MergeChoice.Left,
                ResultCount = count,
                ResultFollows = CompareSide.Left,
                Runs = runs,
            });
        }
    }

    /// <summary>Rows with lines of the base, of one version, or of both.</summary>
    private readonly record struct Segment(bool HasBase, bool HasSide, int Lines);

    /// <summary>What one version made of some lines of the base.</summary>
    private readonly struct Part
    {
        private readonly TextDiff _diff;
        private readonly int _first;
        private readonly int _end;
        private readonly LineRange _base;

        public Part(TextDiff diff, int first, int end, LineRange middle)
        {
            (_diff, _first, _end, _base) = (diff, first, end, middle);
            Lines = LineRange.FromTo(middle.Start + GetShift(first), middle.End + GetShift(end));
        }

        public LineRange Lines { get; }

        public bool IsUnchanged => _first == _end;

        public IEnumerable<Segment> GetSegments()
        {
            int line = _base.Start;
            for (int i = _first; i < _end; i++)
            {
                var hunk = _diff.Hunks[i];
                if (hunk.LeftStart > line) yield return new Segment(true, true, hunk.LeftStart - line);
                foreach (var row in RowMap.Arrange(hunk, _diff.Alignments[i]))
                {
                    yield return new Segment(row.Kind != RowKind.RightOnly, row.Kind != RowKind.LeftOnly, row.Lines);
                }

                line = hunk.LeftEnd;
            }

            if (_base.End > line) yield return new Segment(true, true, _base.End - line);
        }

        /// <summary>How far the version is ahead of the base after a number of hunks.</summary>
        private int GetShift(int hunks) => hunks == 0 ? 0 : _diff.Hunks[hunks - 1].RightEnd - _diff.Hunks[hunks - 1].LeftEnd;
    }

    /// <summary>Puts both versions next to the base, so that each line of the base has one row.</summary>
    private static ImmutableArray<MergeRun> Arrange(List<Segment> left, List<Segment> right, LineNumbers next)
    {
        var runs = ImmutableArray.CreateBuilder<MergeRun>();
        int l = 0, r = 0, leftDone = 0, rightDone = 0;
        while (l < left.Count || r < right.Count)
        {
            // Both lists have all lines of the base. Lines that were added in between have rows without a base.
            bool leftAdds = l < left.Count && !left[l].HasBase, rightAdds = r < right.Count && !right[r].HasBase;
            bool usesLeft = leftAdds || !rightAdds, usesRight = rightAdds || !leftAdds;
            int lines = int.MaxValue;
            var sides = leftAdds || rightAdds ? SideSet.None : SideSet.Base;
            if (usesLeft)
            {
                lines = left[l].Lines - leftDone;
                if (left[l].HasSide) sides |= SideSet.Left;
            }

            if (usesRight)
            {
                lines = Math.Min(lines, right[r].Lines - rightDone);
                if (right[r].HasSide) sides |= SideSet.Right;
            }

            runs.Add(new MergeRun(next, sides, lines));
            next = next.Skip(sides, lines);
            if (usesLeft && (leftDone += lines) == left[l].Lines) (l, leftDone) = (l + 1, 0);
            if (usesRight && (rightDone += lines) == right[r].Lines) (r, rightDone) = (r + 1, 0);
        }

        return runs.ToImmutable();
    }
}
