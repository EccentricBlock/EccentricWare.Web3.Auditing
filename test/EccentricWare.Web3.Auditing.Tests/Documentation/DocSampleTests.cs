namespace EccentricWare.Web3.Auditing.Tests.Documentation;

/// <summary>Runs the documentation samples, so a sample that compiles but misbehaves still fails.</summary>
[TestClass]
public sealed class DocSampleTests
{
    [TestMethod]
    public async Task QuickStart_RetainsTheDeniedRequestAsAccepted()
    {
        MemoryAuditWriter writer = new();

        AuditReceipt receipt = await DocSamples.RecordADeniedRequestAsync(writer);

        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status);
        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
        Assert.IsTrue(writer.GetRetainedEvents().Single().ActionWithheld);
    }

    [TestMethod]
    public void VerificationAndPlannedDispatchSamples_BuildValidEvents()
    {
        Web3AuditEvent verification = DocSamples.StandaloneVerification();
        (Web3AuditEvent decision, Web3AuditEvent outcome) = DocSamples.PlannedDispatch();

        Assert.AreEqual(Web3AuditEventKind.Verification, verification.Kind);
        Assert.AreEqual(decision.EventId, outcome.ParentEventId);
        Assert.AreEqual(AuditObservedOutcome.Succeeded, outcome.ObservedOutcome);
    }

    [TestMethod]
    public async Task OptionsInspectAndSizeSamples_Work()
    {
        MemoryAuditWriter writer = DocSamples.SmallWriterForATest();
        Assert.AreEqual("memory:test", writer.WriterId);
        (Web3AuditEvent decision, Web3AuditEvent outcome) = DocSamples.PlannedDispatch();
        await writer.WriteAsync(decision, CancellationToken.None);
        await writer.WriteAsync(outcome, CancellationToken.None);

        (ImmutableArray<Web3AuditEvent> events, MemoryAuditWriterStatistics statistics) = DocSamples.Inspect(writer);

        Assert.HasCount(2, events);
        Assert.AreEqual(2, statistics.AppendedEvents);
        Assert.AreEqual(decision.GetCanonicalEncodedSize(), DocSamples.EncodedSizeOf(decision));
    }

    [TestMethod]
    public async Task ReceiptSamples_DescribeEveryOutcomeAndGateOnCommittedOnly()
    {
        MemoryAuditWriter writer = DocSamples.SmallWriterForATest();
        (Web3AuditEvent decision, _) = DocSamples.PlannedDispatch();
        AuditReceipt retained = await writer.WriteAsync(decision, CancellationToken.None);
        AuditReceipt duplicate = await writer.WriteAsync(decision, CancellationToken.None);
        AuditReceipt cancelled = await writer.WriteAsync(decision, new CancellationToken(true));
        Web3AuditEvent conflicting = (EventSpec.Decision() with { EventId = decision.EventId, Scope = decision.Scope, OperationId = decision.OperationId, Disposition = AuditDisposition.Deny }).Build();
        AuditReceipt conflict = await writer.WriteAsync(conflicting, CancellationToken.None);

        Assert.StartsWith("held by a volatile", DocSamples.Describe(retained, writer.WriterId, decision));
        Assert.StartsWith("an identical event", DocSamples.Describe(duplicate, writer.WriterId, decision));
        Assert.StartsWith("cancelled", DocSamples.Describe(cancelled, writer.WriterId, decision));
        Assert.StartsWith("a different event", DocSamples.Describe(conflict, writer.WriterId, conflicting));
        Assert.StartsWith("not a receipt", DocSamples.Describe(retained, "other-writer", decision), "wrong writer identity");
        Assert.IsFalse(DocSamples.MayDispatch(retained, writer.WriterId, decision), "ACCEPTED never passes the durable gate");

        AuditReceipt committed = new(AuditReceiptStatus.Committed, AuditReceiptReason.Retained, "durable-1", decision);
        Assert.IsTrue(DocSamples.MayDispatch(committed, "durable-1", decision));
        Assert.IsFalse(DocSamples.MayDispatch(committed, "mirror-1", decision));
        Assert.AreEqual("durably committed", DocSamples.Describe(committed, "durable-1", decision));

        AuditReceipt unknown = new(AuditReceiptStatus.Unknown, AuditReceiptReason.None, "durable-1", decision);
        Assert.StartsWith("ambiguous", DocSamples.Describe(unknown, "durable-1", decision));
    }

    [TestMethod]
    public async Task FakeDurableWriterSample_GivesAGateTestACommittedReceipt()
    {
        DocSamples.FakeDurableWriter durable = new("durable-1");
        (Web3AuditEvent decision, _) = DocSamples.PlannedDispatch();

        AuditReceipt receipt = await durable.WriteAsync(decision, CancellationToken.None);

        Assert.IsTrue(DocSamples.MayDispatch(receipt, "durable-1", decision));
    }

    [TestMethod]
    public async Task WriterSkeletonSample_IsIdempotentAndDetectsConflicts()
    {
        DocSamples.SketchWriter writer = new("sketch-1");
        (Web3AuditEvent decision, _) = DocSamples.PlannedDispatch();
        Web3AuditEvent conflicting = (EventSpec.Decision() with { EventId = decision.EventId, Scope = decision.Scope, OperationId = decision.OperationId, Disposition = AuditDisposition.Deny }).Build();

        AuditReceipt first = await writer.WriteAsync(decision, CancellationToken.None);
        AuditReceipt retry = await writer.WriteAsync(decision, CancellationToken.None);
        AuditReceipt clash = await writer.WriteAsync(conflicting, CancellationToken.None);
        AuditReceipt cancelled = await writer.WriteAsync(TestEvents.Decision("evt-new"), new CancellationToken(true));

        Assert.IsTrue(first.IsCommittedFor("sketch-1", decision));
        Assert.AreEqual(AuditReceiptReason.DuplicateRetry, retry.Reason);
        Assert.IsTrue(retry.IsCommittedFor("sketch-1", decision));
        Assert.AreEqual(AuditReceiptReason.Conflict, clash.Reason);
        Assert.IsFalse(clash.IsCommittedFor("sketch-1", conflicting));
        Assert.AreEqual(AuditReceiptReason.Cancelled, cancelled.Reason);
    }

    [TestMethod]
    public void RejectInvalidSample_ReturnsFalseWithoutLeakingTheValue()
    {
        Assert.IsTrue(DocSamples.TryBuildVerification("tenant-a", "evt-9", out Web3AuditEvent? ok));
        Assert.IsNotNull(ok);
        Assert.IsFalse(DocSamples.TryBuildVerification("tenant-a", "evt 9", out Web3AuditEvent? bad));
        Assert.IsNull(bad);
    }
}
