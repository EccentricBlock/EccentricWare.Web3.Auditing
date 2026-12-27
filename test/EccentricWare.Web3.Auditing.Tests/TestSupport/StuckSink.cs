using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>
/// Makes a <see cref="CapturingLogger"/> block in <c>Log</c>, after it keeps the entry, until the test releases it: a sink that is
/// stuck. Release it in a <c>finally</c>, and await the call that is stuck in it.
/// </summary>
internal sealed class StuckSink : IDisposable
{
    private readonly ManualResetEventSlim _release = new();
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public StuckSink(CapturingLogger log) => log.OnLog = () =>
    {
        _entered.TrySetResult();
        _release.Wait(TimeSpan.FromSeconds(60));
    };

    /// <summary>Completes when a call is inside <c>Log</c>.</summary>
    public Task Entered => _entered.Task;

    public void Release() => _release.Set();

    public void Dispose()
    {
        _release.Set();
        _release.Dispose();
    }
}

/// <summary>Counts the connections EF Core and the reader hold open.</summary>
internal sealed class OpenConnections : DbConnectionInterceptor
{
    private int _open;

    public int Open => Volatile.Read(ref _open);

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) => Interlocked.Increment(ref _open);

    public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _open);
        return Task.CompletedTask;
    }

    public override void ConnectionClosed(DbConnection connection, ConnectionEndEventData eventData) => Interlocked.Decrement(ref _open);

    public override Task ConnectionClosedAsync(DbConnection connection, ConnectionEndEventData eventData)
    {
        Interlocked.Decrement(ref _open);
        return Task.CompletedTask;
    }
}
