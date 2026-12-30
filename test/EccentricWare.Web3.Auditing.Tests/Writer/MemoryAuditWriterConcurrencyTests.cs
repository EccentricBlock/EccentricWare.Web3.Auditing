using System.Reflection;

namespace EccentricWare.Web3.Auditing.Tests.Writer;

[TestClass]
public sealed class MemoryAuditWriterConcurrencyTests
{
    private static readonly TimeSpan BarrierTimeout = TimeSpan.FromSeconds(20);
    private const int Producers = 8;
    private const int WritesPerProducer = 2_000;

    [TestMethod]
    [Timeout(60_000)]
    public async Task ConcurrentProducersAndReaders_NeverBreakTheBoundsOrTheCounterArithmetic()
    {
        int size = TestEvents.Numbered(0).GetCanonicalEncodedSize();
        const int maxEvents = 64;
        int maxTotal = size * 40; // bytes bind before the count does
        MemoryAuditWriter writer = TestEvents.Writer(maxEventBytes: size, maxEvents: maxEvents, maxTotalBytes: maxTotal);
        long violations = 0;
        using Barrier barrier = new(Producers + 3); // producers, two readers and this thread

        // The readers are stopped and awaited however the body ends, so a failing producer cannot leave them spinning.
        await BackgroundReaders.WhileRunningAsync(
            2,
            stop =>
            {
                // Forwarding the token releases a reader waiting at the barrier as soon as the body has failed.
                Assert.IsTrue(barrier.SignalAndWait(BarrierTimeout, stop), "a thread did not reach the barrier");
                while (!stop.IsCancellationRequested)
                {
                    MemoryAuditWriterStatistics s = writer.GetStatistics();
                    if (s.RetainedEvents > maxEvents
                        || s.RetainedEncodedBytes > maxTotal
                        || s.AppendedEvents - s.EvictedEvents != s.RetainedEvents
                        || s.AppendedEncodedBytes - s.EvictedEncodedBytes != s.RetainedEncodedBytes)
                    {
                        Interlocked.Increment(ref violations);
                    }

                    ImmutableArray<Web3AuditEvent> snapshot = writer.GetRetainedEvents();
                    long bytes = 0;
                    foreach (Web3AuditEvent e in snapshot)
                    {
                        bytes += e.GetCanonicalEncodedSize();
                    }

                    if (snapshot.Length > maxEvents || bytes > maxTotal)
                    {
                        Interlocked.Increment(ref violations);
                    }
                }
            },
            async () =>
            {
                Task[] producers = Enumerable.Range(0, Producers).Select(p => Task.Factory.StartNew(
                    () =>
                    {
                        Assert.IsTrue(barrier.SignalAndWait(BarrierTimeout), "a thread did not reach the barrier");
                        for (int i = 0; i < WritesPerProducer; i++)
                        {
                            // Unique IDs per producer, so every write is a new key.
                            Web3AuditEvent e = TestEvents.Numbered(p * WritesPerProducer + i);
                            AuditReceipt receipt = writer.WriteAsync(e, CancellationToken.None).ResultBlocking();
                            if (receipt.Status != AuditReceiptStatus.Accepted || receipt.Reason != AuditReceiptReason.Retained || !receipt.IsBoundTo(writer.WriterId, e))
                            {
                                Interlocked.Increment(ref violations);
                            }
                        }
                    },
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default)).ToArray();

                Assert.IsTrue(barrier.SignalAndWait(BarrierTimeout), "a thread did not reach the barrier");
                await Task.WhenAll(producers);
            });

        Assert.AreEqual(0, Interlocked.Read(ref violations));
        MemoryAuditWriterStatistics final = writer.GetStatistics();
        const long total = (long)Producers * WritesPerProducer;
        Assert.AreEqual(total, final.AppendedEvents);
        Assert.AreEqual(total * size, final.AppendedEncodedBytes);
        Assert.AreEqual(total - final.RetainedEvents, final.EvictedEvents);
        Assert.AreEqual(40, final.RetainedEvents);
        Assert.AreEqual(0, final.DuplicateRetries + final.RejectedConflicts + final.RejectedOversized + final.CancelledWrites);

        ImmutableArray<Web3AuditEvent> retained = writer.GetRetainedEvents();
        Assert.HasCount(retained.Length, retained.Select(e => e.EventId).Distinct().ToArray(), "no key is retained twice");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ConcurrentIdenticalRetries_RetainExactlyOneRecord()
    {
        MemoryAuditWriter writer = new();
        const int callers = 16;
        using Barrier barrier = new(callers);

        AuditReceipt[] receipts = await Task.WhenAll(Enumerable.Range(0, callers).Select(_ => Task.Factory.StartNew(
            () =>
            {
                Web3AuditEvent e = TestEvents.Decision("evt-same");
                Assert.IsTrue(barrier.SignalAndWait(BarrierTimeout), "a thread did not reach the barrier");
                return writer.WriteAsync(e, CancellationToken.None).ResultBlocking();
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default)));

        Assert.AreEqual(1, receipts.Count(r => r.Reason == AuditReceiptReason.Retained));
        Assert.AreEqual(callers - 1, receipts.Count(r => r.Reason == AuditReceiptReason.DuplicateRetry));
        Assert.IsTrue(receipts.All(r => r.Status == AuditReceiptStatus.Accepted));
        MemoryAuditWriterStatistics s = writer.GetStatistics();
        Assert.AreEqual(1, s.RetainedEvents);
        Assert.AreEqual(callers - 1, s.DuplicateRetries);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ConcurrentConflictingContent_AcceptsOneWinner_AndRejectsTheRest()
    {
        MemoryAuditWriter writer = new();
        const int callers = 16;
        using Barrier barrier = new(callers);

        AuditReceipt[] receipts = await Task.WhenAll(Enumerable.Range(0, callers).Select(i => Task.Factory.StartNew(
            () =>
            {
                // Same scoped event ID, a different finding code per caller.
                Web3AuditEvent e = (EventSpec.Decision() with { EventId = "evt-race", FindingCodes = [$"CODE{i}"] }).Build();
                Assert.IsTrue(barrier.SignalAndWait(BarrierTimeout), "a thread did not reach the barrier");
                return writer.WriteAsync(e, CancellationToken.None).ResultBlocking();
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default)));

        Assert.AreEqual(1, receipts.Count(r => r.Reason == AuditReceiptReason.Retained));
        Assert.AreEqual(callers - 1, receipts.Count(r => r.Reason == AuditReceiptReason.Conflict));
        Assert.AreEqual(1, writer.GetStatistics().RetainedEvents);
        Assert.AreEqual(callers - 1, writer.GetStatistics().RejectedConflicts);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ConcurrentMixedTraffic_ConservesEveryWrite()
    {
        // Every write ends in exactly one counted outcome, whatever the interleaving.
        int size = TestEvents.Numbered(0).GetCanonicalEncodedSize();
        MemoryAuditWriter writer = TestEvents.Writer(maxEventBytes: size, maxEvents: 16, maxTotalBytes: size * 16);
        const int callers = 8;
        const int perCaller = 1_500;
        using Barrier barrier = new(callers);

        await Task.WhenAll(Enumerable.Range(0, callers).Select(c => Task.Factory.StartNew(
            () =>
            {
                Random random = new(c);
                Assert.IsTrue(barrier.SignalAndWait(BarrierTimeout), "a thread did not reach the barrier");
                for (int i = 0; i < perCaller; i++)
                {
                    int key = random.Next(0, 40);
                    Web3AuditEvent e = random.Next(4) == 0
                        ? (EventSpec.Decision() with { EventId = $"evt-{key:D8}", Disposition = AuditDisposition.Deny }).Build() // may conflict
                        : TestEvents.Numbered(key);
                    CancellationToken token = random.Next(10) == 0 ? new CancellationToken(true) : CancellationToken.None;
                    AuditReceipt r = writer.WriteAsync(e, token).ResultBlocking();
                    Assert.AreNotEqual(AuditReceiptStatus.Committed, r.Status);
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default)));

        MemoryAuditWriterStatistics s = writer.GetStatistics();
        Assert.AreEqual(
            (long)callers * perCaller,
            s.AppendedEvents + s.DuplicateRetries + s.RejectedConflicts + s.RejectedOversized + s.CancelledWrites);
        Assert.IsLessThanOrEqualTo(16, s.RetainedEvents);
        Assert.IsLessThanOrEqualTo(size * 16L, s.RetainedEncodedBytes);
        Assert.AreEqual(s.AppendedEvents - s.EvictedEvents, s.RetainedEvents);
        Assert.AreEqual(s.AppendedEncodedBytes - s.EvictedEncodedBytes, s.RetainedEncodedBytes);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ACancelledWrite_IsCountedUnderTheLockTheStatisticsAreReadUnder()
    {
        // A lost update needs two increments to collide, which traffic shows only by chance. Holding the writer's own lock shows it
        // every time: a write that takes the lock waits, and one that counts outside it finishes.
        MemoryAuditWriter writer = new();
        Lock gate = (Lock)typeof(MemoryAuditWriter).GetField("_gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(writer)!;
        Web3AuditEvent entry = TestEvents.Numbered(1);
        Thread cancelled = new(() => writer.WriteAsync(entry, new CancellationToken(true)).ResultBlocking()) { IsBackground = true };

        lock (gate)
        {
            cancelled.Start();
            Assert.IsTrue(
                SpinWait.SpinUntil(() => !cancelled.IsAlive || (cancelled.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, BarrierTimeout),
                "the cancelled write neither waited nor finished");
            Assert.IsTrue(cancelled.IsAlive, "the cancelled write finished while another thread held the lock");
        }

        Assert.IsTrue(cancelled.Join(BarrierTimeout), "the cancelled write did not finish once the lock was free");
        Assert.AreEqual(1, writer.GetStatistics().CancelledWrites);
    }
}
