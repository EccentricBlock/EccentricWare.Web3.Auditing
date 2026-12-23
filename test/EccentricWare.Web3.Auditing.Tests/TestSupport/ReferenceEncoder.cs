using System.Globalization;
using System.Text;

namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>
/// An independent, deliberately naive encoder for the canonical record: it builds the compact JSON text and the test
/// measures its UTF-8 bytes. It shares no code and no name table with the library, so agreement is evidence, not tautology.
/// </summary>
internal static class ReferenceEncoder
{
    public static string Encode(Web3AuditEvent e)
    {
        List<string> members =
        [
            "\"v\":1", // a literal: the schema version must not be read from the code under test
            "\"kind\":" + Quote(e.Kind switch
            {
                Web3AuditEventKind.Verification => "verification",
                Web3AuditEventKind.Decision => "decision",
                Web3AuditEventKind.Outcome => "outcome",
                _ => throw new InvalidOperationException(),
            }),
            "\"scope\":" + Quote(e.Scope),
            "\"producer\":" + Quote(e.Producer),
            "\"eventId\":" + Quote(e.EventId),
            "\"operationId\":" + Quote(e.OperationId),
            "\"item\":" + e.ItemOrdinal.ToString(CultureInfo.InvariantCulture),
            "\"attemptId\":" + Quote(e.AttemptId),
            "\"observedAt\":" + e.ObservedAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
        ];

        Add(members, "parentEventId", e.ParentEventId);
        if (e.Disposition != AuditDisposition.None)
        {
            members.Add("\"disposition\":" + Quote(e.Disposition switch
            {
                AuditDisposition.Allow => "allow",
                AuditDisposition.Deny => "deny",
                AuditDisposition.Review => "review",
                AuditDisposition.Unknown => "unknown",
                AuditDisposition.NotRun => "notRun",
                _ => throw new InvalidOperationException(),
            }));
        }

        if (e.Comparison != AuditComparison.None)
        {
            members.Add("\"comparison\":" + Quote(e.Comparison switch
            {
                AuditComparison.Match => "match",
                AuditComparison.Mismatch => "mismatch",
                AuditComparison.NotRequested => "notRequested",
                AuditComparison.Incomplete => "incomplete",
                _ => throw new InvalidOperationException(),
            }));
        }

        if (e.ActionWithheld)
        {
            members.Add("\"withheld\":true");
        }

        if (e.ObservedOutcome != AuditObservedOutcome.None)
        {
            members.Add("\"outcome\":" + Quote(e.ObservedOutcome switch
            {
                AuditObservedOutcome.NotDispatched => "notDispatched",
                AuditObservedOutcome.Succeeded => "succeeded",
                AuditObservedOutcome.Failed => "failed",
                AuditObservedOutcome.Unknown => "unknown",
                _ => throw new InvalidOperationException(),
            }));
        }

        if (e.ExpectationLink != AuditExpectationLink.Unspecified)
        {
            members.Add("\"expectationLink\":" + Quote(e.ExpectationLink switch
            {
                AuditExpectationLink.Linked => "linked",
                AuditExpectationLink.Missing => "missing",
                AuditExpectationLink.SuppliedIncomplete => "suppliedIncomplete",
                AuditExpectationLink.OptionalAbsent => "optionalAbsent",
                _ => throw new InvalidOperationException(),
            }));
        }

        Add(members, "requestRef", e.RequestReference);
        Add(members, "expectationRef", e.ExpectationReference);
        Add(members, "policyRef", e.PolicyReference);
        Add(members, "factsRef", e.FactsReference);
        Add(members, "engineRef", e.EngineReference);
        Add(members, "packRef", e.PackReference);
        AddList(members, "findings", e.FindingCodes);
        AddList(members, "gaps", e.GapCodes);
        AddList(members, "evidence", e.EvidenceReferences);
        return "{" + string.Join(",", members) + "}";
    }

    public static int EncodedBytes(Web3AuditEvent e) => Encoding.UTF8.GetByteCount(Encode(e));

    private static string Quote(string value) => "\"" + value + "\"";

    private static void Add(List<string> members, string key, string? value)
    {
        if (value is not null)
        {
            members.Add("\"" + key + "\":" + Quote(value));
        }
    }

    private static void AddList(List<string> members, string key, ImmutableArray<string> values)
    {
        if (values.Length > 0)
        {
            members.Add("\"" + key + "\":[" + string.Join(",", values.Select(Quote)) + "]");
        }
    }
}
