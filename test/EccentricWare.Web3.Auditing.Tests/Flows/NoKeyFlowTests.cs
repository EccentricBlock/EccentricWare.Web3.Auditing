namespace EccentricWare.Web3.Auditing.Tests.Flows;

[TestClass]
public sealed class NoKeyFlowTests
{
    [TestMethod]
    public async Task MatchingApproval_OnABestEffortRoute_IsRetainedAndDispatchedOnce()
    {
        MemoryAuditWriter memory = new();
        SyntheticHost host = new(memory, memory.WriterId, requireDurableEvidence: false);

        HostResult result = await host.HandleAsync(SyntheticAssessment.ExactRequest());

        Assert.IsFalse(result.ActionWithheld);
        Assert.AreEqual(1, host.DispatchCalls);
        Assert.AreEqual(AuditReceiptStatus.Accepted, result.DecisionReceipt.Status);
        Assert.AreEqual(AuditReceiptStatus.Accepted, result.OutcomeReceipt!.Status);

        ImmutableArray<Web3AuditEvent> retained = memory.GetRetainedEvents();
        Assert.HasCount(2, retained);
        Assert.AreEqual(Web3AuditEventKind.Decision, retained[0].Kind);
        Assert.AreEqual(AuditDisposition.Allow, retained[0].Disposition);
        Assert.AreEqual(AuditComparison.Match, retained[0].Comparison);
        Assert.IsFalse(retained[0].ActionWithheld);
        Assert.AreEqual(Web3AuditEventKind.Outcome, retained[1].Kind);
        Assert.AreEqual(AuditObservedOutcome.Succeeded, retained[1].ObservedOutcome);
        Assert.AreEqual(retained[0].EventId, retained[1].ParentEventId, "the outcome is linked to its decision");
        Assert.AreNotEqual(retained[0].EventId, retained[1].EventId, "decision and outcome are never merged");
    }

    [TestMethod]
    public async Task FiniteMismatch_IsDeniedAndWithheld_WithTheEvidenceRetained()
    {
        MemoryAuditWriter memory = new();
        SyntheticHost host = new(memory, memory.WriterId, requireDurableEvidence: false);

        HostResult result = await host.HandleAsync(SyntheticAssessment.OneUnitTooMuch());

        Assert.IsTrue(result.ActionWithheld);
        Assert.AreEqual(0, host.DispatchCalls);
        Assert.IsNull(result.Outcome);
        Web3AuditEvent e = memory.GetRetainedEvents().Single();
        Assert.AreEqual(AuditDisposition.Deny, e.Disposition);
        Assert.AreEqual(AuditComparison.Mismatch, e.Comparison);
        Assert.IsTrue(e.ActionWithheld);
        CollectionAssert.AreEqual(new[] { "AMOUNT_MISMATCH" }, e.FindingCodes.ToArray());
    }

    [TestMethod]
    public async Task FiniteMismatch_StaysWithheld_EvenWhenAuditFails()
    {
        FailingWriter failing = new("audit-down");
        SyntheticHost host = new(failing, "audit-down", requireDurableEvidence: true);

        HostResult result = await host.HandleAsync(SyntheticAssessment.OneUnitTooMuch());

        Assert.IsTrue(result.ActionWithheld);
        Assert.AreEqual(AuditReceiptStatus.Failed, result.DecisionReceipt.Status);
        Assert.AreEqual(0, host.DispatchCalls);
    }

    [TestMethod]
    public async Task MatchingApproval_WhenDurableEvidenceIsRequiredButOnlyMemoryIsAvailable_IsWithheld()
    {
        MemoryAuditWriter memory = new();
        SyntheticHost host = new(memory, memory.WriterId, requireDurableEvidence: true);

        HostResult result = await host.HandleAsync(SyntheticAssessment.ExactRequest());

        Assert.IsTrue(result.ActionWithheld, "ACCEPTED is not COMMITTED, so the host withholds");
        Assert.AreEqual(0, host.DispatchCalls, "no fake invocation");
        Assert.AreEqual(AuditReceiptStatus.Accepted, result.DecisionReceipt.Status);
        Assert.AreNotEqual(AuditReceiptStatus.Committed, result.DecisionReceipt.Status);

        // The decision stays an ALLOW; the late withholding is a separate, linked outcome event.
        ImmutableArray<Web3AuditEvent> retained = memory.GetRetainedEvents();
        Assert.HasCount(2, retained);
        Assert.AreEqual(AuditDisposition.Allow, retained[0].Disposition);
        Assert.AreEqual(AuditObservedOutcome.NotDispatched, retained[1].ObservedOutcome);
        Assert.AreEqual(retained[0].EventId, retained[1].ParentEventId);
        CollectionAssert.AreEqual(new[] { "AUDIT_NOT_COMMITTED" }, retained[1].GapCodes.ToArray());
    }

    [TestMethod]
    public async Task MatchingApproval_WithAnAuthoritativeCommittedReceipt_IsDispatchedOnce()
    {
        StubDurableWriter durable = new("durable-1");
        SyntheticHost host = new(durable, "durable-1", requireDurableEvidence: true);

        HostResult result = await host.HandleAsync(SyntheticAssessment.ExactRequest());

        Assert.IsFalse(result.ActionWithheld);
        Assert.AreEqual(1, host.DispatchCalls);
        Assert.AreEqual(AuditReceiptStatus.Committed, result.DecisionReceipt.Status);
    }

    [TestMethod]
    public async Task ACommittedReceiptFromAMirrorOrForAnotherItem_DoesNotSatisfyTheGate()
    {
        SyntheticHost mirror = new(new StubDurableWriter("mirror-1"), "durable-1", requireDurableEvidence: true);
        SyntheticHost wrongItem = new(new WrongItemWriter("durable-1"), "durable-1", requireDurableEvidence: true);

        HostResult fromMirror = await mirror.HandleAsync(SyntheticAssessment.ExactRequest());
        HostResult forOtherItem = await wrongItem.HandleAsync(SyntheticAssessment.ExactRequest());

        Assert.IsTrue(fromMirror.ActionWithheld);
        Assert.IsTrue(forOtherItem.ActionWithheld);
        Assert.AreEqual(0, mirror.DispatchCalls);
        Assert.AreEqual(0, wrongItem.DispatchCalls);
    }

    [TestMethod]
    public async Task RepeatedClientRpcId_AcrossRequests_ProducesDistinctAuditRecords()
    {
        MemoryAuditWriter memory = new();
        SyntheticHost host = new(memory, memory.WriterId, requireDurableEvidence: false);

        await host.HandleAsync(SyntheticAssessment.ExactRequest(clientRpcId: 1));
        await host.HandleAsync(SyntheticAssessment.OneUnitTooMuch(clientRpcId: 1));
        await host.HandleAsync(SyntheticAssessment.ExactRequest(clientRpcId: 1), scope: "tenant-b");

        ImmutableArray<Web3AuditEvent> retained = memory.GetRetainedEvents();
        Assert.HasCount(5, retained); // two decisions plus one outcome in tenant-a, one decision plus one outcome in tenant-b
        Assert.AreEqual(retained.Length, retained.Select(e => (e.Scope, e.EventId)).Distinct().Count());
        Assert.IsTrue(retained.All(e => e.EventId.StartsWith("decision-", StringComparison.Ordinal) || e.EventId.StartsWith("outcome-", StringComparison.Ordinal)));
        Assert.AreEqual(0, memory.GetStatistics().DuplicateRetries);
    }
}
