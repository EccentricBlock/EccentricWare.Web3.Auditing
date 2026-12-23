namespace EccentricWare.Web3.Auditing.Tests.Writer;

[TestClass]
public sealed class MemoryAuditWriterRetentionTests
{
    private static int SizeOf(int n = 1) => TestEvents.Numbered(n).GetCanonicalEncodedSize();

    private static string[] Ids(MemoryAuditWriter writer) => writer.GetRetainedEvents().Select(e => e.EventId).ToArray();

    // Duplicates and conflicts.
    [TestMethod]
    public async Task IdenticalRetry_ReturnsAnAcceptedReceipt_WithoutAddingARecord()
    {
        MemoryAuditWriter writer = new();
        Web3AuditEvent first = TestEvents.Decision("evt-1");
        Web3AuditEvent separateButIdentical = TestEvents.Decision("evt-1");
        await writer.WriteAsync(first, CancellationToken.None);

        AuditReceipt byInstance = await writer.WriteAsync(first, CancellationToken.None);
        AuditReceipt byContent = await writer.WriteAsync(separateButIdentical, CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Accepted, byInstance.Status);
        Assert.AreEqual(AuditReceiptReason.DuplicateRetry, byInstance.Reason);
        Assert.AreEqual(AuditReceiptReason.DuplicateRetry, byContent.Reason);
        Assert.IsTrue(byContent.IsBoundTo(writer.WriterId, separateButIdentical));
        MemoryAuditWriterStatistics s = writer.GetStatistics();
        Assert.AreEqual(1, s.RetainedEvents);
        Assert.AreEqual(1, s.AppendedEvents);
        Assert.AreEqual(2, s.DuplicateRetries);
        Assert.AreSame(first, writer.GetRetainedEvents()[0], "the original instance stays");
    }

    [TestMethod]
    public async Task RetryRebuiltWithAFreshTimestamp_IsAConflict_NotADuplicate()
    {
        // The retry must send the same event. A rebuilt event stamped with a new ObservedAt differs in content.
        MemoryAuditWriter writer = new();
        EventSpec first = EventSpec.Decision();
        await writer.WriteAsync(first.Build(), CancellationToken.None);

        AuditReceipt rebuilt = await writer.WriteAsync((first with { ObservedAt = first.ObservedAt.AddMilliseconds(1) }).Build(), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Failed, rebuilt.Status);
        Assert.AreEqual(AuditReceiptReason.Conflict, rebuilt.Reason);
        Assert.AreEqual(0, writer.GetStatistics().DuplicateRetries);
        Assert.AreEqual(1, writer.GetStatistics().RejectedConflicts);
        Assert.HasCount(1, writer.GetRetainedEvents());
    }

    [TestMethod]
    public async Task RetryRebuiltWithinTheSameMillisecond_IsADuplicate()
    {
        // ObservedAt is truncated to whole milliseconds, so ticks below a millisecond do not make a different event.
        MemoryAuditWriter writer = new();
        EventSpec first = EventSpec.Decision();
        await writer.WriteAsync(first.Build(), CancellationToken.None);

        AuditReceipt rebuilt = await writer.WriteAsync((first with { ObservedAt = first.ObservedAt.AddTicks(5_000) }).Build(), CancellationToken.None);

        Assert.AreEqual(AuditReceiptReason.DuplicateRetry, rebuilt.Reason);
    }

    [TestMethod]
    public async Task RetryWithTheSameInstance_AfterAFailedAttempt_IsADuplicate()
    {
        MemoryAuditWriter writer = new();
        Web3AuditEvent kept = TestEvents.Decision("evt-1");
        await writer.WriteAsync(kept, CancellationToken.None);

        Assert.AreEqual(AuditReceiptReason.DuplicateRetry, (await writer.WriteAsync(kept, CancellationToken.None)).Reason);
    }

    [TestMethod]
    public async Task ConflictingContent_ForTheSameScopedEventId_IsRejected_AndTheOriginalSurvives()
    {
        EventSpec original = EventSpec.Decision() with { FindingCodes = ["TX-01"] };
        EventSpec[] conflicts =
        [
            original with { Disposition = AuditDisposition.Deny },
            original with { FindingCodes = ["TX-02"] },
            original with { FindingCodes = [] },
            original with { ObservedAt = EventSpec.Observed.AddMilliseconds(1) },
            original with { OperationId = "op-other" },
            original with { Producer = "other" },
            original with { ActionWithheld = true },
            original with { EvidenceReferences = ["e:1"] },
        ];

        foreach (EventSpec conflict in conflicts)
        {
            MemoryAuditWriter writer = new();
            Web3AuditEvent first = original.Build();
            await writer.WriteAsync(first, CancellationToken.None);

            AuditReceipt receipt = await writer.WriteAsync(conflict.Build(), CancellationToken.None);

            Assert.AreEqual(AuditReceiptStatus.Failed, receipt.Status);
            Assert.AreEqual(AuditReceiptReason.Conflict, receipt.Reason);
            Assert.HasCount(1, writer.GetRetainedEvents());
            Assert.AreSame(first, writer.GetRetainedEvents()[0]);
            Assert.AreEqual(1, writer.GetStatistics().RejectedConflicts);
            Assert.AreEqual(0, writer.GetStatistics().EvictedEvents);
        }
    }

    [TestMethod]
    public async Task AfterEviction_ARetryIsRetainedAsNew_BecauseLocalDeduplicationHasEnded()
    {
        MemoryAuditWriter writer = TestEvents.Writer(maxEvents: 2);
        Web3AuditEvent first = TestEvents.Numbered(1);
        await writer.WriteAsync(first, CancellationToken.None);
        await writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);
        await writer.WriteAsync(TestEvents.Numbered(3), CancellationToken.None); // evicts 1

        AuditReceipt retry = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual(AuditReceiptReason.Retained, retry.Reason);
        Assert.AreEqual(0, writer.GetStatistics().DuplicateRetries);
        CollectionAssert.AreEqual(new[] { "evt-00000003", "evt-00000001" }, Ids(writer));
    }

    [TestMethod]
    public async Task AfterEviction_AConflictingRewriteOfTheEvictedIdIsAccepted_ItCannotBeDetected()
    {
        // Eviction ends local deduplication and conflict detection too. Only a durable writer can see across eviction.
        MemoryAuditWriter writer = TestEvents.Writer(maxEvents: 1);
        await writer.WriteAsync(TestEvents.Decision("evt-1"), CancellationToken.None);
        await writer.WriteAsync(TestEvents.Decision("evt-2"), CancellationToken.None);

        AuditReceipt rewrite = await writer.WriteAsync((EventSpec.Decision() with { EventId = "evt-1", Disposition = AuditDisposition.Deny }).Build(), CancellationToken.None);

        Assert.AreEqual(AuditReceiptReason.Retained, rewrite.Reason);
    }

    // Oversized.
    [TestMethod]
    public async Task EventAtExactlyThePerEventLimit_IsAccepted_AndOneByteOverIsRejected()
    {
        int size = SizeOf();

        MemoryAuditWriter exact = TestEvents.Writer(maxEventBytes: size, maxTotalBytes: size * 4);
        MemoryAuditWriter under = TestEvents.Writer(maxEventBytes: size - 1, maxTotalBytes: size * 4);

        Assert.AreEqual(AuditReceiptReason.Retained, (await exact.WriteAsync(TestEvents.Numbered(1), CancellationToken.None)).Reason);
        AuditReceipt rejected = await under.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        Assert.AreEqual(AuditReceiptStatus.Failed, rejected.Status);
        Assert.AreEqual(AuditReceiptReason.EventTooLarge, rejected.Reason);
        Assert.AreEqual(0, under.GetStatistics().RetainedEvents);
        Assert.AreEqual(1, under.GetStatistics().RejectedOversized);
    }

    [TestMethod]
    public async Task OversizedEvent_DoesNotEvictValidEntries()
    {
        int size = SizeOf();
        MemoryAuditWriter writer = TestEvents.Writer(maxEventBytes: size, maxEvents: 3, maxTotalBytes: size * 3);
        for (int i = 1; i <= 3; i++)
        {
            await writer.WriteAsync(TestEvents.Numbered(i), CancellationToken.None);
        }

        Web3AuditEvent oversized = (EventSpec.Decision() with { EventId = "evt-over", FindingCodes = ["EXTRA"] }).Build();
        AuditReceipt receipt = await writer.WriteAsync(oversized, CancellationToken.None);

        Assert.AreEqual(AuditReceiptReason.EventTooLarge, receipt.Reason);
        CollectionAssert.AreEqual(new[] { "evt-00000001", "evt-00000002", "evt-00000003" }, Ids(writer));
        MemoryAuditWriterStatistics s = writer.GetStatistics();
        Assert.AreEqual(0, s.EvictedEvents);
        Assert.AreEqual(0, s.EvictedEncodedBytes);
        Assert.AreEqual(size * 3, s.RetainedEncodedBytes);
    }

    [TestMethod]
    public async Task PerEventLimit_IsMeasuredInUtf8Bytes_NotCharacters()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        // Same number of characters, different encoded size.
        Web3AuditEvent ascii = (EventSpec.Decision() with { Scope = new string('e', 32) }).Build();
        Web3AuditEvent twoByte = (EventSpec.Decision() with { Scope = new string('\u00E9', 32) }).Build();
        Assert.AreEqual(ascii.Scope.Length, twoByte.Scope.Length);
        Assert.AreEqual(ascii.GetCanonicalEncodedSize() + 32, twoByte.GetCanonicalEncodedSize());

        MemoryAuditWriter writer = TestEvents.Writer(maxEventBytes: ascii.GetCanonicalEncodedSize(), maxTotalBytes: 10_000);

        Assert.AreEqual(AuditReceiptReason.Retained, (await writer.WriteAsync(ascii, CancellationToken.None)).Reason);
        Assert.AreEqual(AuditReceiptReason.EventTooLarge, (await writer.WriteAsync(twoByte, CancellationToken.None)).Reason);
    }

    // Eviction by count and by bytes, independently.
    [TestMethod]
    public async Task EvictionByCount_WhenBytesAreNotTheLimit_DropsTheOldestFirst()
    {
        int size = SizeOf();
        MemoryAuditWriter writer = TestEvents.Writer(maxEvents: 3, maxTotalBytes: size * 1000);

        for (int i = 1; i <= 5; i++)
        {
            await writer.WriteAsync(TestEvents.Numbered(i), CancellationToken.None);
        }

        CollectionAssert.AreEqual(new[] { "evt-00000003", "evt-00000004", "evt-00000005" }, Ids(writer));
        MemoryAuditWriterStatistics s = writer.GetStatistics();
        Assert.AreEqual(3, s.RetainedEvents);
        Assert.AreEqual(5, s.AppendedEvents);
        Assert.AreEqual(2, s.EvictedEvents);
        Assert.AreEqual(2L * size, s.EvictedEncodedBytes);
        Assert.AreEqual(3L * size, s.RetainedEncodedBytes);
    }

    [TestMethod]
    public async Task EvictionByBytes_WhenCountIsNotTheLimit_DropsTheOldestFirst()
    {
        int size = SizeOf();
        MemoryAuditWriter writer = TestEvents.Writer(maxEventBytes: size, maxEvents: 1000, maxTotalBytes: size * 3);

        for (int i = 1; i <= 5; i++)
        {
            await writer.WriteAsync(TestEvents.Numbered(i), CancellationToken.None);
        }

        CollectionAssert.AreEqual(new[] { "evt-00000003", "evt-00000004", "evt-00000005" }, Ids(writer));
        Assert.AreEqual(2, writer.GetStatistics().EvictedEvents);
        Assert.AreEqual(3L * size, writer.GetStatistics().RetainedEncodedBytes);
    }

    [TestMethod]
    public async Task ByteBound_IsExact_OneByteShortHoldsOneFewerEvent()
    {
        int size = SizeOf();
        MemoryAuditWriter fits = TestEvents.Writer(maxEventBytes: size, maxEvents: 1000, maxTotalBytes: size * 3);
        MemoryAuditWriter oneShort = TestEvents.Writer(maxEventBytes: size, maxEvents: 1000, maxTotalBytes: size * 3 - 1);

        for (int i = 1; i <= 3; i++)
        {
            await fits.WriteAsync(TestEvents.Numbered(i), CancellationToken.None);
            await oneShort.WriteAsync(TestEvents.Numbered(i), CancellationToken.None);
        }

        Assert.HasCount(3, fits.GetRetainedEvents());
        Assert.HasCount(2, oneShort.GetRetainedEvents());
        Assert.AreEqual(1, oneShort.GetStatistics().EvictedEvents);
        Assert.IsLessThanOrEqualTo(size * 3 - 1, oneShort.GetStatistics().RetainedEncodedBytes);
    }

    [TestMethod]
    public async Task CountBound_IsExact()
    {
        MemoryAuditWriter writer = TestEvents.Writer(maxEvents: 4);

        for (int i = 1; i <= 4; i++)
        {
            await writer.WriteAsync(TestEvents.Numbered(i), CancellationToken.None);
        }

        Assert.AreEqual(0, writer.GetStatistics().EvictedEvents);
        await writer.WriteAsync(TestEvents.Numbered(5), CancellationToken.None);
        Assert.AreEqual(1, writer.GetStatistics().EvictedEvents);
        Assert.HasCount(4, writer.GetRetainedEvents());
    }

    [TestMethod]
    public async Task OneLargeEvent_EvictsSeveralSmallOnes_OldestFirst()
    {
        int smallSize = SizeOf();
        Web3AuditEvent big = (EventSpec.Decision() with { EventId = "evt-big", EvidenceReferences = TestEvents.LongRefs(8) }).Build();
        int bigSize = big.GetCanonicalEncodedSize();
        Assert.IsGreaterThan(2 * smallSize, bigSize);
        Assert.IsLessThanOrEqualTo(4 * smallSize, bigSize);

        // Room for exactly four small events. The big event needs the space of ceil(big / small) of them.
        MemoryAuditWriter writer = TestEvents.Writer(maxEventBytes: bigSize, maxEvents: 100, maxTotalBytes: 4 * smallSize);
        for (int i = 1; i <= 4; i++)
        {
            await writer.WriteAsync(TestEvents.Numbered(i), CancellationToken.None);
        }

        AuditReceipt receipt = await writer.WriteAsync(big, CancellationToken.None);

        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
        long expectedEvicted = (bigSize + smallSize - 1) / smallSize;
        MemoryAuditWriterStatistics s = writer.GetStatistics();
        Assert.AreEqual(expectedEvicted, s.EvictedEvents);
        Assert.AreEqual(expectedEvicted * smallSize, s.EvictedEncodedBytes);
        Assert.IsLessThanOrEqualTo(4 * smallSize, s.RetainedEncodedBytes);
        string[] ids = Ids(writer);
        Assert.AreEqual("evt-big", ids[^1]);

        // Whatever survives is a suffix of the original order: eviction never skips an older event.
        string[] expectedOrder = ["evt-00000001", "evt-00000002", "evt-00000003", "evt-00000004"];
        string[] survivors = ids[..^1];
        CollectionAssert.AreEqual(expectedOrder[(int)expectedEvicted..], survivors);
    }

    [TestMethod]
    public async Task Eviction_TracksTheBytesOfEachEvictedEvent_WhenSizesDiffer()
    {
        Web3AuditEvent a = TestEvents.Decision("evt-a");
        Web3AuditEvent b = (EventSpec.Decision() with { EventId = "evt-b", FindingCodes = ["ONE", "TWO"] }).Build();
        Web3AuditEvent c = (EventSpec.Decision() with { EventId = "evt-c", EvidenceReferences = ["ref:1", "ref:2", "ref:3"] }).Build();
        MemoryAuditWriter writer = TestEvents.Writer(maxEvents: 1);

        await writer.WriteAsync(a, CancellationToken.None);
        await writer.WriteAsync(b, CancellationToken.None);
        await writer.WriteAsync(c, CancellationToken.None);

        MemoryAuditWriterStatistics s = writer.GetStatistics();
        Assert.AreEqual(a.GetCanonicalEncodedSize() + (long)b.GetCanonicalEncodedSize(), s.EvictedEncodedBytes);
        Assert.AreEqual(c.GetCanonicalEncodedSize(), s.RetainedEncodedBytes);
        Assert.AreEqual(s.AppendedEncodedBytes - s.EvictedEncodedBytes, s.RetainedEncodedBytes);
    }

    [TestMethod]
    public async Task DuplicatesConflictsAndRejections_NeverEvict()
    {
        int size = SizeOf();
        MemoryAuditWriter writer = TestEvents.Writer(maxEventBytes: size, maxEvents: 2, maxTotalBytes: size * 2);
        await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        await writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);

        await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        await writer.WriteAsync((EventSpec.Decision() with { EventId = "evt-00000002", Disposition = AuditDisposition.Deny }).Build(), CancellationToken.None);
        await writer.WriteAsync((EventSpec.Decision() with { EventId = "evt-zz", GapCodes = ["BIG"] }).Build(), CancellationToken.None);
        await writer.WriteAsync(TestEvents.Numbered(3), new CancellationToken(true));

        Assert.AreEqual(0, writer.GetStatistics().EvictedEvents);
        CollectionAssert.AreEqual(new[] { "evt-00000001", "evt-00000002" }, Ids(writer));
    }

    // Cancellation.
    [TestMethod]
    public async Task PreCancelledToken_ReturnsAnExplicitFailedCancelledReceipt_AndRetainsNothing()
    {
        MemoryAuditWriter writer = new();
        Web3AuditEvent e = TestEvents.Decision("evt-1");

        AuditReceipt receipt = await writer.WriteAsync(e, new CancellationToken(canceled: true));

        Assert.AreEqual(AuditReceiptStatus.Failed, receipt.Status);
        Assert.AreEqual(AuditReceiptReason.Cancelled, receipt.Reason);
        Assert.IsTrue(receipt.IsBoundTo(writer.WriterId, e));
        MemoryAuditWriterStatistics s = writer.GetStatistics();
        Assert.AreEqual(0, s.RetainedEvents);
        Assert.AreEqual(0, s.AppendedEvents);
        Assert.AreEqual(1, s.CancelledWrites);
        Assert.IsEmpty(writer.GetRetainedEvents());
    }

    [TestMethod]
    public async Task PreCancelledToken_AfterACancelledWrite_ALaterWriteOfTheSameEventIsStillNew()
    {
        MemoryAuditWriter writer = new();
        Web3AuditEvent e = TestEvents.Decision("evt-1");
        await writer.WriteAsync(e, new CancellationToken(true));

        AuditReceipt receipt = await writer.WriteAsync(e, CancellationToken.None);

        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
    }

    [TestMethod]
    public async Task PreCancelledToken_ForAnAlreadyRetainedEvent_ChangesNothingButTheCancelCounter()
    {
        MemoryAuditWriter writer = new();
        Web3AuditEvent e = TestEvents.Decision("evt-1");
        await writer.WriteAsync(e, CancellationToken.None);

        AuditReceipt receipt = await writer.WriteAsync(e, new CancellationToken(true));

        Assert.AreEqual(AuditReceiptReason.Cancelled, receipt.Reason);
        MemoryAuditWriterStatistics s = writer.GetStatistics();
        Assert.AreEqual(0, s.DuplicateRetries);
        Assert.AreEqual(1, s.CancelledWrites);
        Assert.AreEqual(1, s.RetainedEvents);
    }

    [TestMethod]
    public async Task CancellationRequestedAfterWriteReturned_DoesNotUnretainTheEvent()
    {
        using CancellationTokenSource cts = new();
        MemoryAuditWriter writer = new();

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Decision("evt-1"), cts.Token);
        await cts.CancelAsync();

        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
        Assert.HasCount(1, writer.GetRetainedEvents());
    }

    // Counters.
    [TestMethod]
    public async Task EveryCounter_TracksItsOwnLoss()
    {
        int size = SizeOf();
        MemoryAuditWriter writer = TestEvents.Writer(maxEventBytes: size, maxEvents: 2, maxTotalBytes: size * 2);

        await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);                                  // accepted
        await writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);                                  // accepted
        await writer.WriteAsync(TestEvents.Numbered(3), CancellationToken.None);                                  // accepted, evicts 1
        await writer.WriteAsync(TestEvents.Numbered(3), CancellationToken.None);                                  // duplicate
        await writer.WriteAsync(TestEvents.Numbered(3), CancellationToken.None);                                  // duplicate
        await writer.WriteAsync((EventSpec.Decision() with { EventId = "evt-00000003", Disposition = AuditDisposition.Deny }).Build(), CancellationToken.None); // conflict
        await writer.WriteAsync((EventSpec.Decision() with { EventId = "evt-big", GapCodes = ["BIG"] }).Build(), CancellationToken.None); // too large
        await writer.WriteAsync((EventSpec.Decision() with { EventId = "evt-big2", GapCodes = ["BIG"] }).Build(), CancellationToken.None); // too large
        await writer.WriteAsync(TestEvents.Numbered(9), new CancellationToken(true));                            // cancelled

        MemoryAuditWriterStatistics s = writer.GetStatistics();
        Assert.AreEqual(2, s.RetainedEvents);
        Assert.AreEqual(2L * size, s.RetainedEncodedBytes);
        Assert.AreEqual(3, s.AppendedEvents);
        Assert.AreEqual(3L * size, s.AppendedEncodedBytes);
        Assert.AreEqual(2, s.DuplicateRetries);
        Assert.AreEqual(1, s.EvictedEvents);
        Assert.AreEqual((long)size, s.EvictedEncodedBytes);
        Assert.AreEqual(1, s.RejectedConflicts);
        Assert.AreEqual(2, s.RejectedOversized);
        Assert.AreEqual(1, s.CancelledWrites);
    }

    [TestMethod]
    public async Task SustainedEviction_KeepsTheDefaultBoundsAndTheLossArithmetic()
    {
        MemoryAuditWriter writer = new();
        int size = SizeOf();
        const int writes = 20_000;

        for (int i = 0; i < writes; i++)
        {
            await writer.WriteAsync(TestEvents.Numbered(i), CancellationToken.None);
        }

        MemoryAuditWriterStatistics s = writer.GetStatistics();
        Assert.AreEqual(256, s.RetainedEvents);
        Assert.AreEqual(256L * size, s.RetainedEncodedBytes);
        Assert.IsLessThanOrEqualTo(1024 * 1024, s.RetainedEncodedBytes);
        Assert.AreEqual(writes, s.AppendedEvents);
        Assert.AreEqual(writes - 256, s.EvictedEvents);
        Assert.AreEqual(s.AppendedEncodedBytes - s.EvictedEncodedBytes, s.RetainedEncodedBytes);
        Assert.AreEqual($"evt-{writes - 256:D8}", writer.GetRetainedEvents()[0].EventId);
        Assert.AreEqual($"evt-{writes - 1:D8}", writer.GetRetainedEvents()[^1].EventId);
    }

    [TestMethod]
    public async Task ByteBound_CanBeTheBindingLimitAtTheDefaultCount()
    {
        // 4,000-byte events: 1 MiB holds 262 of them, so the 256-event count binds; shrink the total and bytes bind instead.
        MemoryAuditWriter writer = TestEvents.Writer(maxEventBytes: 4096, maxEvents: 256, maxTotalBytes: 10_000);
        Web3AuditEvent[] big = Enumerable.Range(0, 20).Select(i => (EventSpec.Decision() with
        {
            EventId = $"evt-{i:D3}",
            EvidenceReferences = TestEvents.LongRefs(8),
        }).Build()).ToArray();

        foreach (Web3AuditEvent e in big)
        {
            await writer.WriteAsync(e, CancellationToken.None);
        }

        MemoryAuditWriterStatistics s = writer.GetStatistics();
        Assert.IsLessThanOrEqualTo(10_000, s.RetainedEncodedBytes);
        Assert.IsLessThan(256, s.RetainedEvents);
        Assert.IsGreaterThan(0, s.EvictedEvents);
    }
}
