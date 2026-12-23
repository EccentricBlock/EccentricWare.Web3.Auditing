namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>A mutable recipe for a <see cref="Web3AuditEvent"/>, so a test can change one field with <c>with</c>.</summary>
internal sealed record EventSpec
{
    internal static readonly DateTimeOffset Observed = new(2026, 12, 23, 10, 30, 15, 123, TimeSpan.Zero);

    public Web3AuditEventKind Kind { get; init; } = Web3AuditEventKind.Decision;
    public string? Scope { get; init; } = "tenant-a";
    public string? Producer { get; init; } = "security.engine";
    public string? EventId { get; init; } = "evt-0001";
    public string? OperationId { get; init; } = "op-0001";
    public int ItemOrdinal { get; init; }
    public string? AttemptId { get; init; } = "attempt-1";
    public DateTimeOffset ObservedAt { get; init; } = Observed;
    public string? ParentEventId { get; init; }
    public AuditDisposition Disposition { get; init; } = AuditDisposition.Allow;
    public AuditComparison Comparison { get; init; } = AuditComparison.Match;
    public bool ActionWithheld { get; init; }
    public AuditObservedOutcome ObservedOutcome { get; init; }
    public AuditExpectationLink ExpectationLink { get; init; } = AuditExpectationLink.Linked;
    public string? RequestReference { get; init; } = "req:9f2c";
    public string? ExpectationReference { get; init; } = "order:77";
    public string? PolicyReference { get; init; } = "policy:pilot-1";
    public string? FactsReference { get; init; } = "facts:rev-12";
    public string? EngineReference { get; init; } = "engine:0.1";
    public string? PackReference { get; init; } = "pack:erc20";
    public string[] FindingCodes { get; init; } = [];
    public string[] GapCodes { get; init; } = [];
    public string[] EvidenceReferences { get; init; } = [];

    /// <summary>The smallest valid event: one-character identifiers, time zero, nothing optional. Its canonical size is 128 bytes.</summary>
    public static EventSpec Smallest() => new()
    {
        Kind = Web3AuditEventKind.Verification,
        Scope = "s",
        Producer = "p",
        EventId = "e",
        OperationId = "o",
        AttemptId = "a",
        ObservedAt = DateTimeOffset.UnixEpoch,
        Disposition = AuditDisposition.None,
        Comparison = AuditComparison.None,
        ExpectationLink = AuditExpectationLink.Unspecified,
        RequestReference = null,
        ExpectationReference = null,
        PolicyReference = null,
        FactsReference = null,
        EngineReference = null,
        PackReference = null,
    };

    /// <summary>A complete, valid verification event.</summary>
    public static EventSpec Verification() => new()
    {
        Kind = Web3AuditEventKind.Verification,
        EventId = "evt-verify-1",
        Disposition = AuditDisposition.None,
    };

    /// <summary>A complete, valid decision event.</summary>
    public static EventSpec Decision() => new();

    /// <summary>A valid outcome event linked to <paramref name="parentEventId"/>.</summary>
    public static EventSpec Outcome(string parentEventId = "evt-0001") => new()
    {
        Kind = Web3AuditEventKind.Outcome,
        EventId = "evt-outcome-1",
        ParentEventId = parentEventId,
        Disposition = AuditDisposition.None,
        Comparison = AuditComparison.None,
        ExpectationLink = AuditExpectationLink.Unspecified,
        ExpectationReference = null,
        PolicyReference = null,
        FactsReference = null,
        EngineReference = null,
        PackReference = null,
        ObservedOutcome = AuditObservedOutcome.Succeeded,
    };

    public Web3AuditEvent Build() => new(
        Kind,
        Scope!,
        Producer!,
        EventId!,
        OperationId!,
        ItemOrdinal,
        AttemptId!,
        ObservedAt,
        ParentEventId,
        Disposition,
        Comparison,
        ActionWithheld,
        ObservedOutcome,
        ExpectationLink,
        RequestReference,
        ExpectationReference,
        PolicyReference,
        FactsReference,
        EngineReference,
        PackReference,
        FindingCodes,
        GapCodes,
        EvidenceReferences);

    /// <summary>Returns a copy with one identifier field set by its constructor parameter name.</summary>
    public EventSpec WithField(string parameterName, string? value) => parameterName switch
    {
        "scope" => this with { Scope = value },
        "producer" => this with { Producer = value },
        "eventId" => this with { EventId = value },
        "operationId" => this with { OperationId = value },
        "attemptId" => this with { AttemptId = value },
        "parentEventId" => this with { ParentEventId = value },
        "requestReference" => this with { RequestReference = value },
        "expectationReference" => this with { ExpectationReference = value },
        "policyReference" => this with { PolicyReference = value },
        "factsReference" => this with { FactsReference = value },
        "engineReference" => this with { EngineReference = value },
        "packReference" => this with { PackReference = value },
        _ => throw new ArgumentOutOfRangeException(nameof(parameterName)),
    };

    public static readonly string[] RequiredIdentifierFields = ["scope", "producer", "eventId", "operationId", "attemptId"];

    public static readonly string[] OptionalIdentifierFields =
        ["parentEventId", "requestReference", "expectationReference", "policyReference", "factsReference", "engineReference", "packReference"];

    public static readonly string[] AllIdentifierFields = [.. RequiredIdentifierFields, .. OptionalIdentifierFields];

    /// <summary>The identifier fields that are references (everything optional except the parent).</summary>
    public static readonly string[] ReferenceFields = [.. OptionalIdentifierFields.Where(f => f != "parentEventId")];
}
