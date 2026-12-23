namespace EccentricWare.Web3.Auditing.Tests.Documentation;

/// <summary>
/// Every C# block in the documentation is copied from a region here, so it compiles and runs. DocumentationTests fails if a
/// block drifts from its region. A region is <c>#region sample:name</c> to <c>#endregion</c>. Edit the sample here first.
/// </summary>
internal static class DocSamples
{
    #region sample:quick-start
    public static async Task<AuditReceipt> RecordADeniedRequestAsync(MemoryAuditWriter writer)
    {
        // Build the event once and keep it. To retry, send this same object again: an event rebuilt
        // with a fresh timestamp is different content, and the writer rejects it as a conflict.
        Web3AuditEvent decision = new(
            Web3AuditEventKind.Decision,
            scope: "tenant-a",
            producer: "chaindall.host",
            eventId: "evt-0001",
            operationId: "op-0001",
            itemOrdinal: 0,
            attemptId: "attempt-1",
            observedAt: DateTimeOffset.UtcNow,
            disposition: AuditDisposition.Deny,
            comparison: AuditComparison.Mismatch,
            actionWithheld: true,
            requestReference: "req:0001",
            findingCodes: ["AMOUNT_MISMATCH"]);

        AuditReceipt receipt = await writer.WriteAsync(decision, CancellationToken.None);

        // A memory writer answers ACCEPTED (retained) or FAILED for this append, never COMMITTED.
        return receipt;
    }
    #endregion

    #region sample:verification-event
    public static Web3AuditEvent StandaloneVerification() => new(
        Web3AuditEventKind.Verification,
        scope: "tenant-a",
        producer: "security.engine",
        eventId: "evt-verify-0001",
        operationId: "op-0001",
        itemOrdinal: 0,
        attemptId: "attempt-1",
        observedAt: DateTimeOffset.UtcNow,
        comparison: AuditComparison.Incomplete,
        expectationLink: AuditExpectationLink.SuppliedIncomplete,
        requestReference: "req:0001",
        findingCodes: ["TX-01"],
        gapCodes: ["PRIOR_ALLOWANCE_MISSING"],
        evidenceReferences: ["evidence:capture-17"]);
    #endregion

    #region sample:decision-and-outcome
    public static (Web3AuditEvent Decision, Web3AuditEvent Outcome) PlannedDispatch()
    {
        Web3AuditEvent decision = new(
            Web3AuditEventKind.Decision,
            scope: "tenant-a",
            producer: "chaindall.host",
            eventId: "evt-0002",
            operationId: "op-0002",
            itemOrdinal: 0,
            attemptId: "attempt-1",
            observedAt: DateTimeOffset.UtcNow,
            disposition: AuditDisposition.Allow,
            comparison: AuditComparison.Match,
            expectationLink: AuditExpectationLink.Linked,
            requestReference: "req:0002",
            expectationReference: "order:77",
            policyReference: "policy:pilot-1",
            factsReference: "facts:rev-12");

        // The outcome is its own event, linked to the decision. Never merge the two across a side effect.
        Web3AuditEvent outcome = new(
            Web3AuditEventKind.Outcome,
            scope: "tenant-a",
            producer: "chaindall.host",
            eventId: "evt-0003",
            operationId: "op-0002",
            itemOrdinal: 0,
            attemptId: "attempt-1",
            observedAt: DateTimeOffset.UtcNow,
            parentEventId: decision.EventId,
            observedOutcome: AuditObservedOutcome.Succeeded,
            requestReference: "req:0002");

        return (decision, outcome);
    }
    #endregion

    #region sample:writer-options
    public static MemoryAuditWriter SmallWriterForATest() => new(new MemoryAuditWriterOptions
    {
        MaxEventBytes = 1024,
        MaxEvents = 8,
        MaxTotalBytes = 4096,
        WriterId = "memory:test",
    });
    #endregion

    #region sample:inspect
    public static (ImmutableArray<Web3AuditEvent> Events, MemoryAuditWriterStatistics Statistics) Inspect(MemoryAuditWriter writer)
    {
        // Both are immutable copies. Events are immutable, so keeping the snapshot is safe.
        ImmutableArray<Web3AuditEvent> retained = writer.GetRetainedEvents();
        MemoryAuditWriterStatistics statistics = writer.GetStatistics();

        // Retained and lost evidence always balance.
        long evicted = statistics.AcceptedEvents - statistics.RetainedEvents;
        if (evicted != statistics.EvictedEvents)
        {
            throw new InvalidOperationException("The counters do not balance.");
        }

        return (retained, statistics);
    }
    #endregion

    #region sample:encoded-size
    public static int EncodedSizeOf(Web3AuditEvent entry)
    {
        // Canonical UTF-8 bytes of the compact JSON record. One pass, nothing is serialised. Not managed memory.
        return entry.GetCanonicalEncodedSize();
    }
    #endregion

    #region sample:handle-receipt
    public static string Describe(AuditReceipt receipt)
    {
        return receipt.Reason switch
        {
            AuditReceiptReason.Retained => "retained in memory (volatile)",
            AuditReceiptReason.DuplicateRetry => "identical event already retained; nothing added",
            AuditReceiptReason.Conflict => "a different event owns this scope and event ID; fix the caller",
            AuditReceiptReason.EventTooLarge => "larger than the per-event limit; nothing was stored or evicted",
            AuditReceiptReason.Cancelled => "cancelled before retention; nothing was stored",
            _ => "other writer-specific reason",
        };
    }
    #endregion

    #region sample:durable-gate
    public static bool MayDispatch(AuditReceipt receipt, string authoritativeWriterId, Web3AuditEvent decision)
    {
        // Only a COMMITTED receipt, from the authoritative writer, for this exact scope and event ID, counts.
        // A memory writer never satisfies this, so a route that needs durable evidence withholds the action.
        return receipt.Status == AuditReceiptStatus.Committed
            && receipt.IsBoundTo(authoritativeWriterId, decision);
    }
    #endregion

    #region sample:reject-invalid
    public static bool TryBuildVerification(string scope, string eventId, out Web3AuditEvent? entry)
    {
        try
        {
            entry = new Web3AuditEvent(
                Web3AuditEventKind.Verification,
                scope,
                "security.engine",
                eventId,
                "op-0003",
                0,
                "attempt-1",
                DateTimeOffset.UtcNow);
            return true;
        }
        catch (ArgumentException)
        {
            // Nothing was created. The rejected value is not in the exception message.
            entry = null;
            return false;
        }
    }
    #endregion
}
