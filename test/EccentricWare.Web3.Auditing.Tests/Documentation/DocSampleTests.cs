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
        Assert.AreEqual(2, statistics.AcceptedEvents);
        Assert.AreEqual(decision.GetCanonicalEncodedSize(), DocSamples.EncodedSizeOf(decision));
    }

    [TestMethod]
    public async Task ReceiptSamples_DescribeEveryReasonAndGateOnCommittedOnly()
    {
        MemoryAuditWriter writer = DocSamples.SmallWriterForATest();
        (Web3AuditEvent decision, _) = DocSamples.PlannedDispatch();
        AuditReceipt retained = await writer.WriteAsync(decision, CancellationToken.None);
        AuditReceipt duplicate = await writer.WriteAsync(decision, CancellationToken.None);
        AuditReceipt cancelled = await writer.WriteAsync(decision, new CancellationToken(true));

        Assert.StartsWith("retained", DocSamples.Describe(retained));
        Assert.StartsWith("identical", DocSamples.Describe(duplicate));
        Assert.StartsWith("cancelled", DocSamples.Describe(cancelled));
        Assert.IsFalse(DocSamples.MayDispatch(retained, writer.WriterId, decision), "ACCEPTED never passes the durable gate");

        AuditReceipt committed = new(AuditReceiptStatus.Committed, AuditReceiptReason.Retained, "durable-1", decision.Scope, decision.EventId);
        Assert.IsTrue(DocSamples.MayDispatch(committed, "durable-1", decision));
        Assert.IsFalse(DocSamples.MayDispatch(committed, "mirror-1", decision));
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
