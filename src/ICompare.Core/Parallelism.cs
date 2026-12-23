using System.Runtime.ExceptionServices;

namespace ICompare.Core;

/// <summary>Parallel loops that throw the original exception instead of an <see cref="AggregateException"/>.</summary>
internal static class Parallelism
{
    public static void For(long count, CancellationToken cancellationToken, Action<long, ParallelLoopState> body) =>
        Unwrap(() => Parallel.For(0, count, new ParallelOptions { CancellationToken = cancellationToken }, body));

    public static void ForEach<T, TLocal>(
        IEnumerable<T> items, CancellationToken cancellationToken, Func<TLocal> initialize, Action<T, TLocal> body, Action<TLocal> finish) =>
        Unwrap(() => Parallel.ForEach(
            items,
            new ParallelOptions { CancellationToken = cancellationToken },
            initialize,
            (item, _, local) =>
            {
                body(item, local);
                return local;
            },
            finish));

    private static void Unwrap(Action loop)
    {
        try
        {
            loop();
        }
        catch (AggregateException e)
        {
            ExceptionDispatchInfo.Throw(e.Flatten().InnerExceptions[0]);
        }
    }
}
