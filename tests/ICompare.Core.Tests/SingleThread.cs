using System.Collections.Concurrent;

namespace ICompare.Core.Tests;

/// <summary>
/// Runs something like a window does: what comes after an await goes on in the same thread, and never while something
/// else is running there. Sessions rely on that, because nothing in them is locked.
/// </summary>
internal sealed class SingleThread : SynchronizationContext, IDisposable
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];

    public static Task RunAsync(Func<Task> action) => Task.Factory.StartNew(() =>
    {
        using var context = new SingleThread();
        var old = Current;
        SetSynchronizationContext(context);
        try
        {
            var task = action();
            while (!task.IsCompleted)
            {
                if (context._queue.TryTake(out var next, TimeSpan.FromMilliseconds(20))) next.Callback(next.State);
            }

            task.GetAwaiter().GetResult();
        }
        finally
        {
            SetSynchronizationContext(old);
        }
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

    public void Dispose() => _queue.Dispose();
}
