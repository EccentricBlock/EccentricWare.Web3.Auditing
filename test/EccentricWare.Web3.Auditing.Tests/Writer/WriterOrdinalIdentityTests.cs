namespace EccentricWare.Web3.Auditing.Tests.Writer;

/// <summary>
/// The audit key (scope and event ID) and retry identity are compared ordinally by the writers that remember keys, memory and
/// JSONL: a difference of letter case alone is another key, or different content under the same key.
/// </summary>
[TestClass]
public sealed class WriterOrdinalIdentityTests
{
    // Every text field and list the event has is set, so that each can be changed in letter case alone.
    private static readonly EventSpec Original = EventSpec.Decision() with
    {
        ParentEventId = "evt-parent",
        FindingCodes = ["finding"],
        GapCodes = ["gap"],
        EvidenceReferences = ["evidence:1"],
    };

    [TestMethod]
    public async Task AKeyThatDiffersOnlyInLetterCase_IsAnotherKey()
    {
        using JsonlHarness jsonl = JsonlHarness.Create();
        foreach (IAuditWriter writer in new IAuditWriter[] { new MemoryAuditWriter(), jsonl.Writer })
        {
            await AssertReasonAsync(writer, Original, AuditReceiptReason.Retained, "the original");
            foreach (string field in new[] { "scope", "eventId" })
            {
                // A writer compares content only once the keys match, so the public equality of two such events is asserted here.
                Assert.AreNotEqual(Original.Build(), InUpperCase(field).Build(), field);
                await AssertReasonAsync(writer, InUpperCase(field), AuditReceiptReason.Retained, field);
            }
        }
    }

    [TestMethod]
    public async Task ContentThatDiffersOnlyInLetterCase_IsAConflict_NotARetry()
    {
        using JsonlHarness jsonl = JsonlHarness.Create();
        foreach (IAuditWriter writer in new IAuditWriter[] { new MemoryAuditWriter(), jsonl.Writer })
        {
            await AssertReasonAsync(writer, Original, AuditReceiptReason.Retained, "the original");
            foreach (string field in EventSpec.AllIdentifierFields.Except(["scope", "eventId"]))
            {
                await AssertReasonAsync(writer, InUpperCase(field), AuditReceiptReason.Conflict, field);
            }

            await AssertReasonAsync(writer, Original with { FindingCodes = ["FINDING"] }, AuditReceiptReason.Conflict, "findingCodes");
            await AssertReasonAsync(writer, Original with { GapCodes = ["GAP"] }, AuditReceiptReason.Conflict, "gapCodes");
            await AssertReasonAsync(writer, Original with { EvidenceReferences = ["EVIDENCE:1"] }, AuditReceiptReason.Conflict, "evidenceReferences");
            await AssertReasonAsync(writer, Original, AuditReceiptReason.DuplicateRetry, "the original again");
        }
    }

    private static EventSpec InUpperCase(string field)
    {
        string value = field switch
        {
            "scope" => Original.Scope!,
            "producer" => Original.Producer!,
            "eventId" => Original.EventId!,
            "operationId" => Original.OperationId!,
            "attemptId" => Original.AttemptId!,
            "parentEventId" => Original.ParentEventId!,
            "requestReference" => Original.RequestReference!,
            "expectationReference" => Original.ExpectationReference!,
            "policyReference" => Original.PolicyReference!,
            "factsReference" => Original.FactsReference!,
            "engineReference" => Original.EngineReference!,
            "packReference" => Original.PackReference!,
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };
        string upper = value.ToUpperInvariant();
        Assert.AreNotEqual(value, upper, field + " has a letter whose case can change");
        return Original.WithField(field, upper);
    }

    private static async Task AssertReasonAsync(IAuditWriter writer, EventSpec spec, AuditReceiptReason expected, string what)
    {
        AuditReceipt receipt = await writer.WriteAsync(spec.Build(), CancellationToken.None);
        Assert.AreEqual(expected, receipt.Reason, $"{writer.GetType().Name}: {what}");
    }
}
