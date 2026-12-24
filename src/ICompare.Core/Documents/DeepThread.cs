namespace ICompare.Core.Documents;

/// <summary>
/// Threads for files that can be nested very deeply. If the stack of a thread is full, the whole program ends,
/// and nothing can be done about it then.
/// </summary>
internal static class DeepThread
{
    /// <summary>Only what is used of it takes up memory.</summary>
    private const int StackSize = 256 * 1024 * 1024;

    public static Task<T> Run<T>(Func<T> action)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                result.SetResult(action());
            }
            catch (Exception e)
            {
                result.SetException(e);
            }
        }, StackSize);
        thread.IsBackground = true;
        thread.Start();
        return result.Task;
    }
}
