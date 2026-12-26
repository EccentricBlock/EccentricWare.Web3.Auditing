namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

internal static class ValueTaskResults
{
    /// <summary>
    /// The result for a caller that cannot await. A completed value is read directly, which allocates nothing; one still running
    /// is turned into its task and waited for, because reading it directly is not allowed.
    /// </summary>
    public static T ResultBlocking<T>(this ValueTask<T> pending) => pending.IsCompleted ? pending.Result : pending.AsTask().GetAwaiter().GetResult();
}
