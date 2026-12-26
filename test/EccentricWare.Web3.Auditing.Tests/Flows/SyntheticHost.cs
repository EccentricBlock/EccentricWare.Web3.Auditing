namespace EccentricWare.Web3.Auditing.Tests.Flows;

/// <summary>
/// A synthetic, already-evaluated assessment. It stands in for the output of a future Security engine so the audit
/// contract can be exercised with no keys, no network and no policy engine. Nothing here decides anything: the
/// disposition and comparison are given, taken from the pilot examples in the design (an exact request, a one-unit overrun, a missing order).
/// </summary>
internal sealed record SyntheticAssessment(
    long ClientRpcId,
    AuditComparison Comparison,
    AuditDisposition Disposition,
    string[] FindingCodes,
    string[] GapCodes)
{
    /// <summary>Exact request against an exact expectation: MATCH, ALLOW.</summary>
    public static SyntheticAssessment ExactRequest(long clientRpcId = 1) =>
        new(clientRpcId, AuditComparison.Match, AuditDisposition.Allow, [], []);

    /// <summary>One unit too much: MISMATCH, DENY. A finite overrun, not TX-01.</summary>
    public static SyntheticAssessment OneUnitTooMuch(long clientRpcId = 1) =>
        new(clientRpcId, AuditComparison.Mismatch, AuditDisposition.Deny, ["AMOUNT_MISMATCH"], []);

    /// <summary>A required fact is missing, so no decision could be made: INCOMPLETE, UNKNOWN. It must stay withheld.</summary>
    public static SyntheticAssessment MissingEvidence(long clientRpcId = 1) =>
        new(clientRpcId, AuditComparison.Incomplete, AuditDisposition.Unknown, [], ["PRIOR_ALLOWANCE_MISSING"]);
}

/// <summary>What the synthetic host did with one assessment. <see cref="Number"/> is the host's own event number, which a retry reuses. <see cref="Attempt"/> is 0 for the first attempt and one more for each retry.</summary>
internal sealed record HostResult(bool ActionWithheld, AuditReceipt DecisionReceipt, AuditReceipt? OutcomeReceipt, Web3AuditEvent Decision, Web3AuditEvent? Outcome, int Number = 0, int Attempt = 0);

/// <summary>
/// A tiny stand-in for the host's decision and dispatch gate. It maps a synthetic assessment to audit events and decides
/// whether to withhold. It is not a policy engine: it never evaluates a rule.
/// </summary>
internal sealed class SyntheticHost(IAuditWriter writer, string authoritativeWriterId, bool requireDurableEvidence)
{
    private int _eventCounter;

    /// <summary>How many times the synthetic downstream was called. A withheld action must leave this unchanged.</summary>
    public int DispatchCalls { get; private set; }

    public Task<HostResult> HandleAsync(SyntheticAssessment assessment, string scope = "tenant-a") =>
        RunAsync(assessment, scope, Interlocked.Increment(ref _eventCounter), outcomeSuffix: string.Empty, attempt: 0);

    /// <summary>
    /// Handles the same assessment again after a receipt that did not open the gate. The decision is rebuilt with the same key and
    /// the same content, so a writer recognises it as the retry it is. The outcome events get their own IDs, one per attempt,
    /// because an earlier attempt may already have written one (a late withholding) and a different outcome under the same ID is a
    /// conflict. Pass the result of the latest attempt as <paramref name="previous"/>.
    /// </summary>
    public Task<HostResult> RetryAsync(SyntheticAssessment assessment, HostResult previous, string scope = "tenant-a")
    {
        int attempt = previous.Attempt + 1;
        return RunAsync(assessment, scope, previous.Number, outcomeSuffix: $"-retry{attempt}", attempt);
    }

    private async Task<HostResult> RunAsync(SyntheticAssessment assessment, string scope, int n, string outcomeSuffix, int attempt)
    {
        // The host mints the audit key. The client's RPC ID is only ever a reference inside the request evidence.
        string decisionId = $"decision-{n:D4}";
        bool withheld = assessment.Disposition != AuditDisposition.Allow;
        Web3AuditEvent decision = new(
            Web3AuditEventKind.Decision,
            scope,
            "synthetic.host",
            decisionId,
            $"op-{n:D4}",
            0,
            "attempt-1",
            EventSpec.Observed,
            disposition: assessment.Disposition,
            comparison: assessment.Comparison,
            actionWithheld: withheld,
            expectationLink: AuditExpectationLink.Linked,
            requestReference: $"req:{n:D4}-rpcid-{assessment.ClientRpcId}",
            policyReference: "policy:pilot-1",
            findingCodes: assessment.FindingCodes,
            gapCodes: assessment.GapCodes);

        AuditReceipt decisionReceipt = await writer.WriteAsync(decision, CancellationToken.None);

        if (withheld)
        {
            // Denied, unknown or incomplete: stays withheld even if audit failed. No outcome event, nothing dispatched.
            return new HostResult(true, decisionReceipt, null, decision, null, n, attempt);
        }

        bool durable = decisionReceipt.IsCommittedFor(authoritativeWriterId, decision);
        if (requireDurableEvidence && !durable)
        {
            Web3AuditEvent late = new(
                Web3AuditEventKind.Outcome,
                scope,
                "synthetic.host",
                $"outcome-{n:D4}{outcomeSuffix}",
                decision.OperationId,
                0,
                "attempt-1",
                EventSpec.Observed.AddMilliseconds(5),
                parentEventId: decisionId,
                observedOutcome: AuditObservedOutcome.NotDispatched,
                requestReference: decision.RequestReference,
                gapCodes: ["AUDIT_NOT_COMMITTED"]);
            AuditReceipt lateReceipt = await writer.WriteAsync(late, CancellationToken.None);
            return new HostResult(true, decisionReceipt, lateReceipt, decision, late, n, attempt);
        }

        DispatchCalls++;
        Web3AuditEvent outcome = new(
            Web3AuditEventKind.Outcome,
            scope,
            "synthetic.host",
            $"outcome-{n:D4}{outcomeSuffix}",
            decision.OperationId,
            0,
            "attempt-1",
            EventSpec.Observed.AddMilliseconds(5),
            parentEventId: decisionId,
            observedOutcome: AuditObservedOutcome.Succeeded,
            requestReference: decision.RequestReference);
        AuditReceipt outcomeReceipt = await writer.WriteAsync(outcome, CancellationToken.None);
        return new HostResult(false, decisionReceipt, outcomeReceipt, decision, outcome, n, attempt);
    }
}

/// <summary>A stand-in for a future durable writer: it issues COMMITTED receipts bound to its own identity and reports that it is durable.</summary>
internal sealed class StubDurableWriter(string writerId) : IAuditWriter
{
    public string? WriterId => writerId;

    public AuditWriterDurability Durability => AuditWriterDurability.Durable;

    public ValueTask<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken) =>
        ValueTask.FromResult(new AuditReceipt(AuditReceiptStatus.Committed, AuditReceiptReason.Retained, writerId, entry));
}

/// <summary>A writer that always fails: the audit-unavailable case.</summary>
internal sealed class FailingWriter(string writerId) : IAuditWriter
{
    public ValueTask<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken) =>
        ValueTask.FromResult(new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.None, writerId, entry));
}

/// <summary>A writer that wrongly forwards another event's receipt: a stale or mismatched acknowledgement.</summary>
internal sealed class WrongItemWriter(string writerId) : IAuditWriter
{
    public ValueTask<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken) =>
        ValueTask.FromResult(new AuditReceipt(AuditReceiptStatus.Committed, AuditReceiptReason.Retained, writerId, TestEvents.Decision("some-other-event", entry.Scope)));
}
