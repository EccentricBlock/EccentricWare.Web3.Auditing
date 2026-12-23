namespace EccentricWare.Web3.Auditing.Tests.Events;

[TestClass]
public sealed class Web3AuditEventValidTests
{
    [TestMethod]
    public void Verification_WithFindingsAndGaps_KeepsEveryField()
    {
        Web3AuditEvent e = (EventSpec.Verification() with
        {
            Comparison = AuditComparison.Incomplete,
            FindingCodes = ["TX-01", "unknownToken"],
            GapCodes = ["PRIOR_ALLOWANCE_MISSING"],
            EvidenceReferences = ["evidence:cap-17", "evidence:cap-18"],
            ItemOrdinal = 3,
        }).Build();

        Assert.AreEqual(Web3AuditEventKind.Verification, e.Kind);
        Assert.AreEqual(1, e.SchemaVersion);
        Assert.AreEqual("tenant-a", e.Scope);
        Assert.AreEqual("security.engine", e.Producer);
        Assert.AreEqual("evt-verify-1", e.EventId);
        Assert.AreEqual("op-0001", e.OperationId);
        Assert.AreEqual(3, e.ItemOrdinal);
        Assert.AreEqual("attempt-1", e.AttemptId);
        Assert.AreEqual(AuditDisposition.None, e.Disposition);
        Assert.AreEqual(AuditComparison.Incomplete, e.Comparison);
        CollectionAssert.AreEqual(new[] { "TX-01", "unknownToken" }, e.FindingCodes.ToArray());
        CollectionAssert.AreEqual(new[] { "PRIOR_ALLOWANCE_MISSING" }, e.GapCodes.ToArray());
        CollectionAssert.AreEqual(new[] { "evidence:cap-17", "evidence:cap-18" }, e.EvidenceReferences.ToArray());
    }

    [TestMethod]
    public void Verification_WithNotRunDisposition_IsAllowed()
    {
        Web3AuditEvent e = (EventSpec.Verification() with { Disposition = AuditDisposition.NotRun }).Build();

        Assert.AreEqual(AuditDisposition.NotRun, e.Disposition);
    }

    [TestMethod]
    [DataRow(AuditDisposition.Allow)]
    [DataRow(AuditDisposition.Deny)]
    [DataRow(AuditDisposition.Review)]
    [DataRow(AuditDisposition.Unknown)]
    [DataRow(AuditDisposition.NotRun)]
    public void Decision_AcceptsEveryDisposition(AuditDisposition disposition)
    {
        Web3AuditEvent e = (EventSpec.Decision() with { Disposition = disposition }).Build();

        Assert.AreEqual(disposition, e.Disposition);
        Assert.AreEqual("policy:pilot-1", e.PolicyReference);
        Assert.AreEqual("facts:rev-12", e.FactsReference);
        Assert.AreEqual("engine:0.1", e.EngineReference);
        Assert.AreEqual("pack:erc20", e.PackReference);
        Assert.AreEqual("order:77", e.ExpectationReference);
        Assert.AreEqual("req:9f2c", e.RequestReference);
        Assert.AreEqual(AuditExpectationLink.Linked, e.ExpectationLink);
    }

    [TestMethod]
    public void Decision_Withheld_RecordsTheFlag()
    {
        Web3AuditEvent e = (EventSpec.Decision() with { ActionWithheld = true }).Build();

        Assert.IsTrue(e.ActionWithheld);
    }

    [TestMethod]
    [DataRow(AuditExpectationLink.Linked)]
    [DataRow(AuditExpectationLink.Missing)]
    [DataRow(AuditExpectationLink.SuppliedIncomplete)]
    [DataRow(AuditExpectationLink.OptionalAbsent)]
    [DataRow(AuditExpectationLink.Unspecified)]
    public void Decision_ExpectationLinkStatuses_AreDistinct(AuditExpectationLink link)
    {
        Web3AuditEvent e = (EventSpec.Decision() with { ExpectationLink = link }).Build();

        Assert.AreEqual(link, e.ExpectationLink);
    }

    [TestMethod]
    [DataRow(AuditObservedOutcome.NotDispatched)]
    [DataRow(AuditObservedOutcome.Succeeded)]
    [DataRow(AuditObservedOutcome.Failed)]
    [DataRow(AuditObservedOutcome.Unknown)]
    public void Outcome_LinkedToItsDecision_AcceptsEveryObservedOutcome(AuditObservedOutcome outcome)
    {
        Web3AuditEvent decision = EventSpec.Decision().Build();
        Web3AuditEvent e = (EventSpec.Outcome(decision.EventId) with { ObservedOutcome = outcome }).Build();

        Assert.AreEqual(Web3AuditEventKind.Outcome, e.Kind);
        Assert.AreEqual(decision.EventId, e.ParentEventId);
        Assert.AreEqual(outcome, e.ObservedOutcome);
        Assert.AreEqual(decision.Scope, e.Scope);
    }

    [TestMethod]
    public void Outcome_MayCarryRequestReferenceGapsAndEvidence()
    {
        Web3AuditEvent e = (EventSpec.Outcome() with
        {
            GapCodes = ["OUTCOME_UNCONFIRMED"],
            EvidenceReferences = ["evidence:dispatch-log-4"],
        }).Build();

        Assert.AreEqual("req:9f2c", e.RequestReference);
        Assert.HasCount(1, e.GapCodes);
    }

    [TestMethod]
    public void NonOutcomeEvents_MayLinkToAParent()
    {
        Web3AuditEvent e = (EventSpec.Decision() with { ParentEventId = "evt-verify-1" }).Build();

        Assert.AreEqual("evt-verify-1", e.ParentEventId);
    }

    [TestMethod]
    public void DefaultCodeLists_AreEmptyNotDefault()
    {
        Web3AuditEvent e = EventSpec.Decision().Build();

        Assert.IsFalse(e.FindingCodes.IsDefault);
        Assert.IsFalse(e.GapCodes.IsDefault);
        Assert.IsFalse(e.EvidenceReferences.IsDefault);
        Assert.IsEmpty(e.FindingCodes);
    }

    [TestMethod]
    public void ObservedAt_IsNormalisedToUtcAndTruncatedToMilliseconds()
    {
        DateTimeOffset local = new(2026, 12, 23, 12, 30, 15, 123, TimeSpan.FromHours(2)) { };
        DateTimeOffset withTicks = local.AddTicks(4567); // 0.4567 ms past the millisecond

        Web3AuditEvent e = (EventSpec.Decision() with { ObservedAt = withTicks }).Build();

        Assert.AreEqual(TimeSpan.Zero, e.ObservedAt.Offset);
        Assert.AreEqual(EventSpec.Observed, e.ObservedAt);
    }

    [TestMethod]
    public void ObservedAt_AtTheUnixEpoch_IsAccepted()
    {
        Web3AuditEvent e = (EventSpec.Decision() with { ObservedAt = DateTimeOffset.UnixEpoch }).Build();

        Assert.AreEqual(DateTimeOffset.UnixEpoch, e.ObservedAt);
    }

    [TestMethod]
    public void RepeatedClientRpcId_DoesNotAffectTheAuditKey()
    {
        // The event has no client RPC ID field. Two requests that reuse the same client ID get distinct host-minted keys.
        const int ClientRpcId = 1;
        Web3AuditEvent first = (EventSpec.Decision() with { EventId = "evt-a1", RequestReference = $"req:a1-{ClientRpcId}" }).Build();
        Web3AuditEvent second = (EventSpec.Decision() with { EventId = "evt-a2", RequestReference = $"req:a2-{ClientRpcId}" }).Build();

        Assert.AreNotEqual(first.EventId, second.EventId);
        Assert.IsFalse(first.Equals(second));
        Assert.IsFalse(typeof(Web3AuditEvent).GetProperties().Any(p => p.Name.Contains("Rpc", StringComparison.OrdinalIgnoreCase)));
    }
}
