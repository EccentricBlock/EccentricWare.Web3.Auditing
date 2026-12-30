using System.Diagnostics;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// Admission, waiting, cancellation while waiting, and concurrent writers on one SQLite file. A write is held open inside its INSERT
/// by a gate; the gate is always released and every task awaited in a <c>finally</c>, however the test ends.
/// </summary>
[TestClass]
public sealed class EfAuditWriterConcurrencyTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(20);

    // Holds every INSERT inside the interceptor until Release is called, and counts how many are inside at once.
    private sealed class Gate : IDisposable
    {
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _inside;
        private int _maxInside;

        public SemaphoreSlim Entered { get; } = new(0);

        public int MaxInside => Volatile.Read(ref _maxInside);

        public CommandScript Script { get; }

        public Gate() => Script = new CommandScript { OnExecuting = Hold };

        public void Release() => _open.TrySetResult();

        public void Dispose() => Release();

        private async Task Hold(string text, CancellationToken token)
        {
            if (!text.StartsWith("INSERT", StringComparison.Ordinal))
            {
                return;
            }

            int now = Interlocked.Increment(ref _inside);
            int seen;
            while (now > (seen = Volatile.Read(ref _maxInside)) && Interlocked.CompareExchange(ref _maxInside, now, seen) != seen)
            {
            }

            Entered.Release();
            try
            {
                await _open.Task.WaitAsync(WaitLimit, token);
            }
            finally
            {
                Interlocked.Decrement(ref _inside);
            }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.IsLessThan(WaitLimit.TotalMilliseconds, clock.ElapsedMilliseconds, $"timed out waiting for {what}");
            await Task.Delay(1);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task BeyondTheAdmissionLimit_AWriteIsFailedAsSaturated_BeforeTheDatabaseIsTouched()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        using Gate gate = new();
        TestContextFactory factory = file.NewFactory(b => b.AddInterceptors(gate.Script));
        EfAuditWriter<AuditTestContext> writer = EfAuditWriterReceiptTests.NewWriter(factory, new EfAuditWriterOptions { MaxConcurrentWrites = 1, MaxWaitingWrites = 1 });
        List<Task<AuditReceipt>> admitted = [];
        try
        {
            admitted.Add(writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None).AsTask()); // running, held inside its INSERT
            Assert.IsTrue(await gate.Entered.WaitAsync(WaitLimit), "the first write never reached its INSERT");
            admitted.Add(writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None).AsTask()); // the one waiting write
            await WaitUntilAsync(() => writer.InFlightWrites == 2, "the second write to be admitted");
            int createdBefore = factory.Creates;
            Web3AuditEvent refused = TestEvents.Numbered(3);

            AuditReceipt saturated = await writer.WriteAsync(refused, CancellationToken.None);

            Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Saturated), (saturated.Status, saturated.Reason));
            Assert.IsTrue(saturated.IsBoundTo(writer.WriterId, refused));
            Assert.AreEqual(createdBefore, factory.Creates, "a saturated write never reaches the factory");
            Assert.AreEqual(1, createdBefore, "the waiting write has not created a context either");
            Assert.AreEqual(2, writer.InFlightWrites, "a refused write is not counted");
        }
        finally
        {
            gate.Release();
            await Task.WhenAll(admitted);
        }

        Assert.IsTrue(admitted.All(t => t.Result.Status == AuditReceiptStatus.Committed));
        Assert.AreEqual(2, file.RowCount(), "the refused event was never stored");
        Assert.AreEqual(0, writer.InFlightWrites);
        Assert.AreEqual(1, gate.MaxInside, "one write at a time");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task WithNoWaitingWritesAllowed_ASecondConcurrentWriteIsSaturatedAtOnce()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        using Gate gate = new();
        EfAuditWriter<AuditTestContext> writer = EfAuditWriterReceiptTests.NewWriter(file.NewFactory(b => b.AddInterceptors(gate.Script)), new EfAuditWriterOptions { MaxWaitingWrites = 0 });
        Task<AuditReceipt>? first = null;
        try
        {
            first = writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None).AsTask();
            Assert.IsTrue(await gate.Entered.WaitAsync(WaitLimit));

            AuditReceipt second = await writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);

            Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Saturated), (second.Status, second.Reason));
        }
        finally
        {
            gate.Release();
            if (first is not null)
            {
                await first;
            }
        }

        Assert.AreEqual(1, file.RowCount());
    }

    // The test below starts its callers one after another, so none races another; these arrive together.
    [TestMethod]
    [Timeout(60_000)]
    public void WritesThatArriveTogether_AreNeverAdmittedBeyondTheLimit()
    {
        Web3AuditEvent entry = TestEvents.Numbered(1);
        AdmissionBurst.AssertOneCallOfEveryBurstIsAdmitted(factory =>
        {
            EfAuditWriter<AuditTestContext> writer = new(factory, new EfAuditWriterOptions { MaxConcurrentWrites = 1, MaxWaitingWrites = 0 });
            return async () => (await writer.WriteAsync(entry, CancellationToken.None)).Reason == AuditReceiptReason.Saturated;
        });
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ManyConcurrentWrites_AdmitExactlyTheLimit_AndTheRestAreSaturated()
    {
        const int Waiting = 3;
        const int Callers = 12;
        using SqliteFile file = new SqliteFile().CreateSchema();
        using Gate gate = new();
        EfAuditWriter<AuditTestContext> writer = EfAuditWriterReceiptTests.NewWriter(file.NewFactory(b => b.AddInterceptors(gate.Script)), new EfAuditWriterOptions { MaxWaitingWrites = Waiting });
        List<Task<AuditReceipt>> all = [];
        try
        {
            all.Add(writer.WriteAsync(TestEvents.Numbered(0), CancellationToken.None).AsTask());
            Assert.IsTrue(await gate.Entered.WaitAsync(WaitLimit));
            for (int i = 1; i < Callers; i++)
            {
                all.Add(writer.WriteAsync(TestEvents.Numbered(i), CancellationToken.None).AsTask());
            }

            await WaitUntilAsync(() => all.Count(t => t.IsCompleted) == Callers - 1 - Waiting, "the surplus writes to be refused");
            Assert.AreEqual(1 + Waiting, writer.InFlightWrites);
        }
        finally
        {
            gate.Release();
            await Task.WhenAll(all);
        }

        AuditReceipt[] receipts = [.. all.Select(t => t.Result)];
        Assert.AreEqual(1 + Waiting, receipts.Count(r => r.Status == AuditReceiptStatus.Committed));
        Assert.AreEqual(Callers - 1 - Waiting, receipts.Count(r => r.Reason == AuditReceiptReason.Saturated));
        Assert.AreEqual(1 + Waiting, file.RowCount(), "exactly the admitted writes were stored");
        Assert.AreEqual(0, writer.InFlightWrites);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task MaxConcurrentWrites_IsHonoured_AndReached()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        using Gate gate = new();
        EfAuditWriter<AuditTestContext> writer = EfAuditWriterReceiptTests.NewWriter(file.NewFactory(b => b.AddInterceptors(gate.Script)), new EfAuditWriterOptions { MaxConcurrentWrites = 2 });
        List<Task<AuditReceipt>> all = [];
        try
        {
            foreach (Web3AuditEvent entry in Enumerable.Range(0, 3).Select(i => TestEvents.Numbered(i)))
            {
                all.Add(Task.Run(() => writer.WriteAsync(entry, CancellationToken.None).AsTask()));
            }

            await WaitUntilAsync(() => gate.Script.Inserts == 2 && writer.InFlightWrites == 3, "two writes inside and the third waiting");
            await Task.Delay(100);
            Assert.AreEqual(2, gate.Script.Inserts, "the third write waits for a slot");
        }
        finally
        {
            gate.Release();
            await Task.WhenAll(all);
        }

        Assert.AreEqual(2, gate.MaxInside);
        Assert.IsTrue(all.All(t => t.Result.Status == AuditReceiptStatus.Committed));
        Assert.AreEqual(3, file.RowCount());
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ACancellationWhileWaitingForASlot_IsFailedAsCancelled_WithoutCreatingAContext_AndTheRunningWriteIsUnaffected()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        using Gate gate = new();
        TestContextFactory factory = file.NewFactory(b => b.AddInterceptors(gate.Script));
        EfAuditWriter<AuditTestContext> writer = EfAuditWriterReceiptTests.NewWriter(factory);
        using CancellationTokenSource cts = new();
        Task<AuditReceipt>? running = null;
        Task<AuditReceipt>? waiting = null;
        try
        {
            running = writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None).AsTask();
            Assert.IsTrue(await gate.Entered.WaitAsync(WaitLimit));
            waiting = writer.WriteAsync(TestEvents.Numbered(2), cts.Token).AsTask();
            await WaitUntilAsync(() => writer.InFlightWrites == 2, "the second write to be admitted");

            await cts.CancelAsync();
            AuditReceipt cancelled = await waiting;

            Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled), (cancelled.Status, cancelled.Reason));
            Assert.AreEqual(1, factory.Creates, "the cancelled waiter never created a context");
            Assert.AreEqual(1, writer.InFlightWrites, "its admission slot was returned");
        }
        finally
        {
            gate.Release();
            if (running is not null)
            {
                await running;
            }
        }

        Assert.AreEqual(AuditReceiptStatus.Committed, running.Result.Status);
        Assert.AreEqual(1, file.RowCount());
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ManyDistinctEventsWrittenConcurrentlyThroughOneWriter_AreEachStoredExactlyOnce()
    {
        const int Count = 60;
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = EfAuditWriterReceiptTests.NewWriter(file.NewFactory(), new EfAuditWriterOptions { MaxWaitingWrites = Count });
        Web3AuditEvent[] events = [.. Enumerable.Range(0, Count).Select(i => TestEvents.Numbered(i))];

        AuditReceipt[] receipts = await Task.WhenAll(events.Select(e => Task.Run(() => writer.WriteAsync(e, CancellationToken.None).AsTask())));

        for (int i = 0; i < Count; i++)
        {
            Assert.IsTrue(receipts[i].IsCommittedFor(writer.WriterId, events[i]), $"event {i}: {receipts[i].Status}/{receipts[i].Reason}");
            Assert.AreEqual(AuditReceiptReason.Retained, receipts[i].Reason);
            Assert.AreEqual(ReferenceEncoder.Encode(events[i]), Assert.ContainsSingle(file.Records(events[i].Scope, events[i].EventId)));
        }

        Assert.AreEqual(Count, file.RowCount());
        Assert.AreEqual(0, writer.InFlightWrites);
    }

    [TestMethod]
    [Timeout(120_000)]
    [DataRow("journal_mode=DELETE")]
    [DataRow("journal_mode=WAL")]
    public async Task SeveralWritersOnOneSqliteFile_StoreEveryDistinctEventExactlyOnce_WithConsistentReceipts(string journal)
    {
        const int Writers = 4;
        const int PerWriter = 25;
        using SqliteFile file = new SqliteFile().CreateSchema();
        file.Execute("PRAGMA " + journal);
        EfAuditWriter<AuditTestContext>[] writers = [.. Enumerable.Range(0, Writers).Select(_ => EfAuditWriterReceiptTests.NewWriter(file.NewFactory(b => b.AddInterceptors(new PragmaInterceptor("synchronous=EXTRA"))), new EfAuditWriterOptions { CommandTimeout = TimeSpan.FromSeconds(30), MaxWaitingWrites = PerWriter }))];
        Web3AuditEvent[][] events = [.. Enumerable.Range(0, Writers).Select(w => Enumerable.Range(0, PerWriter).Select(i => TestEvents.Numbered((w * 1000) + i)).ToArray())];
        Stopwatch clock = Stopwatch.StartNew();

        AuditReceipt[][] receipts = await Task.WhenAll(Enumerable.Range(0, Writers).Select(w => Task.WhenAll(events[w].Select(e => Task.Run(() => writers[w].WriteAsync(e, CancellationToken.None).AsTask())))));

        Assert.IsLessThan(90_000, clock.ElapsedMilliseconds, "waiting for the file lock is bounded");
        for (int w = 0; w < Writers; w++)
        {
            for (int i = 0; i < PerWriter; i++)
            {
                AuditReceipt receipt = receipts[w][i];
                Assert.IsTrue(receipt.IsCommittedFor(writers[w].WriterId, events[w][i]), $"writer {w}, event {i}: {receipt.Status}/{receipt.Reason}");
                Assert.HasCount(1, file.Records(events[w][i].Scope, events[w][i].EventId), "stored exactly once");
            }
        }

        Assert.AreEqual(Writers * PerWriter, file.RowCount());
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task TheSameEventWrittenByTwoWritersAtOnce_IsStoredOnce_AndBothAreCommitted_OneAsRetainedOneAsDuplicateRetry()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> a = EfAuditWriterReceiptTests.NewWriter(file.NewFactory(), new EfAuditWriterOptions { CommandTimeout = TimeSpan.FromSeconds(30) });
        EfAuditWriter<AuditTestContext> b = EfAuditWriterReceiptTests.NewWriter(file.NewFactory(), new EfAuditWriterOptions { CommandTimeout = TimeSpan.FromSeconds(30) });

        for (int round = 0; round < 20; round++)
        {
            Web3AuditEvent entry = TestEvents.Numbered(round);
            using Barrier start = new(2);
            Task<AuditReceipt> first = Task.Run(() =>
            {
                start.SignalAndWait();
                return a.WriteAsync(entry, CancellationToken.None).AsTask();
            });
            Task<AuditReceipt> second = Task.Run(() =>
            {
                start.SignalAndWait();
                return b.WriteAsync(entry, CancellationToken.None).AsTask();
            });

            AuditReceipt[] receipts = await Task.WhenAll(first, second);

            Assert.IsTrue(receipts.All(r => r.Status == AuditReceiptStatus.Committed), $"round {round}: {string.Join(", ", receipts.Select(r => r.Status + "/" + r.Reason))}");
            CollectionAssert.AreEquivalent(
                new[] { AuditReceiptReason.Retained, AuditReceiptReason.DuplicateRetry },
                receipts.Select(r => r.Reason).ToArray(),
                $"round {round}");
            Assert.HasCount(1, file.Records(entry.Scope, entry.EventId));
        }

        Assert.AreEqual(20, file.RowCount());
    }
}
