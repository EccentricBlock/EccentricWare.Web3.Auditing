namespace EccentricWare.Web3.Auditing.Benchmarks;

internal static class ValueTaskResults
{
    // A completed value is read directly, so a benchmark of a synchronous writer measures no task. One still running is turned into
    // its task and waited for, because reading it directly is not allowed.
    public static T ResultBlocking<T>(this ValueTask<T> pending) => pending.IsCompleted ? pending.Result : pending.AsTask().GetAwaiter().GetResult();
}
