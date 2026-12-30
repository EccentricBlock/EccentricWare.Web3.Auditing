using Microsoft.EntityFrameworkCore;

namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>
/// Calls released at once, again and again, so that two of them reach an admission counter together: a check followed by a separate
/// increment then admits both. It is for the EF Core writer and reader with one running and no waiting place. An admitted call is
/// held by the factory, which then fails it, so no database is used and no caller's thread is blocked.
/// </summary>
internal static class AdmissionBurst
{
    private const int Rounds = 2_000;

    /// <param name="under">
    /// Given the factory, returns the call under test: it makes one read or write and says whether it was refused as saturated.
    /// </param>
    public static void AssertOneCallOfEveryBurstIsAdmitted(Func<IDbContextFactory<AuditTestContext>, Func<Task<bool>>> under)
    {
        HeldFactory factory = new();
        Func<Task<bool>> call = under(factory);
        int callers = Math.Clamp(Environment.ProcessorCount, 2, 8);
        Task<bool>[] calls = new Task<bool>[callers];
        int ready = 0;
        int released = 0;
        int called = 0;
        bool stop = false;

        void Caller(int index)
        {
            for (int round = 1; round <= Rounds; round++)
            {
                SpinWait idle = default;
                while (Volatile.Read(ref released) < round)
                {
                    if (Volatile.Read(ref stop))
                    {
                        return;
                    }

                    idle.SpinOnce();
                }

                // The callers then meet: they spin without giving up the processor, so that the last to arrive finds the others
                // running and they all go on together. The occasional yield lets a machine with too few processors go on.
                Interlocked.Increment(ref ready);
                for (int spins = 1; Volatile.Read(ref ready) < callers; spins++)
                {
                    if (Volatile.Read(ref stop))
                    {
                        return;
                    }

                    if (spins % 10_000 == 0)
                    {
                        Thread.Yield();
                    }
                }

                calls[index] = call();
                Interlocked.Increment(ref called);
            }
        }

        Thread[] threads = [.. Enumerable.Range(0, callers).Select(i => new Thread(() => Caller(i)) { IsBackground = true })];
        Array.ForEach(threads, t => t.Start());
        try
        {
            for (int round = 1; round <= Rounds; round++)
            {
                called = 0;
                ready = 0;
                Volatile.Write(ref released, round);
                Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref called) == callers, TimeSpan.FromSeconds(30)), $"round {round}: a caller did not return");

                // A refused call has ended; an admitted one is held by the factory or waits for the one that is.
                Assert.AreEqual(1, calls.Count(c => !c.IsCompleted), $"round {round}: more calls were admitted than the limit allows");

                factory.Release();
                Assert.IsTrue(Task.WaitAll(calls, TimeSpan.FromSeconds(30)), $"round {round}: the admitted call did not end");
                Assert.AreEqual(callers - 1, calls.Count(c => c.Result), $"round {round}: every other call is refused as saturated");
            }
        }
        finally
        {
            Volatile.Write(ref stop, true);
            factory.Release();
            Array.ForEach(threads, t => t.Join(TimeSpan.FromSeconds(30)));
        }
    }

    private sealed class HeldFactory : IDbContextFactory<AuditTestContext>
    {
        private TaskCompletionSource _gate = NewGate();

        /// <summary>Fails every creation that is held, and holds the later ones anew.</summary>
        public void Release() => Interlocked.Exchange(ref _gate, NewGate()).TrySetResult();

        public AuditTestContext CreateDbContext() => throw new NotSupportedException("The writer and the reader create contexts asynchronously.");

        public async Task<AuditTestContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            await Volatile.Read(ref _gate).Task.ConfigureAwait(false);
            throw new TimeoutException("No context: the test needs none.");
        }

        private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
