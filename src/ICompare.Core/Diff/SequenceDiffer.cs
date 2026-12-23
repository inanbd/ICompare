using System.Buffers;
using System.Numerics;

namespace ICompare.Core.Diff;

/// <summary>
/// Diffs two long sequences of line hashes. Lines that occur exactly once on each side act as anchors
/// ("patience diff"), which splits big inputs into small gaps in near-linear time and keeps moved blocks
/// readable. Gaps without anchors are handled by <see cref="MyersDiff"/>.
/// </summary>
internal sealed class SequenceDiffer
{
    private const int MaxDepth = 32;
    private const int SamplingThreshold = 1 << 20;

    private readonly ulong[] _left;
    private readonly ulong[] _right;
    private readonly bool[] _leftChanged;
    private readonly bool[] _rightChanged;
    private readonly CancellationToken _cancellationToken;
    private readonly int _samplingThreshold;
    private readonly long _budget;
    private readonly Stack<Gap> _work = new();

    private readonly record struct Gap(int LeftStart, int LeftEnd, int RightStart, int RightEnd, int Depth);

    private SequenceDiffer(ulong[] left, ulong[] right, int samplingThreshold, long budget, CancellationToken cancellationToken)
    {
        _left = left;
        _right = right;
        _leftChanged = new bool[left.Length];
        _rightChanged = new bool[right.Length];
        _samplingThreshold = samplingThreshold;
        _budget = budget;
        _cancellationToken = cancellationToken;
    }

    /// <param name="budget">Limits the search for the shortest result where nothing on both sides is unique.</param>
    public static List<DiffHunk> Diff(
        ulong[] left, ulong[] right, CancellationToken cancellationToken = default, int samplingThreshold = SamplingThreshold,
        long budget = MyersDiff.DefaultBudget)
    {
        var differ = new SequenceDiffer(left, right, samplingThreshold, budget, cancellationToken);
        differ._work.Push(new Gap(0, left.Length, 0, right.Length, 0));
        while (differ._work.TryPop(out var gap)) differ.Process(gap);
        return differ.CollectHunks();
    }

    private void Process(Gap gap)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        var (leftStart, leftEnd, rightStart, rightEnd, depth) = gap;

        int prefix = _left.AsSpan(leftStart..leftEnd).CommonPrefixLength(_right.AsSpan(rightStart..rightEnd));
        leftStart += prefix;
        rightStart += prefix;
        while (leftStart < leftEnd && rightStart < rightEnd && _left[leftEnd - 1] == _right[rightEnd - 1])
        {
            leftEnd--;
            rightEnd--;
        }

        if (leftStart == leftEnd || rightStart == rightEnd || (leftEnd - leftStart == 1 && rightEnd - rightStart == 1))
        {
            _leftChanged.AsSpan(leftStart..leftEnd).Fill(true);
            _rightChanged.AsSpan(rightStart..rightEnd).Fill(true);
            return;
        }

        // The table is built on the shorter side, so "small" and "large" may be either file.
        bool leftIsSmall = leftEnd - leftStart <= rightEnd - rightStart;
        var small = leftIsSmall ? new Side(_left, leftStart, leftEnd, _leftChanged) : new Side(_right, rightStart, rightEnd, _rightChanged);
        var large = leftIsSmall ? new Side(_right, rightStart, rightEnd, _rightChanged) : new Side(_left, leftStart, leftEnd, _leftChanged);

        if (depth < MaxDepth && small.Length > _samplingThreshold)
        {
            // Looking at 1 in 16 hash values saves most of the memory. Both sides sample the same values,
            // so a sampled line that looks unique really is unique.
            using var sample = new OccurrenceTable(small, large, sampleMask: 15);
            if (SplitAtAnchors(sample, small, large, leftIsSmall, depth)) return;
        }

        using var table = new OccurrenceTable(small, large, sampleMask: 0);
        if (depth < MaxDepth && SplitAtAnchors(table, small, large, leftIsSmall, depth)) return;
        DiffWithoutAnchors(table, small, large);
    }

    private bool SplitAtAnchors(OccurrenceTable table, Side small, Side large, bool leftIsSmall, int depth)
    {
        var anchors = LongestIncreasing(table.FindUniquePairs(small));
        if (anchors.Count == 0) return false;

        int smallPosition = small.Start, largePosition = large.Start;
        foreach (var (smallAnchor, largeAnchor) in anchors)
        {
            Push(smallPosition, smallAnchor, largePosition, largeAnchor);
            smallPosition = smallAnchor + 1;
            largePosition = largeAnchor + 1;
        }

        Push(smallPosition, small.End, largePosition, large.End);
        return true;

        void Push(int smallStart, int smallEnd, int largeStart, int largeEnd)
        {
            if (smallStart == smallEnd && largeStart == largeEnd) return;
            _work.Push(leftIsSmall
                ? new Gap(smallStart, smallEnd, largeStart, largeEnd, depth + 1)
                : new Gap(largeStart, largeEnd, smallStart, smallEnd, depth + 1));
        }
    }

    private void DiffWithoutAnchors(OccurrenceTable table, Side small, Side large)
    {
        // A line that never occurs on the other side cannot be matched, so it is settled without searching.
        var smallKept = new List<int>();
        var largeKept = new List<int>();
        for (int i = small.Start; i < small.End; i++)
        {
            if (table.OccursInLarge(small.Values[i])) smallKept.Add(i);
            else small.Changed[i] = true;
        }

        for (int i = large.Start; i < large.End; i++)
        {
            if (table.OccursInSmall(large.Values[i])) largeKept.Add(i);
            else large.Changed[i] = true;
        }

        var (smallChanged, largeChanged) = MyersDiff.Diff(
            smallKept.Select(i => small.Values[i]).ToArray(), largeKept.Select(i => large.Values[i]).ToArray(), _cancellationToken, _budget);
        for (int i = 0; i < smallChanged.Length; i++) small.Changed[smallKept[i]] = smallChanged[i];
        for (int i = 0; i < largeChanged.Length; i++) large.Changed[largeKept[i]] = largeChanged[i];
    }

    private List<DiffHunk> CollectHunks()
    {
        // Unchanged lines pair up in order, so walking both flag arrays in step recovers the hunks.
        var hunks = new List<DiffHunk>();
        int left = 0, right = 0;
        while (true)
        {
            int leftSkip = _leftChanged.AsSpan(left).IndexOf(true);
            int rightSkip = _rightChanged.AsSpan(right).IndexOf(true);
            if (leftSkip < 0 && rightSkip < 0) return hunks;

            int equal = leftSkip < 0 ? rightSkip : rightSkip < 0 ? leftSkip : Math.Min(leftSkip, rightSkip);
            left += equal;
            right += equal;
            int leftCount = CountChanged(_leftChanged, left);
            int rightCount = CountChanged(_rightChanged, right);
            hunks.Add(new DiffHunk(left, leftCount, right, rightCount));
            left += leftCount;
            right += rightCount;
        }

        static int CountChanged(bool[] flags, int start)
        {
            int length = flags.AsSpan(start).IndexOf(false);
            return length < 0 ? flags.Length - start : length;
        }
    }

    /// <summary>Keeps the longest subsequence whose second components also ascend.</summary>
    internal static List<(int Small, int Large)> LongestIncreasing(List<(int Small, int Large)> pairs)
    {
        bool sorted = true;
        for (int i = 1; i < pairs.Count && sorted; i++) sorted = pairs[i - 1].Large < pairs[i].Large;
        if (sorted) return pairs;

        var tails = new int[pairs.Count]; // tails[l] = index of the smallest value ending a run of length l + 1.
        var previous = new int[pairs.Count];
        int length = 0;
        for (int i = 0; i < pairs.Count; i++)
        {
            int low = 0, high = length;
            while (low < high)
            {
                int middle = (low + high) >>> 1;
                if (pairs[tails[middle]].Large < pairs[i].Large) low = middle + 1;
                else high = middle;
            }

            previous[i] = low == 0 ? -1 : tails[low - 1];
            tails[low] = i;
            if (low == length) length++;
        }

        var result = new List<(int, int)>(length);
        for (int i = tails[length - 1]; i >= 0; i = previous[i]) result.Add(pairs[i]);
        result.Reverse();
        return result;
    }

    private readonly record struct Side(ulong[] Values, int Start, int End, bool[] Changed)
    {
        public int Length => End - Start;
    }

    /// <summary>Open-addressing table of the shorter side's values, with where each occurs on both sides.</summary>
    private sealed class OccurrenceTable : IDisposable
    {
        private const int Missing = -1;
        private const int Repeated = -2;

        private struct Slot
        {
            public ulong Value;
            public int Small; // Missing marks a free slot.
            public int Large;
        }

        private const int MaxPooledSlots = 1 << 16;

        private readonly Slot[] _slots;
        private readonly int _mask;
        private readonly ulong _sampleMask;

        public OccurrenceTable(Side small, Side large, ulong sampleMask)
        {
            _sampleMask = sampleMask;
            int expected = sampleMask == 0 ? small.Length : CountSampled(small);
            int capacity = checked((int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(4, expected + expected / 2 + 1)));
            _mask = capacity - 1;

            // Big tables are left to the garbage collector; the pool would keep them for the life of the process.
            _slots = capacity <= MaxPooledSlots ? ArrayPool<Slot>.Shared.Rent(capacity) : new Slot[capacity];
            _slots.AsSpan(0, capacity).Fill(new Slot { Small = Missing, Large = Missing });

            for (int i = small.Start; i < small.End; i++)
            {
                ulong value = small.Values[i];
                if (!IsSampled(value)) continue;
                ref var slot = ref Find(value);
                slot.Small = slot.Small == Missing ? i : Repeated;
                slot.Value = value;
            }

            for (int i = large.Start; i < large.End; i++)
            {
                ulong value = large.Values[i];
                if (!IsSampled(value)) continue;
                ref var slot = ref Find(value);
                if (slot.Small != Missing) slot.Large = slot.Large == Missing ? i : Repeated;
            }
        }

        public bool OccursInSmall(ulong value) => Find(value).Small != Missing;

        public bool OccursInLarge(ulong value) => Find(value).Large != Missing;

        public List<(int Small, int Large)> FindUniquePairs(Side small)
        {
            var pairs = new List<(int, int)>();
            for (int i = small.Start; i < small.End; i++)
            {
                if (!IsSampled(small.Values[i])) continue;
                ref var slot = ref Find(small.Values[i]);
                if (slot.Small == i && slot.Large >= 0) pairs.Add((i, slot.Large));
            }

            return pairs;
        }

        public void Dispose()
        {
            if (_mask < MaxPooledSlots) ArrayPool<Slot>.Shared.Return(_slots);
        }

        private bool IsSampled(ulong value) => (value & _sampleMask) == 0;

        private int CountSampled(Side side)
        {
            int count = 0;
            foreach (ulong value in side.Values.AsSpan(side.Start, side.Length))
            {
                if (IsSampled(value)) count++;
            }

            return count;
        }

        private ref Slot Find(ulong value)
        {
            int index = (int)((value * 0x9E3779B97F4A7C15UL) >> 32) & _mask;
            while (_slots[index].Small != Missing && _slots[index].Value != value) index = (index + 1) & _mask;
            return ref _slots[index];
        }
    }
}
