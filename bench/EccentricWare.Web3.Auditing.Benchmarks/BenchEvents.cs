using EccentricWare.Web3.Auditing;

namespace EccentricWare.Web3.Auditing.Benchmarks;

internal static class BenchEvents
{
    private static readonly DateTimeOffset Observed = new(2026, 12, 23, 10, 30, 15, 123, TimeSpan.Zero);

    /// <summary>A representative decision: two findings, one gap, two evidence references, every decision input.</summary>
    internal static Web3AuditEvent Create(int n) => Create("tenant-a", $"evt-{n:D8}", $"op-{n:D8}", 0, Observed, n);

    /// <summary>The same decision under the identity and time given, for a table that is read back.</summary>
    internal static Web3AuditEvent Create(string scope, string eventId, string operationId, int itemOrdinal, DateTimeOffset observedAt, int n) => new(
        Web3AuditEventKind.Decision,
        scope,
        "security.engine",
        eventId,
        operationId,
        itemOrdinal,
        "attempt-1",
        observedAt,
        disposition: AuditDisposition.Deny,
        comparison: AuditComparison.Mismatch,
        actionWithheld: true,
        expectationLink: AuditExpectationLink.Linked,
        requestReference: $"req:{n:D8}",
        expectationReference: "order:77",
        policyReference: "policy:pilot-1",
        factsReference: "facts:rev-12",
        engineReference: "engine:0.1",
        packReference: "pack:erc20",
        findingCodes: ["AMOUNT_MISMATCH", "TX-01"],
        gapCodes: ["PRIOR_ALLOWANCE_MISSING"],
        evidenceReferences: ["evidence:capture-17", "evidence:facts-12"]);

    internal static MemoryAuditWriter Writer(int maxEventBytes, int maxEvents, int maxTotalBytes) =>
        new(new MemoryAuditWriterOptions { MaxEventBytes = maxEventBytes, MaxEvents = maxEvents, MaxTotalBytes = maxTotalBytes });
}
