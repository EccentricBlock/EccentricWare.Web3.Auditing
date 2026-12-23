namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>The recipe for the largest event the model allows: every optional field present, every limit reached.</summary>
internal static class MaximalEvents
{
    public static EventSpec Spec()
    {
        // 64-byte identifiers made of four-byte characters (U+1D400 and following, bold capital letters).
        string[] identifiers = [.. Enumerable.Range(0, 12).Select(i => string.Concat(Enumerable.Repeat("\U0001D400", 15)) + char.ConvertFromUtf32(0x1D400 + i))];
        string[] codes = [.. Enumerable.Range(0, 16).Select(i => "Z" + new string('Z', 46) + (char)('a' + i))];
        string[] refs = [.. Enumerable.Range(0, 8).Select(i => string.Concat(Enumerable.Repeat("\U0001D400", 15)) + char.ConvertFromUtf32(0x1D400 + i))];
        return new EventSpec
        {
            Scope = identifiers[0], Producer = identifiers[1], EventId = identifiers[2], OperationId = identifiers[3], AttemptId = identifiers[4],
            ItemOrdinal = int.MaxValue, ObservedAt = DateTimeOffset.FromUnixTimeMilliseconds(253_402_300_799_999),
            ParentEventId = identifiers[5], RequestReference = identifiers[6], ExpectationReference = identifiers[7],
            PolicyReference = identifiers[8], FactsReference = identifiers[9], EngineReference = identifiers[10], PackReference = identifiers[11],
            FindingCodes = codes, GapCodes = [.. codes.Select(c => "G" + c[1..])], EvidenceReferences = refs,
            Comparison = AuditComparison.NotRequested, ExpectationLink = AuditExpectationLink.SuppliedIncomplete,
            Kind = Web3AuditEventKind.Decision, Disposition = AuditDisposition.Unknown, ActionWithheld = true,
        };
    }

    /// <summary>The largest valid verification: the maximal decision without the decision-only members.</summary>
    public static EventSpec VerificationSpec() => Spec() with { Kind = Web3AuditEventKind.Verification, Disposition = AuditDisposition.NotRun, ActionWithheld = false };

    /// <summary>The largest valid outcome: it carries an observed outcome and none of the decision inputs.</summary>
    public static EventSpec OutcomeSpec() => Spec() with
    {
        Kind = Web3AuditEventKind.Outcome, ActionWithheld = false, Disposition = AuditDisposition.None, Comparison = AuditComparison.None,
        ExpectationLink = AuditExpectationLink.Unspecified, ExpectationReference = null, PolicyReference = null, FactsReference = null,
        EngineReference = null, PackReference = null, ObservedOutcome = AuditObservedOutcome.NotDispatched,
    };

    /// <summary>The canonical size of the largest valid decision.</summary>
    public static int DecisionSize() => Spec().Build().GetCanonicalEncodedSize();
}
