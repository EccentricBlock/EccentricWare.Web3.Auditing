using EccentricWare.Web3.Auditing.EntityFrameworkCore;

namespace EccentricWare.Web3.Auditing.Tests.Documentation;

/// <summary>
/// Pins the statements of the "Switching writers" and "Combining the JSONL and EF Core writers" sections of the documentation: the
/// order in which the three writers look at a write, and what is and is not carried from one writer to another. Each test runs the
/// same call against the real writers, with public members only except for the held-open write in the saturation test.
/// </summary>
[TestClass]
public sealed class WriterSwitchingTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(20);

    private static Web3AuditEvent Small() => EventSpec.Smallest().Build();

    // The same key as Small() with different, larger content: over a per-event limit of 128 bytes.
    private static Web3AuditEvent BigSameKey() => (EventSpec.Smallest() with { RequestReference = "req:0001-over-the-smallest-event" }).Build();

    private static async Task<(AuditReceipt Memory, AuditReceipt Jsonl, AuditReceipt Ef)> WriteToAllAsync(Web3AuditEvent first, Web3AuditEvent second)
    {
        // Each writer first stores 'first' (which fits), then receives 'second'. The per-event limit is the smallest allowed, 128.
        MemoryAuditWriter memory = new(new MemoryAuditWriterOptions { MaxEventBytes = 128 });
        using TempDirectory directory = new();
        using JsonlAuditWriter jsonl = new(new JsonlAuditWriterOptions { DirectoryPath = directory.Path, MaxEventBytes = 128 });
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> ef = new(file.NewFactory(), new EfAuditWriterOptions { MaxEventBytes = 128 });

        Assert.AreEqual(AuditReceiptReason.Retained, (await memory.WriteAsync(first, CancellationToken.None)).Reason, "memory stores the first event");
        Assert.AreEqual(AuditReceiptReason.Retained, (await jsonl.WriteAsync(first, CancellationToken.None)).Reason, "JSONL stores the first event");
        Assert.AreEqual(AuditReceiptReason.Retained, (await ef.WriteAsync(first, CancellationToken.None)).Reason, "EF stores the first event");

        return (await memory.WriteAsync(second, CancellationToken.None), await jsonl.WriteAsync(second, CancellationToken.None), await ef.WriteAsync(second, CancellationToken.None));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AnOversizedEventWhoseKeyWasWritten_IsAConflictInMemoryAndJsonl_ButTooLargeInEf()
    {
        Assert.AreEqual(128, Small().GetCanonicalEncodedSize(), "the first event is exactly at the limit");
        Assert.IsGreaterThan(128, BigSameKey().GetCanonicalEncodedSize(), "the second event is over it");

        (AuditReceipt memory, AuditReceipt jsonl, AuditReceipt ef) = await WriteToAllAsync(Small(), BigSameKey());

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Conflict), (memory.Status, memory.Reason), "memory looks up the key before the size");
        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Conflict), (jsonl.Status, jsonl.Reason), "JSONL looks up the key before the size");
        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.EventTooLarge), (ef.Status, ef.Reason), "EF checks the size before it reaches the database");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AnOversizedEventWithANewKey_IsTooLarge_InEveryWriter()
    {
        Web3AuditEvent other = (EventSpec.Smallest() with { EventId = "evt-other", RequestReference = "req:0001-over-the-smallest-event" }).Build();

        (AuditReceipt memory, AuditReceipt jsonl, AuditReceipt ef) = await WriteToAllAsync(Small(), other);

        foreach (AuditReceipt receipt in new[] { memory, jsonl, ef })
        {
            Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.EventTooLarge), (receipt.Status, receipt.Reason));
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task APreCancelledRetryOfAStoredEvent_IsCancelled_InEveryWriter_BeforeAnyKeyLookup()
    {
        Web3AuditEvent stored = Small();
        MemoryAuditWriter memory = new(new MemoryAuditWriterOptions());
        using TempDirectory directory = new();
        using JsonlAuditWriter jsonl = new(new JsonlAuditWriterOptions { DirectoryPath = directory.Path });
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> ef = new(file.NewFactory(), new EfAuditWriterOptions());
        foreach (IAuditWriter writer in new IAuditWriter[] { memory, jsonl, ef })
        {
            await writer.WriteAsync(stored, CancellationToken.None);

            AuditReceipt retry = await writer.WriteAsync(stored, new CancellationToken(true));

            Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled), (retry.Status, retry.Reason), writer.GetType().Name);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task APreCancelledToken_WhileTheWriterIsSaturated_IsSaturatedInJsonl_ButCancelledInEf()
    {
        // JSONL admits before it looks at the token. EF looks at the token, then the size, then admits. Memory has no admission limit.
        using FaultInjector faults = new();
        using ManualResetEventSlim jsonlGate = new(false);
        faults.WriteGate = jsonlGate;
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxWaitingWrites = 0 }, faults);
        Task<AuditReceipt> heldJsonl = Task.Factory.StartNew(() => harness.Writer.WriteAsync(TestEvents.Numbered(0), CancellationToken.None).ResultBlocking(), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        using SqliteFile file = new SqliteFile().CreateSchema();
        TaskCompletionSource efGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SemaphoreSlim efEntered = new(0);
        CommandScript script = new()
        {
            OnExecuting = async (text, token) =>
            {
                if (text.StartsWith("INSERT", StringComparison.Ordinal))
                {
                    efEntered.Release();
                    await efGate.Task.WaitAsync(WaitLimit, token);
                }
            },
        };
        EfAuditWriter<AuditTestContext> ef = new(file.NewFactory(b => b.AddInterceptors(script)), new EfAuditWriterOptions { MaxWaitingWrites = 0 });
        Task<AuditReceipt>? heldEf = null;
        try
        {
            Assert.IsTrue(await faults.WriteEntered.WaitAsync(WaitLimit), "the JSONL write never reached its file");
            heldEf = ef.WriteAsync(TestEvents.Numbered(0), CancellationToken.None).AsTask();
            Assert.IsTrue(await efEntered.WaitAsync(WaitLimit), "the EF write never reached its INSERT");

            AuditReceipt fresh = await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
            AuditReceipt jsonlCancelled = await harness.Writer.WriteAsync(TestEvents.Numbered(2), new CancellationToken(true));
            AuditReceipt efFresh = await ef.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
            AuditReceipt efCancelled = await ef.WriteAsync(TestEvents.Numbered(2), new CancellationToken(true));

            Assert.AreEqual(AuditReceiptReason.Saturated, fresh.Reason, "JSONL is saturated");
            Assert.AreEqual(AuditReceiptReason.Saturated, efFresh.Reason, "EF is saturated");
            Assert.AreEqual(AuditReceiptReason.Saturated, jsonlCancelled.Reason, "JSONL answers Saturated to a pre-cancelled token, because it admits first");
            Assert.AreEqual(AuditReceiptReason.Cancelled, efCancelled.Reason, "EF answers Cancelled to a pre-cancelled token, because it looks at the token first");
        }
        finally
        {
            jsonlGate.Set();
            efGate.TrySetResult();
            await heldJsonl;
            if (heldEf is not null)
            {
                await heldEf;
            }
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task NothingIsCarriedBetweenWriters_AnEventOneWriterStoredIsNewToTheNext_AndEachReceiptBindsOnlyToItsOwnWriter()
    {
        Web3AuditEvent entry = Small();
        MemoryAuditWriter memory = new(new MemoryAuditWriterOptions());
        using TempDirectory directory = new();
        using JsonlAuditWriter jsonl = new(new JsonlAuditWriterOptions { DirectoryPath = directory.Path });
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> ef = new(file.NewFactory(), new EfAuditWriterOptions());

        AuditReceipt fromJsonl = await jsonl.WriteAsync(entry, CancellationToken.None);
        AuditReceipt fromJsonlAgain = await jsonl.WriteAsync(entry, CancellationToken.None);
        AuditReceipt fromEf = await ef.WriteAsync(entry, CancellationToken.None);
        AuditReceipt fromEfAgain = await ef.WriteAsync(entry, CancellationToken.None);
        AuditReceipt fromMemory = await memory.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), (fromJsonl.Status, fromJsonl.Reason));
        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry), (fromJsonlAgain.Status, fromJsonlAgain.Reason), "each writer recognises only what it stored itself");
        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (fromEf.Status, fromEf.Reason), "EF is not told that JSONL already holds the event");
        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry), (fromEfAgain.Status, fromEfAgain.Reason));
        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), (fromMemory.Status, fromMemory.Reason), "memory is not told either");

        string[] ids = [jsonl.WriterId, ef.WriterId, memory.WriterId];
        Assert.HasCount(3, ids.Distinct(StringComparer.Ordinal), "the three writers have different identities");
        Assert.IsTrue(fromEf.IsCommittedFor(ef.WriterId, entry));
        Assert.IsFalse(fromEf.IsBoundTo(jsonl.WriterId, entry), "a receipt binds only to the writer identity it was issued under");
        Assert.IsFalse(fromJsonl.IsBoundTo(ef.WriterId, entry));
        Assert.IsFalse(fromJsonl.IsCommittedFor(ef.WriterId, entry), "a JSONL mirror receipt never opens the gate of the authoritative writer");
        Assert.IsFalse(fromJsonl.IsCommittedFor(jsonl.WriterId, entry), "and never opens its own: ACCEPTED is not COMMITTED");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AJsonlMirrorBesideAnEfWriter_NeverOpensTheGate_WhenTheEfWriterCannotCommit()
    {
        // The host writes each event to the authoritative EF writer and mirrors it to JSONL. The gate reads the EF receipt only.
        Web3AuditEvent entry = Small();
        using TempDirectory directory = new();
        using JsonlAuditWriter mirror = new(new JsonlAuditWriterOptions { DirectoryPath = directory.Path });
        using SqliteFile file = new SqliteFile().CreateSchema();
        TestContextFactory factory = file.NewFactory();
        EfAuditWriter<AuditTestContext> authoritative = new(factory, new EfAuditWriterOptions());

        AuditReceipt ok = await authoritative.WriteAsync(entry, CancellationToken.None);
        AuditReceipt mirrored = await mirror.WriteAsync(entry, CancellationToken.None);
        Assert.IsTrue(ok.IsCommittedFor(authoritative.WriterId, entry), "the EF receipt opens the gate");
        Assert.IsFalse(mirrored.IsCommittedFor(authoritative.WriterId, entry), "the mirror's receipt does not, whatever its status");

        Web3AuditEvent next = (EventSpec.Smallest() with { EventId = "evt-next" }).Build();
        factory.FailCreate = _ => new InvalidOperationException("the database is down");
        AuditReceipt down = await authoritative.WriteAsync(next, CancellationToken.None);
        AuditReceipt stillMirrored = await mirror.WriteAsync(next, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable), (down.Status, down.Reason));
        Assert.AreEqual(AuditReceiptStatus.Accepted, stillMirrored.Status, "the mirror still keeps its copy");
        Assert.IsFalse(down.IsCommittedFor(authoritative.WriterId, next) || stillMirrored.IsCommittedFor(authoritative.WriterId, next), "no receipt for this event opens the gate");
    }
}
