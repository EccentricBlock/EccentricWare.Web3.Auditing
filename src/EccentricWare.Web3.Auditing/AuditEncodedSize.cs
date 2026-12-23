using System.Collections.Immutable;
using System.Text;

namespace EccentricWare.Web3.Auditing;

/// <summary>
/// The canonical encoded-size model. The size of an event is the UTF-8 byte length of one compact JSON object, with no
/// trailing newline, fixed field order, and absent optional fields omitted. Nothing is built: this adds up lengths in one
/// pass. Validation guarantees that no value needs JSON escaping, so the model stays exact. The README states the model
/// field by field and the tests compare it with an independent encoder.
/// </summary>
internal static class AuditEncodedSize
{
    // The overhead of one object member, `,"key":`, is key length + 4. The first member has no comma; see Measure.
    private const int MemberOverhead = 4;

    // Field names, in canonical order. Only their lengths matter here; the tests carry their own copy of the names.
    private const string VersionKey = "v";
    private const string KindKey = "kind";
    private const string ScopeKey = "scope";
    private const string ProducerKey = "producer";
    private const string EventIdKey = "eventId";
    private const string OperationIdKey = "operationId";
    private const string ItemKey = "item";
    private const string AttemptIdKey = "attemptId";
    private const string ObservedAtKey = "observedAt";
    private const string ParentEventIdKey = "parentEventId";
    private const string DispositionKey = "disposition";
    private const string ComparisonKey = "comparison";
    private const string WithheldKey = "withheld";
    private const string OutcomeKey = "outcome";
    private const string ExpectationLinkKey = "expectationLink";
    private const string RequestRefKey = "requestRef";
    private const string ExpectationRefKey = "expectationRef";
    private const string PolicyRefKey = "policyRef";
    private const string FactsRefKey = "factsRef";
    private const string EngineRefKey = "engineRef";
    private const string PackRefKey = "packRef";
    private const string FindingsKey = "findings";
    private const string GapsKey = "gaps";
    private const string EvidenceKey = "evidence";

    internal static int Measure(Web3AuditEvent e)
    {
        // Two braces, less the comma every member adds in front of itself and the first member does not need.
        int size = 1;

        size += MemberOverhead + VersionKey.Length + Digits(Web3AuditEvent.CurrentSchemaVersion);
        size += Text(KindKey, KindName(e.Kind));
        size += Text(ScopeKey, e.Scope);
        size += Text(ProducerKey, e.Producer);
        size += Text(EventIdKey, e.EventId);
        size += Text(OperationIdKey, e.OperationId);
        size += MemberOverhead + ItemKey.Length + Digits(e.ItemOrdinal);
        size += Text(AttemptIdKey, e.AttemptId);
        size += MemberOverhead + ObservedAtKey.Length + Digits(e.ObservedAtUnixMilliseconds);

        if (e.ParentEventId is not null)
        {
            size += Text(ParentEventIdKey, e.ParentEventId);
        }

        if (e.Disposition != AuditDisposition.None)
        {
            size += Text(DispositionKey, DispositionName(e.Disposition));
        }

        if (e.Comparison != AuditComparison.None)
        {
            size += Text(ComparisonKey, ComparisonName(e.Comparison));
        }

        if (e.ActionWithheld)
        {
            size += MemberOverhead + WithheldKey.Length + 4; // true
        }

        if (e.ObservedOutcome != AuditObservedOutcome.None)
        {
            size += Text(OutcomeKey, OutcomeName(e.ObservedOutcome));
        }

        if (e.ExpectationLink != AuditExpectationLink.Unspecified)
        {
            size += Text(ExpectationLinkKey, ExpectationLinkName(e.ExpectationLink));
        }

        size += OptionalText(RequestRefKey, e.RequestReference);
        size += OptionalText(ExpectationRefKey, e.ExpectationReference);
        size += OptionalText(PolicyRefKey, e.PolicyReference);
        size += OptionalText(FactsRefKey, e.FactsReference);
        size += OptionalText(EngineRefKey, e.EngineReference);
        size += OptionalText(PackRefKey, e.PackReference);
        size += List(FindingsKey, e.FindingCodes);
        size += List(GapsKey, e.GapCodes);
        size += List(EvidenceKey, e.EvidenceReferences);
        return size;
    }

    private static int Text(string key, string value) =>
        MemberOverhead + key.Length + 2 + Encoding.UTF8.GetByteCount(value);

    private static int OptionalText(string key, string? value) => value is null ? 0 : Text(key, value);

    private static int List(string key, ImmutableArray<string> values)
    {
        if (values.Length == 0)
        {
            return 0;
        }

        // `[`, `]`, a comma between elements, and each element in quotes.
        int size = MemberOverhead + key.Length + 2 + (values.Length - 1);
        for (int i = 0; i < values.Length; i++)
        {
            size += 2 + Encoding.UTF8.GetByteCount(values[i]);
        }

        return size;
    }

    private static int Digits(long value)
    {
        int digits = 1;
        while (value >= 10)
        {
            value /= 10;
            digits++;
        }

        return digits;
    }

    private static string KindName(Web3AuditEventKind kind) => kind switch
    {
        Web3AuditEventKind.Verification => "verification",
        Web3AuditEventKind.Decision => "decision",
        _ => "outcome",
    };

    private static string DispositionName(AuditDisposition value) => value switch
    {
        AuditDisposition.Allow => "allow",
        AuditDisposition.Deny => "deny",
        AuditDisposition.Review => "review",
        AuditDisposition.Unknown => "unknown",
        _ => "notRun",
    };

    private static string ComparisonName(AuditComparison value) => value switch
    {
        AuditComparison.Match => "match",
        AuditComparison.Mismatch => "mismatch",
        AuditComparison.NotRequested => "notRequested",
        _ => "incomplete",
    };

    private static string OutcomeName(AuditObservedOutcome value) => value switch
    {
        AuditObservedOutcome.NotDispatched => "notDispatched",
        AuditObservedOutcome.Succeeded => "succeeded",
        AuditObservedOutcome.Failed => "failed",
        _ => "unknown",
    };

    private static string ExpectationLinkName(AuditExpectationLink value) => value switch
    {
        AuditExpectationLink.Linked => "linked",
        AuditExpectationLink.Missing => "missing",
        AuditExpectationLink.SuppliedIncomplete => "suppliedIncomplete",
        _ => "optionalAbsent",
    };
}
