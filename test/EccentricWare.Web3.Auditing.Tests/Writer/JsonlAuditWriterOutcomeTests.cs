namespace EccentricWare.Web3.Auditing.Tests.Writer;

/// <summary>
/// The receipts the JSONL writer issues and the counters behind them: Retained, DuplicateRetry, Conflict, EventTooLarge and
/// Cancelled, the duplicate and conflict rules inside the recent-key window and where that window ends, the counter identity,
/// and that nothing it returns is ever COMMITTED.
/// </summary>
[TestClass]
public sealed class JsonlAuditWriterOutcomeTests
{
    private static int RecordSize => TestEvents.Numbered(0).GetCanonicalEncodedSize();

    [TestMethod]
    public async Task ANewEvent_IsAcceptedAsRetained_WithAReceiptBoundToTheEventAndTheWritersIdentity()
    {
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, WriterId = "jsonl:outcome" });
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt receipt = await harness.Writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status);
        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
        Assert.AreEqual("jsonl:outcome", receipt.WriterId);
        Assert.IsTrue(receipt.IsBoundTo("jsonl:outcome", entry));
        Assert.IsFalse(receipt.IsCommittedFor("jsonl:outcome", entry), "a file write is never the durable gate");
        Assert.IsTrue(receipt.IsBoundTo(ViaInterface.Of(harness.Writer).WriterId!, entry));
    }

    [TestMethod]
    public void ANullEntry_Throws_BeforeATaskIsReturned_AndCountsNothing()
    {
        using JsonlHarness harness = JsonlHarness.Create();

        Assert.ThrowsExactly<ArgumentNullException>(() => harness.Writer.WriteAsync(null!, CancellationToken.None).AsTask());

        Assert.AreEqual(0, harness.Writer.InFlightWrites);
        Assert.IsEmpty(harness.Files());
        JsonlAuditWriterStatistics s = harness.Writer.GetStatistics();
        Assert.AreEqual(0, s.AppendedEvents + s.RejectedOversized + s.SaturatedWrites + s.CancelledWrites);
    }

    [TestMethod]
    public async Task WriteAsync_ReturnsAnAlreadyCompletedTask_AndLeavesNoAdmissionCountBehind()
    {
        using JsonlHarness harness = JsonlHarness.Create();

        Task<AuditReceipt> task = harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None).AsTask();

        Assert.IsTrue(task.IsCompletedSuccessfully, "the write is synchronous");
        Assert.AreEqual(0, harness.Writer.InFlightWrites, "admission is released when the write returns");
        await task;
    }

    [TestMethod]
    public async Task TheSameEventAgain_IsADuplicateRetry_AndNoSecondLineIsWritten()
    {
        using JsonlHarness harness = JsonlHarness.Create();
        Web3AuditEvent entry = TestEvents.Numbered(1);
        await harness.Writer.WriteAsync(entry, CancellationToken.None);
        byte[] before = harness.Files().Single().Bytes;

        AuditReceipt sameObject = await harness.Writer.WriteAsync(entry, CancellationToken.None);
        AuditReceipt equalRebuilt = await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Accepted, sameObject.Status);
        Assert.AreEqual(AuditReceiptReason.DuplicateRetry, sameObject.Reason);
        Assert.AreEqual(AuditReceiptStatus.Accepted, equalRebuilt.Status);
        Assert.AreEqual(AuditReceiptReason.DuplicateRetry, equalRebuilt.Reason);
        Assert.IsTrue(before.AsSpan().SequenceEqual(harness.Files().Single().Bytes), "no line was added");
        JsonlAuditWriterStatistics s = harness.Writer.GetStatistics();
        Assert.AreEqual(1, s.AppendedEvents);
        Assert.AreEqual(2, s.DuplicateRetries);
    }

    [TestMethod]
    public async Task DifferentContentForTheSameKey_IsAConflict_NothingIsWritten_AndTheOriginalStaysTheOneInTheWindow()
    {
        using JsonlHarness harness = JsonlHarness.Create();
        Web3AuditEvent original = TestEvents.Numbered(1);
        await harness.Writer.WriteAsync(original, CancellationToken.None);
        byte[] before = harness.Files().Single().Bytes;

        // A rebuild with a new timestamp is different content (the retry rule), as is any other changed field.
        Web3AuditEvent rebuilt = (EventSpec.Decision() with { EventId = original.EventId, ObservedAt = EventSpec.Observed.AddMilliseconds(1) }).Build();
        Web3AuditEvent otherCodes = (EventSpec.Decision() with { EventId = original.EventId, FindingCodes = ["X"] }).Build();
        Web3AuditEvent otherDisposition = (EventSpec.Decision() with { EventId = original.EventId, Disposition = AuditDisposition.Deny }).Build();
        AuditReceipt[] receipts = [await harness.Writer.WriteAsync(rebuilt, CancellationToken.None), await harness.Writer.WriteAsync(otherCodes, CancellationToken.None), await harness.Writer.WriteAsync(otherDisposition, CancellationToken.None)];

        foreach (AuditReceipt receipt in receipts)
        {
            Assert.AreEqual(AuditReceiptStatus.Failed, receipt.Status);
            Assert.AreEqual(AuditReceiptReason.Conflict, receipt.Reason);
        }

        Assert.IsTrue(before.AsSpan().SequenceEqual(harness.Files().Single().Bytes), "no line was added");
        Assert.AreEqual(3, harness.Writer.GetStatistics().RejectedConflicts);
        AuditReceipt again = await harness.Writer.WriteAsync(original, CancellationToken.None);
        Assert.AreEqual(AuditReceiptReason.DuplicateRetry, again.Reason, "the original is still the event of record");
    }

    [TestMethod]
    public async Task TheSameEventIdInAnotherScope_IsAnotherEvent()
    {
        using JsonlHarness harness = JsonlHarness.Create();

        AuditReceipt a = await harness.Writer.WriteAsync(TestEvents.Decision("evt-1", "tenant-a"), CancellationToken.None);
        AuditReceipt b = await harness.Writer.WriteAsync(TestEvents.Decision("evt-1", "tenant-b"), CancellationToken.None);

        Assert.AreEqual(AuditReceiptReason.Retained, a.Reason);
        Assert.AreEqual(AuditReceiptReason.Retained, b.Reason);
        Assert.HasCount(2, harness.AllLines());
    }

    [TestMethod]
    public async Task TheRecentKeyWindow_EndsDeduplication_SoADuplicateLineAppearsAfterIt()
    {
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, RecentKeyWindow = 2 });
        Web3AuditEvent a = TestEvents.Numbered(1);
        await harness.Writer.WriteAsync(a, CancellationToken.None);
        await harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);

        // Inside the window (the last two keys): a duplicate is recognised.
        Assert.AreEqual(AuditReceiptReason.DuplicateRetry, (await harness.Writer.WriteAsync(a, CancellationToken.None)).Reason);

        // A third key pushes the first out of the window.
        await harness.Writer.WriteAsync(TestEvents.Numbered(3), CancellationToken.None);
        AuditReceipt afterTheWindow = await harness.Writer.WriteAsync(a, CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Accepted, afterTheWindow.Status);
        Assert.AreEqual(AuditReceiptReason.Retained, afterTheWindow.Reason, "outside the window it is written again");
        byte[] line = JsonlHarness.ExpectedLine(a);
        int copies = harness.Files().SelectMany(f => f.CompleteLines()).Count(l => l.AsSpan().SequenceEqual(line.AsSpan(0, line.Length - 1)));
        Assert.AreEqual(2, copies, "the file now holds the event twice: a reader collapses duplicates by key");
    }

    [TestMethod]
    public async Task AConflictOutsideTheWindow_IsNotDetected_ItIsWrittenAsANewLine()
    {
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, RecentKeyWindow = 1 });
        Web3AuditEvent a = TestEvents.Numbered(1);
        await harness.Writer.WriteAsync(a, CancellationToken.None);
        await harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);
        Web3AuditEvent conflicting = (EventSpec.Decision() with { EventId = a.EventId, FindingCodes = ["X"] }).Build();

        AuditReceipt receipt = await harness.Writer.WriteAsync(conflicting, CancellationToken.None);

        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason, "the window is the writer's only memory: this is the documented limit");
        Assert.HasCount(3, harness.AllLines());
    }

    [TestMethod]
    public async Task ADuplicateDoesNotRefreshTheWindow_SoTheWindowIsTheLastKeysWritten()
    {
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, RecentKeyWindow = 2 });
        Web3AuditEvent a = TestEvents.Numbered(1);
        await harness.Writer.WriteAsync(a, CancellationToken.None);
        await harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);
        for (int i = 0; i < 5; i++)
        {
            await harness.Writer.WriteAsync(a, CancellationToken.None); // duplicates: not written, not remembered again
        }

        await harness.Writer.WriteAsync(TestEvents.Numbered(3), CancellationToken.None);

        Assert.AreEqual(AuditReceiptReason.Retained, (await harness.Writer.WriteAsync(a, CancellationToken.None)).Reason, "a is out of the window after two newer keys were written");
    }

    [TestMethod]
    public async Task AfterARestart_TheWindowIsEmpty_SoTheFileCanHoldADuplicate()
    {
        using JsonlHarness harness = JsonlHarness.Create();
        Web3AuditEvent a = TestEvents.Numbered(1);
        await harness.Writer.WriteAsync(a, CancellationToken.None);

        JsonlAuditWriter restarted = harness.Restart();
        AuditReceipt receipt = await restarted.WriteAsync(a, CancellationToken.None);

        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
        Assert.HasCount(2, harness.Files(), "a restart starts a new file");
        Assert.HasCount(2, harness.AllLines());
        Assert.AreEqual(harness.AllLines()[0], harness.AllLines()[1], "the same line twice: a reader collapses by scope and event ID");
    }

    [TestMethod]
    public async Task AnEventOverTheLimit_IsFailedAsEventTooLarge_WithNothingWritten_AndTheBoundaryIsExact()
    {
        Web3AuditEvent small = TestEvents.Numbered(1);
        int size = small.GetCanonicalEncodedSize();
        Web3AuditEvent big = (EventSpec.Decision() with { EventId = "evt-big", EvidenceReferences = TestEvents.LongRefs(8) }).Build();
        Assert.IsGreaterThan(size, big.GetCanonicalEncodedSize());

        // At the limit exactly: accepted. One byte under the event's size: refused. The newline is not part of the limit.
        using (JsonlHarness exact = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxEventBytes = size, MaxFileBytes = size + 1, MaxTotalBytes = size + 1 }))
        {
            AuditReceipt accepted = await exact.Writer.WriteAsync(small, CancellationToken.None);
            Assert.AreEqual(AuditReceiptReason.Retained, accepted.Reason, "a record of exactly MaxEventBytes fits, newline included, in a file of MaxEventBytes + 1");
            Assert.HasCount(size + 1, exact.Files().Single().Bytes);
        }

        Assert.IsGreaterThanOrEqualTo(MemoryAuditWriterOptions.MinimumEventBytes, size - 1, "the test event is large enough to have a valid limit one byte below its size");
        using JsonlHarness under = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxEventBytes = size - 1, MaxFileBytes = 10_000, MaxTotalBytes = 10_000 });
        AuditReceipt refused = await under.Writer.WriteAsync(small, CancellationToken.None);
        Assert.AreEqual(AuditReceiptStatus.Failed, refused.Status);
        Assert.AreEqual(AuditReceiptReason.EventTooLarge, refused.Reason);
        Assert.IsEmpty(under.Files(), "an oversized event creates no file");

        using JsonlHarness tight = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxEventBytes = OutcomeBattery.RecommendedMaxEventBytes });
        AuditReceipt tooBig = await tight.Writer.WriteAsync(OutcomeBattery.OversizedEvent(), CancellationToken.None);
        Assert.AreEqual(AuditReceiptStatus.Failed, tooBig.Status);
        Assert.AreEqual(AuditReceiptReason.EventTooLarge, tooBig.Reason);
        Assert.IsEmpty(tight.Files());
        Assert.AreEqual(1, tight.Writer.GetStatistics().RejectedOversized);
    }

    [TestMethod]
    public async Task AnOversizedEvent_DoesNotDisturbTheWindowOrWhatWasWritten()
    {
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxEventBytes = OutcomeBattery.RecommendedMaxEventBytes });
        Web3AuditEvent entry = TestEvents.Numbered(1);
        await harness.Writer.WriteAsync(entry, CancellationToken.None);
        byte[] before = harness.Files().Single().Bytes;

        await harness.Writer.WriteAsync(OutcomeBattery.OversizedEvent(), CancellationToken.None);

        Assert.IsTrue(before.AsSpan().SequenceEqual(harness.Files().Single().Bytes));
        Assert.AreEqual(AuditReceiptReason.DuplicateRetry, (await harness.Writer.WriteAsync(entry, CancellationToken.None)).Reason);
    }

    [TestMethod]
    public async Task APreCancelledToken_IsFailedAsCancelled_BeforeAnyFileIsCreated()
    {
        using JsonlHarness harness = JsonlHarness.Create();
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt receipt = await harness.Writer.WriteAsync(entry, new CancellationToken(true));

        Assert.AreEqual(AuditReceiptStatus.Failed, receipt.Status);
        Assert.AreEqual(AuditReceiptReason.Cancelled, receipt.Reason);
        Assert.IsEmpty(harness.Files(), "a cancelled write creates no file");
        Assert.AreEqual(1, harness.Writer.GetStatistics().CancelledWrites);
        Assert.AreEqual(AuditReceiptReason.Retained, (await harness.Writer.WriteAsync(entry, CancellationToken.None)).Reason, "the cancelled write did not enter the window");
    }

    [TestMethod]
    public async Task APreCancelledRetryOfAWrittenEvent_IsFailedAsCancelled_AndTheLineStays()
    {
        using JsonlHarness harness = JsonlHarness.Create();
        Web3AuditEvent entry = TestEvents.Numbered(1);
        await harness.Writer.WriteAsync(entry, CancellationToken.None);

        AuditReceipt receipt = await harness.Writer.WriteAsync(entry, new CancellationToken(true));

        Assert.AreEqual(AuditReceiptStatus.Failed, receipt.Status, "FAILED means this append stored nothing, not that no copy exists");
        Assert.AreEqual(AuditReceiptReason.Cancelled, receipt.Reason);
        Assert.HasCount(1, harness.AllLines());
    }

    [TestMethod]
    public async Task ATokenCancelledAfterTheLineIsWritten_CannotUnwriteIt_TheReceiptIsAccepted()
    {
        using FaultInjector faults = new();
        using CancellationTokenSource cts = new();
        faults.AfterWrite = cts.Cancel;
        using JsonlHarness harness = JsonlHarness.Create(faults: faults);
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt receipt = await harness.Writer.WriteAsync(entry, cts.Token);

        Assert.IsTrue(cts.IsCancellationRequested);
        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status);
        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
        Assert.IsTrue(JsonlHarness.ExpectedLine(entry).AsSpan().SequenceEqual(harness.Files().Single().Bytes));
    }

    [TestMethod]
    public async Task TheCountersBalance_EveryWriteEndsInExactlyOneCountedOutcome()
    {
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxEventBytes = OutcomeBattery.RecommendedMaxEventBytes });
        Web3AuditEvent a = TestEvents.Numbered(1);
        Web3AuditEvent conflicting = (EventSpec.Decision() with { EventId = a.EventId, FindingCodes = ["X"] }).Build();
        int writes = 0;

        async Task Write(Web3AuditEvent e, CancellationToken token = default)
        {
            writes++;
            await harness.Writer.WriteAsync(e, token);
        }

        await Write(a);
        await Write(a);
        await Write(TestEvents.Numbered(1));
        await Write(conflicting);
        await Write(TestEvents.Numbered(2));
        await Write(TestEvents.Numbered(3), new CancellationToken(true));
        await Write(OutcomeBattery.OversizedEvent());
        await Write(OutcomeBattery.OversizedEvent());

        JsonlAuditWriterStatistics s = harness.Writer.GetStatistics();
        Assert.AreEqual(2, s.AppendedEvents);
        Assert.AreEqual(2, s.DuplicateRetries);
        Assert.AreEqual(1, s.RejectedConflicts);
        Assert.AreEqual(1, s.CancelledWrites);
        Assert.AreEqual(2, s.RejectedOversized);
        Assert.AreEqual(writes, s.AppendedEvents + s.DuplicateRetries + s.RejectedConflicts + s.RejectedOversized + s.SaturatedWrites + s.CancelledWrites + s.StorageUnavailableWrites + s.UnknownWrites);
        Assert.AreEqual(2L * (RecordSize + 1), s.AppendedBytes, "bytes include one newline per line");
        Assert.AreEqual(s.AppendedBytes, harness.BytesOnDisk());
        Assert.AreEqual(harness.BytesOnDisk(), s.TotalBytesOnDisk);
        Assert.AreEqual(harness.BytesOnDisk(), s.CurrentFileBytes);
        Assert.AreEqual(1, s.FilesCreated);
        Assert.IsFalse(s.IsDegraded);
    }

    [TestMethod]
    public async Task TheBattery_ReachesEveryOutcomeAWriterWithoutStorageTroubleCanProduce_AndNeverReturnsCommitted()
    {
        WriterUnderTest jsonl = AuditWriterRegistry.All.Single(e => e.ImplementerType == typeof(JsonlAuditWriter));
        using WriterFixture fixture = jsonl.Create();

        IReadOnlyList<BatteryStep> steps = await OutcomeBattery.RunAsync(fixture.Writer);

        CollectionAssert.AreEqual(
            new[]
            {
                AuditReceiptReason.Retained, AuditReceiptReason.DuplicateRetry, AuditReceiptReason.DuplicateRetry, AuditReceiptReason.Conflict,
                AuditReceiptReason.Retained, AuditReceiptReason.Retained, AuditReceiptReason.Retained, AuditReceiptReason.Cancelled,
                AuditReceiptReason.Cancelled, AuditReceiptReason.EventTooLarge,
            },
            steps.Select(s => s.Receipt.Reason).ToArray());
        Assert.IsFalse(steps.Any(s => s.Receipt.Status is AuditReceiptStatus.Committed or AuditReceiptStatus.Unknown));
        Assert.AreEqual(AuditWriterDurability.BestEffortPersistent, fixture.Writer.Durability);
        Assert.IsGreaterThanOrEqualTo(2, ((JsonlAuditWriter)fixture.Writer).GetStatistics().FilesCreated, "the registry's small files make the battery rotate");
    }

    [TestMethod]
    public async Task NoOutcome_OfAnyKindOfWrite_IsEverCommitted_OrIncoherent()
    {
        using FaultInjector faults = new();
        faults.FaultWrite(3, StreamFault.ThrowBeforeWrite);
        faults.FaultWrite(5, StreamFault.PartialWriteThenThrow);
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxEventBytes = OutcomeBattery.RecommendedMaxEventBytes, MaxWaitingWrites = 0 }, faults);

        List<AuditReceipt> receipts = [];
        Web3AuditEvent first = TestEvents.Numbered(1);
        foreach (Web3AuditEvent e in new[] { first, first, TestEvents.Numbered(2), TestEvents.Numbered(3), TestEvents.Numbered(4), OutcomeBattery.OversizedEvent() })
        {
            receipts.Add(await harness.Writer.WriteAsync(e, CancellationToken.None));
        }

        receipts.Add(await harness.Writer.WriteAsync(TestEvents.Numbered(9), new CancellationToken(true)));
        Assert.IsTrue(receipts.Any(r => r.Status == AuditReceiptStatus.Unknown), "the faults produced UNKNOWN receipts");
        foreach (AuditReceipt receipt in receipts)
        {
            Assert.AreNotEqual(AuditReceiptStatus.Committed, receipt.Status);
            Assert.AreEqual(harness.Writer.WriterId, receipt.WriterId);
        }
    }

    [TestMethod]
    public async Task AnOversizedEventWhoseKeyIsInTheWindow_IsAConflict_AsInTheMemoryWriter()
    {
        // The key is looked up first, then the size. A small event with the oversized event's key was written, so the oversized
        // one is a different event for a written key: a conflict, not merely too large.
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxEventBytes = OutcomeBattery.RecommendedMaxEventBytes });
        Web3AuditEvent big = OutcomeBattery.OversizedEvent();
        Web3AuditEvent small = (EventSpec.Decision() with { EventId = big.EventId, Scope = big.Scope }).Build();
        await harness.Writer.WriteAsync(small, CancellationToken.None);

        AuditReceipt receipt = await harness.Writer.WriteAsync(big, CancellationToken.None);
        AuditReceipt unrelated = await harness.Writer.WriteAsync((EventSpec.Decision() with { EventId = "evt-other-big", EvidenceReferences = TestEvents.LongRefs(8) }).Build(), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Failed, receipt.Status);
        Assert.AreEqual(AuditReceiptReason.Conflict, receipt.Reason);
        Assert.AreEqual(AuditReceiptReason.EventTooLarge, unrelated.Reason, "an oversized event with a new key is still too large");
        JsonlAuditWriterStatistics s = harness.Writer.GetStatistics();
        Assert.AreEqual(1, s.RejectedConflicts);
        Assert.AreEqual(1, s.RejectedOversized);
        Assert.HasCount(1, harness.AllLines());
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ADuplicateRetry_AllocatesItsReceiptAndNothingElse()
    {
        // A retry inside the recent-key window writes nothing, so what is left is what the call itself costs.
        using JsonlHarness harness = JsonlHarness.Create();
        Web3AuditEvent entry = TestEvents.Numbered(1);
        Action<int> retry = _ => GC.KeepAlive(harness.Writer.WriteAsync(entry, CancellationToken.None).ResultBlocking());
        Action<int> receipt = _ => GC.KeepAlive(AuditReceipt.ForValidated(AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry, harness.Writer.WriterId, entry));
        for (int i = 0; i < 256; i++)
        {
            retry(i);
            receipt(i);
        }

        long receiptBytes = Allocations.SmallestBatch(receipt);
        long retryBytes = Allocations.SmallestBatch(retry);

        Assert.AreNotEqual(0L, receiptBytes, "the receipt is an object, so the measurement sees allocations");
        Assert.AreEqual(receiptBytes, retryBytes, "a retry allocates one receipt per call: no task and nothing else");
    }
}
