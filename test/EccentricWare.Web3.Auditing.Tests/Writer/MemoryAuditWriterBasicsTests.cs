namespace EccentricWare.Web3.Auditing.Tests.Writer;

[TestClass]
public sealed class MemoryAuditWriterBasicsTests
{
    [TestMethod]
    public void DefaultOptions_AreTheTrialLimits()
    {
        MemoryAuditWriterOptions options = new();

        Assert.AreEqual(4 * 1024, options.MaxEventBytes);
        Assert.AreEqual(256, options.MaxEvents);
        Assert.AreEqual(1024 * 1024, options.MaxTotalBytes);
        Assert.IsNull(options.WriterId);
    }

    [TestMethod]
    public async Task Write_ValidEvent_ReturnsAcceptedRetainedReceiptBoundToWriterScopeAndEvent()
    {
        MemoryAuditWriter writer = new();
        Web3AuditEvent e = TestEvents.Decision("evt-1");

        Task<AuditReceipt> task = writer.WriteAsync(e, CancellationToken.None).AsTask();
        AuditReceipt receipt = await task;

        Assert.IsTrue(task.IsCompletedSuccessfully);
        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status);
        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
        Assert.AreEqual(writer.WriterId, receipt.WriterId);
        Assert.AreEqual("tenant-a", receipt.Scope);
        Assert.AreEqual("evt-1", receipt.EventId);
        Assert.IsTrue(receipt.IsBoundTo(writer.WriterId, e));
        Assert.HasCount(1, writer.GetRetainedEvents());
        Assert.AreSame(e, writer.GetRetainedEvents()[0]);
    }

    [TestMethod]
    public void WriterId_IsUniquePerInstance_AndConfigurable()
    {
        Assert.AreNotEqual(new MemoryAuditWriter().WriterId, new MemoryAuditWriter().WriterId);
        Assert.StartsWith("memory:", new MemoryAuditWriter().WriterId);
        Assert.AreEqual("test-writer", TestEvents.Writer(writerId: "test-writer").WriterId);
        Assert.Throws<ArgumentException>(() => TestEvents.Writer(writerId: "bad id"));
        Assert.Throws<ArgumentException>(() => TestEvents.Writer(writerId: ""));
        Assert.Throws<ArgumentException>(() => TestEvents.Writer(writerId: "my-password"));
    }

    [TestMethod]
    public void Write_NullEvent_ThrowsBeforeReturningATask()
    {
        MemoryAuditWriter writer = new();

        Assert.ThrowsExactly<ArgumentNullException>(() => writer.WriteAsync(null!, CancellationToken.None).AsTask());
        Assert.AreEqual(0, writer.GetStatistics().RetainedEvents);
    }

    [TestMethod]
    public async Task Receipt_IsBoundToItsWriterScopeAndEvent_AndNothingElseSatisfiesIt()
    {
        MemoryAuditWriter writer = TestEvents.Writer(writerId: "writer-one");
        MemoryAuditWriter mirror = TestEvents.Writer(writerId: "writer-two");
        Web3AuditEvent e = TestEvents.Decision("evt-1");
        Web3AuditEvent otherItem = TestEvents.Decision("evt-2");
        Web3AuditEvent otherScope = TestEvents.Decision("evt-1", scope: "tenant-b");

        AuditReceipt receipt = await writer.WriteAsync(e, CancellationToken.None);
        AuditReceipt mirrorReceipt = await mirror.WriteAsync(e, CancellationToken.None);

        Assert.IsTrue(receipt.IsBoundTo("writer-one", e));
        Assert.IsFalse(receipt.IsBoundTo("writer-two", e), "wrong writer");
        Assert.IsFalse(mirrorReceipt.IsBoundTo("writer-one", e), "a mirror's receipt cannot satisfy the authoritative writer");
        Assert.IsFalse(receipt.IsBoundTo("writer-one", otherItem), "another item");
        Assert.IsFalse(receipt.IsBoundTo("writer-one", otherScope), "another scope");
        Assert.IsFalse(receipt.IsBoundTo("WRITER-ONE", e), "ordinal comparison");
        Assert.ThrowsExactly<ArgumentNullException>(() => receipt.IsBoundTo(null!, e));
        Assert.ThrowsExactly<ArgumentNullException>(() => receipt.IsBoundTo("writer-one", null!));
    }

    [TestMethod]
    public void ReceiptStatus_ZeroValueIsUnknown_SoAnUnsetStatusIsNotASuccess()
    {
        // An enum pin: default(AuditReceiptStatus) must never read as ACCEPTED or COMMITTED.
        Assert.AreEqual(AuditReceiptStatus.Unknown, default);
        Assert.AreEqual(0, (int)AuditReceiptStatus.Unknown);
    }

    [TestMethod]
    public async Task EveryReceiptTheMemoryWriterIssues_IsAcceptedOrFailed_AndCoherent()
    {
        MemoryAuditWriter writer = TestEvents.Writer(maxEventBytes: 600, maxEvents: 3, maxTotalBytes: 1800);
        Web3AuditEvent first = TestEvents.Numbered(1);
        Web3AuditEvent tooBig = (EventSpec.Decision() with { EventId = "evt-big", EvidenceReferences = TestEvents.LongRefs(8) }).Build();
        Web3AuditEvent conflicting = (EventSpec.Decision() with { EventId = first.EventId, FindingCodes = ["X"] }).Build();
        AuditReceipt[] receipts =
        [
            await writer.WriteAsync(first, CancellationToken.None),
            await writer.WriteAsync(first, CancellationToken.None),
            await writer.WriteAsync(conflicting, CancellationToken.None),
            await writer.WriteAsync(tooBig, CancellationToken.None),
            await writer.WriteAsync(first, new CancellationToken(true)),
        ];

        foreach (AuditReceipt r in receipts)
        {
            Assert.IsTrue(r.Status is AuditReceiptStatus.Accepted or AuditReceiptStatus.Failed, $"{r.Status}/{r.Reason}");
            // Re-creating the same receipt through the validating public constructor proves the combination is coherent.
            AuditReceipt copy = new(r.Status, r.Reason, r.WriterId, first);
            Assert.AreEqual(r.Reason, copy.Reason);
        }

        // The pre-cancelled retry of an already-retained event is FAILED for this append; the original stays retained.
        Assert.AreEqual(AuditReceiptStatus.Failed, receipts[4].Status);
        Assert.AreEqual(AuditReceiptReason.Cancelled, receipts[4].Reason);
        Assert.AreSame(first, writer.GetRetainedEvents()[0]);
    }

    [TestMethod]
    public async Task EveryOutcomePath_NeverClaimsCommittedOrUnknown()
    {
        MemoryAuditWriter writer = TestEvents.Writer(maxEventBytes: 600, maxEvents: 2, maxTotalBytes: 1200);
        Web3AuditEvent first = TestEvents.Numbered(1);
        List<AuditReceipt> receipts =
        [
            await writer.WriteAsync(first, CancellationToken.None),                                  // retained
            await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None),                      // duplicate
            await writer.WriteAsync((EventSpec.Decision() with { EventId = first.EventId, FindingCodes = ["X"] }).Build(), CancellationToken.None), // conflict
            await writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None),                      // retained
            await writer.WriteAsync(TestEvents.Numbered(3), CancellationToken.None),                      // retained, evicts
            await writer.WriteAsync(TestEvents.Numbered(4), new CancellationToken(true)),                 // cancelled
            await writer.WriteAsync((EventSpec.Decision() with { EventId = "evt-big", EvidenceReferences = TestEvents.LongRefs(8) }).Build(), CancellationToken.None), // too large
        ];

        CollectionAssert.AreEqual(
            new[] { AuditReceiptReason.Retained, AuditReceiptReason.DuplicateRetry, AuditReceiptReason.Conflict, AuditReceiptReason.Retained, AuditReceiptReason.Retained, AuditReceiptReason.Cancelled, AuditReceiptReason.EventTooLarge },
            receipts.Select(r => r.Reason).ToArray());
        foreach (AuditReceipt r in receipts)
        {
            Assert.AreNotEqual(AuditReceiptStatus.Committed, r.Status);
            Assert.AreNotEqual(AuditReceiptStatus.Unknown, r.Status);
        }

        CollectionAssert.AreEqual(
            new[] { AuditReceiptStatus.Accepted, AuditReceiptStatus.Accepted, AuditReceiptStatus.Failed, AuditReceiptStatus.Accepted, AuditReceiptStatus.Accepted, AuditReceiptStatus.Failed, AuditReceiptStatus.Failed },
            receipts.Select(r => r.Status).ToArray());
    }

    [TestMethod]
    public async Task DistinctScopes_ShareAnEventIdWithoutColliding()
    {
        MemoryAuditWriter writer = new();

        AuditReceipt a = await writer.WriteAsync(TestEvents.Decision("evt-1", "tenant-a"), CancellationToken.None);
        AuditReceipt b = await writer.WriteAsync(TestEvents.Decision("evt-1", "tenant-b"), CancellationToken.None);

        Assert.AreEqual(AuditReceiptReason.Retained, a.Reason);
        Assert.AreEqual(AuditReceiptReason.Retained, b.Reason);
        Assert.HasCount(2, writer.GetRetainedEvents());
        Assert.AreEqual(0, writer.GetStatistics().DuplicateRetries);
    }

    [TestMethod]
    public async Task DistinctAttempts_WithDistinctEventIds_AreBothRetained()
    {
        MemoryAuditWriter writer = new();
        Web3AuditEvent first = (EventSpec.Decision() with { EventId = "evt-a1", AttemptId = "attempt-1" }).Build();
        Web3AuditEvent retry = (EventSpec.Decision() with { EventId = "evt-a2", AttemptId = "attempt-2" }).Build();

        await writer.WriteAsync(first, CancellationToken.None);
        AuditReceipt receipt = await writer.WriteAsync(retry, CancellationToken.None);

        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
        Assert.HasCount(2, writer.GetRetainedEvents());
    }

    [TestMethod]
    public async Task ReusingAnEventIdForAnotherAttempt_IsAConflict()
    {
        MemoryAuditWriter writer = new();
        await writer.WriteAsync((EventSpec.Decision() with { AttemptId = "attempt-1" }).Build(), CancellationToken.None);

        AuditReceipt receipt = await writer.WriteAsync((EventSpec.Decision() with { AttemptId = "attempt-2" }).Build(), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Failed, receipt.Status);
        Assert.AreEqual(AuditReceiptReason.Conflict, receipt.Reason);
    }

    [TestMethod]
    public async Task RepeatedClientRpcIds_DoNotCollapseDistinctRequests()
    {
        // A client reuses JSON-RPC id 1 for every request. The audit key is the host-minted event ID, so nothing is deduplicated.
        MemoryAuditWriter writer = new();
        for (int i = 0; i < 5; i++)
        {
            Web3AuditEvent e = (EventSpec.Decision() with { EventId = $"evt-{i}", RequestReference = $"req:{i}-rpcid-1" }).Build();
            AuditReceipt r = await writer.WriteAsync(e, CancellationToken.None);
            Assert.AreEqual(AuditReceiptReason.Retained, r.Reason);
        }

        Assert.HasCount(5, writer.GetRetainedEvents());
        Assert.AreEqual(0, writer.GetStatistics().DuplicateRetries);
    }

    [TestMethod]
    public async Task Snapshot_IsAnImmutableCopy_UnaffectedByLaterWrites()
    {
        MemoryAuditWriter writer = TestEvents.Writer(maxEvents: 2);
        await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        ImmutableArray<Web3AuditEvent> before = writer.GetRetainedEvents();

        await writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);
        await writer.WriteAsync(TestEvents.Numbered(3), CancellationToken.None);

        Assert.HasCount(1, before);
        Assert.AreEqual("evt-00000001", before[0].EventId);
        Assert.HasCount(2, writer.GetRetainedEvents());
        System.Collections.IList list = before;
        Assert.IsTrue(list.IsReadOnly);
    }

    [TestMethod]
    public async Task Statistics_AreAnImmutableSnapshot()
    {
        MemoryAuditWriter writer = new();
        MemoryAuditWriterStatistics before = writer.GetStatistics();

        await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual(0, before.RetainedEvents);
        Assert.AreEqual(1, writer.GetStatistics().RetainedEvents);
    }

    [TestMethod]
    public async Task AHugeCountLimit_CostsNothingUntilItIsUsed()
    {
        // Room for int.MaxValue entries cannot be reserved, so this fails if the constructor sizes anything to the limit.
        MemoryAuditWriter writer = TestEvents.Writer(maxEvents: int.MaxValue);

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
    }

    [TestMethod]
    public void Options_ImpossibleSettings_AreRejected()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => new MemoryAuditWriter(null!));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => TestEvents.Writer(maxEventBytes: 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => TestEvents.Writer(maxEventBytes: -1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => TestEvents.Writer(maxEvents: 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => TestEvents.Writer(maxEvents: -5));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => TestEvents.Writer(maxTotalBytes: 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => TestEvents.Writer(maxTotalBytes: -1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => TestEvents.Writer(maxEventBytes: 1001, maxTotalBytes: 1000));
        Assert.IsNotNull(TestEvents.Writer(maxEventBytes: 1000, maxTotalBytes: 1000));
        Assert.IsNotNull(TestEvents.Writer(maxEventBytes: MemoryAuditWriterOptions.MinimumEventBytes, maxEvents: 1, maxTotalBytes: MemoryAuditWriterOptions.MinimumEventBytes));
    }

    [TestMethod]
    public void Options_PerEventLimitBelowTheSmallestValidEvent_IsRejected()
    {
        // No valid event can be smaller than 128 bytes, so a lower limit could never admit anything.
        Assert.AreEqual(128, MemoryAuditWriterOptions.MinimumEventBytes);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => TestEvents.Writer(maxEventBytes: 1, maxEvents: 1, maxTotalBytes: 1));
        ArgumentOutOfRangeException ex = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => TestEvents.Writer(maxEventBytes: 127, maxTotalBytes: 4096));
        Assert.AreEqual("MaxEventBytes", ex.ParamName);
        Assert.IsNotNull(TestEvents.Writer(maxEventBytes: 128, maxTotalBytes: 4096));
    }

    [TestMethod]
    [Timeout(60_000)]
    public void AnAppend_AllocatesItsReceiptAndNothingElse_AtASteadyState()
    {
        // 64 events through a writer that holds 16: every append is new and evicts one, so the queue and the set stop growing.
        const int Pool = 64;
        MemoryAuditWriter writer = new(new MemoryAuditWriterOptions { MaxEvents = 16, WriterId = "memory:allocation" });
        Web3AuditEvent[] events = [.. Enumerable.Range(0, Pool).Select(n => TestEvents.Numbered(n))];
        Action<int> append = i => GC.KeepAlive(writer.WriteAsync(events[i & (Pool - 1)], CancellationToken.None).ResultBlocking());
        Action<int> receipt = i => GC.KeepAlive(AuditReceipt.ForValidated(AuditReceiptStatus.Accepted, AuditReceiptReason.Retained, writer.WriterId, events[i & (Pool - 1)]));
        for (int i = 0; i < 4 * Pool; i++)
        {
            append(i);
            receipt(i);
        }

        long receiptBytes = Allocations.SmallestBatch(receipt);
        long appendBytes = Allocations.SmallestBatch(append);

        Assert.AreNotEqual(0L, receiptBytes, "the receipt is an object, so the measurement sees allocations");
        Assert.AreEqual(receiptBytes, appendBytes, "an append allocates one receipt per call: no task and nothing else");
    }
}
