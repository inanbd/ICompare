using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace ICompare.Core.Folders;

/// <summary>
/// Runs work that mostly waits for a disk or a server, on threads of its own. It would use up the threads that the whole
/// program shares, and those become more only slowly. Work can add more work. What was added last comes first, so that
/// large trees do not fill the memory.
/// </summary>
internal sealed class WorkQueue(int threads, CancellationToken cancellationToken)
{
    private readonly BlockingCollection<Action> _open = new(new ConcurrentStack<Action>());
    private int _remaining = 1;

    /// <summary>Does something with every item, in no particular order.</summary>
    public static void ForEach<T>(IEnumerable<T> items, int threads, Action<T> action, CancellationToken cancellationToken)
    {
        using var enumerator = items.GetEnumerator();
        var queue = new WorkQueue(threads, cancellationToken);
        for (int i = 0; i < threads; i++) queue.Add(TakeItems);
        queue.Run();

        void TakeItems()
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                T item;
                lock (enumerator)
                {
                    if (!enumerator.MoveNext()) return;
                    item = enumerator.Current;
                }

                action(item);
            }
        }
    }

    public void Add(Action work)
    {
        Interlocked.Increment(ref _remaining);
        _open.Add(work, CancellationToken.None);
    }

    /// <summary>Returns when everything is done. The first error stops the rest.</summary>
    public void Run()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Done();
        var workers = Enumerable.Range(0, threads).Select(_ => Task.Factory.StartNew(Work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        try
        {
            Task.WaitAll(workers, CancellationToken.None);
        }
        catch (AggregateException e)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var errors = e.Flatten().InnerExceptions;
            ExceptionDispatchInfo.Throw(errors.FirstOrDefault(error => error is not OperationCanceledException) ?? errors[0]);
        }
        finally
        {
            _open.Dispose();
        }

        void Work()
        {
            try
            {
                foreach (var work in _open.GetConsumingEnumerable(stop.Token))
                {
                    stop.Token.ThrowIfCancellationRequested();
                    work();
                    Done();
                }
            }
            catch
            {
                stop.Cancel();
                throw;
            }
        }
    }

    private void Done()
    {
        if (Interlocked.Decrement(ref _remaining) == 0) _open.CompleteAdding();
    }
}
