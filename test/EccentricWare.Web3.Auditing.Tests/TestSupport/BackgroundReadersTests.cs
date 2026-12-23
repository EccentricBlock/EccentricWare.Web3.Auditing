namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>
/// Regression tests for the concurrency tests' thread hygiene: a failing producer must not leave the readers spinning, because
/// a leaked reader burns CPU in every later test of the run.
/// </summary>
[TestClass]
public sealed class BackgroundReadersTests
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(10);

    [TestMethod]
    [Timeout(30_000)]
    public async Task TheReaders_AreStoppedAndAwaited_WhenTheBodyThrows()
    {
        using CountdownEvent started = new(2);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => BackgroundReaders.WhileRunningAsync(
            2,
            token =>
            {
                started.Signal();
                SpinUntil(token);
            },
            async () =>
            {
                Assert.IsTrue(started.Wait(StartTimeout), "the readers never started");
                await Task.Yield();
                throw new InvalidOperationException("a producer failed");
            }));

        Assert.AreEqual(0, BackgroundReaders.Running, "the readers were left spinning after the body threw");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task TheReaders_AreStoppedAndAwaited_AfterANormalBody()
    {
        using CountdownEvent started = new(2);

        await BackgroundReaders.WhileRunningAsync(
            2,
            token =>
            {
                started.Signal();
                SpinUntil(token);
            },
            () =>
            {
                Assert.IsTrue(started.Wait(StartTimeout), "the readers never started");
                return Task.CompletedTask;
            });

        Assert.AreEqual(0, BackgroundReaders.Running, "the readers were still running after a normal body");
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task AReaderFailure_DoesNotMask_TheBodyFailure_ButIsReported_WhenTheBodySucceeds()
    {
        using CountdownEvent started = new(1);

        // The body fails, and a reader also fails when told to stop: the body's failure is the one reported.
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => BackgroundReaders.WhileRunningAsync(
            1,
            token =>
            {
                started.Signal();
                SpinUntil(token);
                throw new ArgumentException("the reader failed while stopping");
            },
            async () =>
            {
                Assert.IsTrue(started.Wait(StartTimeout), "the reader never started");
                await Task.Yield();
                throw new InvalidOperationException("the body failed");
            }));
        Assert.AreEqual(0, BackgroundReaders.Running);

        // The body succeeds and a reader fails: nothing hides the reader's failure.
        using CountdownEvent startedAgain = new(1);
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => BackgroundReaders.WhileRunningAsync(
            1,
            token =>
            {
                startedAgain.Signal();
                SpinUntil(token);
                throw new ArgumentException("the reader failed while stopping");
            },
            () =>
            {
                Assert.IsTrue(startedAgain.Wait(StartTimeout), "the reader never started");
                return Task.CompletedTask;
            }));
        Assert.AreEqual(0, BackgroundReaders.Running);
    }

    private static void SpinUntil(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            Thread.SpinWait(50);
        }
    }
}
