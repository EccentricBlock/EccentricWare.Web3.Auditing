namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>
/// For every content property of <see cref="Web3AuditEvent"/>, pairs of events that differ in that property and nothing else
/// that a kind rule does not force. The equality and fingerprint tests walk the public properties by reflection and fail for a
/// property with no entry here, so a new field cannot be forgotten.
/// </summary>
internal static class EventVariants
{
    /// <summary>Properties that are derived from other members and carry no content of their own.</summary>
    public static readonly string[] DerivedProperties = [nameof(Web3AuditEvent.SchemaVersion), nameof(Web3AuditEvent.ContentFingerprint)];

    public static Dictionary<string, (EventSpec Baseline, EventSpec Variant)[]> Table()
    {
        EventSpec d = EventSpec.Decision() with { FindingCodes = ["A1", "B2"], GapCodes = ["G1"], EvidenceReferences = ["e:1"], ParentEventId = "evt-parent" };
        EventSpec o = EventSpec.Outcome("evt-parent");

        return new Dictionary<string, (EventSpec, EventSpec)[]>
        {
            [nameof(Web3AuditEvent.Kind)] = [(d, d with { Kind = Web3AuditEventKind.Verification, Disposition = AuditDisposition.None })],
            [nameof(Web3AuditEvent.Scope)] = [(d, d with { Scope = "tenant-b" })],
            [nameof(Web3AuditEvent.Producer)] = [(d, d with { Producer = "other" })],
            [nameof(Web3AuditEvent.EventId)] = [(d, d with { EventId = "evt-0002" })],
            [nameof(Web3AuditEvent.OperationId)] = [(d, d with { OperationId = "op-0002" })],
            [nameof(Web3AuditEvent.ItemOrdinal)] = [(d, d with { ItemOrdinal = 1 })],
            [nameof(Web3AuditEvent.AttemptId)] = [(d, d with { AttemptId = "attempt-2" })],
            [nameof(Web3AuditEvent.ObservedAt)] = [(d, d with { ObservedAt = EventSpec.Observed.AddMilliseconds(1) })],
            [nameof(Web3AuditEvent.ParentEventId)] = [(d, d with { ParentEventId = "evt-other-parent" }), (d, d with { ParentEventId = null })],
            [nameof(Web3AuditEvent.Disposition)] = [(d, d with { Disposition = AuditDisposition.Deny })],
            [nameof(Web3AuditEvent.Comparison)] = [(d, d with { Comparison = AuditComparison.Mismatch }), (d, d with { Comparison = AuditComparison.None })],
            [nameof(Web3AuditEvent.ActionWithheld)] = [(d, d with { ActionWithheld = true })],
            [nameof(Web3AuditEvent.ObservedOutcome)] = [(o, o with { ObservedOutcome = AuditObservedOutcome.Failed })],
            [nameof(Web3AuditEvent.ExpectationLink)] = [(d, d with { ExpectationLink = AuditExpectationLink.Missing }), (d, d with { ExpectationLink = AuditExpectationLink.Unspecified })],
            [nameof(Web3AuditEvent.RequestReference)] = [(d, d with { RequestReference = "req:other" }), (d, d with { RequestReference = null })],
            [nameof(Web3AuditEvent.ExpectationReference)] = [(d, d with { ExpectationReference = "order:other" }), (d, d with { ExpectationReference = null })],
            [nameof(Web3AuditEvent.PolicyReference)] = [(d, d with { PolicyReference = "policy:other" }), (d, d with { PolicyReference = null })],
            [nameof(Web3AuditEvent.FactsReference)] = [(d, d with { FactsReference = "facts:other" }), (d, d with { FactsReference = null })],
            [nameof(Web3AuditEvent.EngineReference)] = [(d, d with { EngineReference = "engine:other" }), (d, d with { EngineReference = null })],
            [nameof(Web3AuditEvent.PackReference)] = [(d, d with { PackReference = "pack:other" }), (d, d with { PackReference = null })],
            [nameof(Web3AuditEvent.FindingCodes)] = [(d, d with { FindingCodes = ["B2", "A1"] }), (d, d with { FindingCodes = ["A1"] }), (d, d with { FindingCodes = [] })],
            [nameof(Web3AuditEvent.GapCodes)] = [(d, d with { GapCodes = [] }), (d, d with { GapCodes = ["G2"] })],
            [nameof(Web3AuditEvent.EvidenceReferences)] = [(d, d with { EvidenceReferences = ["e:2"] }), (d, d with { EvidenceReferences = [] })],
        };
    }
}
