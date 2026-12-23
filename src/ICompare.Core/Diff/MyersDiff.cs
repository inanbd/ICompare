namespace ICompare.Core.Diff;

/// <summary>
/// Myers' O(ND) difference algorithm in linear space. The result is a shortest edit script unless the
/// inputs are both large and very different; then the search is cut off and a good split is used instead.
/// </summary>
internal sealed class MyersDiff
{
    public const long DefaultBudget = 1L << 30;
    private const int MinimumCost = 256;
    private const int Dead = int.MinValue / 2;

    private readonly ulong[] _left;
    private readonly ulong[] _right;
    private readonly bool[] _leftChanged;
    private readonly bool[] _rightChanged;
    private readonly int _maxCost;
    private readonly int[] _forward;
    private readonly int[] _backward;
    private readonly int _origin;

    private MyersDiff(ulong[] left, ulong[] right, long budget)
    {
        _left = left;
        _right = right;
        _leftChanged = new bool[left.Length];
        _rightChanged = new bool[right.Length];

        long total = Math.Max(1, (long)left.Length + right.Length);
        _maxCost = (int)Math.Min(Math.Max(MinimumCost, budget / total), (total + 1) / 2);
        _origin = _maxCost + 1;
        _forward = new int[2 * _maxCost + 3];
        _backward = new int[2 * _maxCost + 3];
    }

    /// <summary>Returns, for each side, which elements have no counterpart.</summary>
    public static (bool[] Left, bool[] Right) Diff(
        ulong[] left, ulong[] right, CancellationToken cancellationToken, long budget = DefaultBudget)
    {
        var diff = new MyersDiff(left, right, budget);
        diff.Run(cancellationToken);
        return (diff._leftChanged, diff._rightChanged);
    }

    private void Run(CancellationToken cancellationToken)
    {
        var work = new Stack<(int LeftStart, int LeftEnd, int RightStart, int RightEnd)>();
        work.Push((0, _left.Length, 0, _right.Length));
        while (work.TryPop(out var range))
        {
            var (leftStart, leftEnd, rightStart, rightEnd) = range;
            while (leftStart < leftEnd && rightStart < rightEnd && _left[leftStart] == _right[rightStart])
            {
                leftStart++;
                rightStart++;
            }

            while (leftStart < leftEnd && rightStart < rightEnd && _left[leftEnd - 1] == _right[rightEnd - 1])
            {
                leftEnd--;
                rightEnd--;
            }

            if (leftStart < leftEnd && rightStart < rightEnd)
            {
                var (x, y) = FindSplit(leftStart, leftEnd - leftStart, rightStart, rightEnd - rightStart, cancellationToken);
                work.Push((leftStart + x, leftEnd, rightStart + y, rightEnd));
                work.Push((leftStart, leftStart + x, rightStart, rightStart + y));
            }
            else
            {
                _leftChanged.AsSpan(leftStart, leftEnd - leftStart).Fill(true);
                _rightChanged.AsSpan(rightStart, rightEnd - rightStart).Fill(true);
            }
        }
    }

    /// <summary>
    /// Searches from both corners at once and returns a point on a shortest path near its middle.
    /// Diagonal k holds the points with x - y = k; each array stores the furthest x reached on it.
    /// </summary>
    private (int X, int Y) FindSplit(int leftStart, int n, int rightStart, int m, CancellationToken cancellationToken)
    {
        int delta = n - m;
        bool odd = (delta & 1) != 0;

        for (int d = 0; ; d++)
        {
            if ((d & 63) == 0) cancellationToken.ThrowIfCancellationRequested();

            _forward[_origin - d - 1] = _forward[_origin + d + 1] = Dead;
            _backward[_origin - d - 1] = _backward[_origin + d + 1] = Dead;
            int lowest = -(d <= m ? d : m - ((d - m) & 1));
            int highest = d <= n ? d : n - ((d - n) & 1);

            int bestX = 0, bestY = 0;
            for (int k = lowest; k <= highest; k += 2)
            {
                int x = d == 0 ? 0 : Step(_forward, k, n, m);
                if (x >= 0)
                {
                    int y = x - k;
                    while (x < n && y < m && _left[leftStart + x] == _right[rightStart + y])
                    {
                        x++;
                        y++;
                    }

                    if (odd && Math.Abs(delta - k) < d && x + _backward[_origin + delta - k] >= n) return (x, y);
                    if (x + y > bestX + bestY) (bestX, bestY) = (x, y);
                }

                _forward[_origin + k] = x;
            }

            int bestBackX = 0, bestBackY = 0;
            for (int k = lowest; k <= highest; k += 2)
            {
                int x = d == 0 ? 0 : Step(_backward, k, n, m);
                if (x >= 0)
                {
                    int y = x - k;
                    while (x < n && y < m && _left[leftStart + n - 1 - x] == _right[rightStart + m - 1 - y])
                    {
                        x++;
                        y++;
                    }

                    if (!odd && Math.Abs(delta - k) <= d && x + _forward[_origin + delta - k] >= n) return (n - x, m - y);
                    if (x + y > bestBackX + bestBackY) (bestBackX, bestBackY) = (x, y);
                }

                _backward[_origin + k] = x;
            }

            if (d == _maxCost)
            {
                return bestX + bestY >= bestBackX + bestBackY ? (bestX, bestY) : (n - bestBackX, m - bestBackY);
            }
        }
    }

    private int Step(int[] reached, int k, int n, int m)
    {
        int right = reached[_origin + k - 1] + 1;
        int down = reached[_origin + k + 1];
        if (right > n) right = Dead;
        if (down - k > m) down = Dead;
        return Math.Max(right, down);
    }
}
