namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>
/// Runs a body while some dedicated threads spin until told to stop, as the concurrency tests need. The readers are always
/// stopped and awaited, however the body ends, so a failing body cannot leave threads burning CPU for the rest of the run.
/// </summary>
internal static class BackgroundReaders
{
    private static int s_running;

    /// <summary>The number of reader threads currently inside a reader body. Tests do not run in parallel, so this is exact.</summary>
    internal static int Running => Volatile.Read(ref s_running);

    internal static async Task WhileRunningAsync(int readerCount, Action<CancellationToken> reader, Func<Task> body)
    {
        using CancellationTokenSource stop = new();
        Task[] readers = [.. Enumerable.Range(0, readerCount).Select(_ => Task.Factory.StartNew(
            () =>
            {
                Interlocked.Increment(ref s_running);
                try
                {
                    reader(stop.Token);
                }
                finally
                {
                    Interlocked.Decrement(ref s_running);
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default))];

        bool bodyFailed = true;
        try
        {
            await body();
            bodyFailed = false;
        }
        finally
        {
            // Always stop and await the readers. If the body failed, its exception is the one worth reporting, so a reader
            // that also fails while stopping must not replace it.
            await stop.CancelAsync();
            try
            {
                await Task.WhenAll(readers);
            }
            catch (Exception) when (bodyFailed)
            {
            }
        }
    }
}
