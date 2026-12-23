using System.Text;

namespace EccentricWare.Web3.Auditing.Tests.Events;

/// <summary>
/// Every value of every enum that the canonical record writes by name must produce the byte count and the FNV-1a fingerprint of
/// the independent encoder. A same-length typo in one enum name ("missing" written as "mIssing") changes the fingerprint and not
/// the size, so a size-only test, or a fingerprint test over a few fixed events, cannot see it.
/// </summary>
[TestClass]
public sealed class EnumEncodingCoverageTests
{
    /// <summary>One spec per value of every enum the record writes by name, on every kind that may carry it. The encoder tests reuse it.</summary>
    internal static List<EventSpec> Specs()
    {
        EventSpec verification = EventSpec.Verification();
        EventSpec decision = EventSpec.Decision();
        EventSpec outcome = EventSpec.Outcome();
        List<EventSpec> specs = [verification, decision, outcome];

        // Comparison: every value, including the omitted state (None), on every kind that may carry it. An outcome carries none.
        foreach (AuditComparison comparison in Enum.GetValues<AuditComparison>())
        {
            specs.Add(verification with { Comparison = comparison });
            specs.Add(decision with { Comparison = comparison });
        }

        // Expectation link: every value, including Unspecified (omitted), on verification and decision.
        foreach (AuditExpectationLink link in Enum.GetValues<AuditExpectationLink>())
        {
            specs.Add(verification with { ExpectationLink = link });
            specs.Add(decision with { ExpectationLink = link });
        }

        // Disposition: a verification carries None or NotRun, a decision any value except None.
        specs.Add(verification with { Disposition = AuditDisposition.None });
        specs.Add(verification with { Disposition = AuditDisposition.NotRun });
        foreach (AuditDisposition disposition in Enum.GetValues<AuditDisposition>().Where(d => d != AuditDisposition.None))
        {
            specs.Add(decision with { Disposition = disposition });
            specs.Add(decision with { Disposition = disposition, ActionWithheld = true });
        }

        // Observed outcome: every value on an outcome; None (omitted) is the state of the other kinds, covered above.
        foreach (AuditObservedOutcome observed in Enum.GetValues<AuditObservedOutcome>().Where(o => o != AuditObservedOutcome.None))
        {
            specs.Add(outcome with { ObservedOutcome = observed });
        }

        // Kind: every value.
        foreach (Web3AuditEventKind kind in Enum.GetValues<Web3AuditEventKind>().Where(k => k != Web3AuditEventKind.None))
        {
            specs.Add(kind switch
            {
                Web3AuditEventKind.Verification => verification,
                Web3AuditEventKind.Decision => decision,
                _ => outcome,
            });
        }

        return specs;
    }

    [TestMethod]
    public void EveryEnumValue_OnEveryKindThatMayCarryIt_MatchesTheIndependentSizeAndFingerprint()
    {
        foreach (EventSpec spec in Specs())
        {
            Web3AuditEvent e = spec.Build();
            string text = ReferenceEncoder.Encode(e);
            byte[] bytes = Encoding.UTF8.GetBytes(text);

            Assert.AreEqual(bytes.Length, e.GetCanonicalEncodedSize(), text);
            Assert.AreEqual(Fnv.Hash64(bytes), e.ContentFingerprint, $"fingerprint differs for {text}");
        }
    }

    [TestMethod]
    public void TheSpecs_CoverEveryValueOfEveryNamedEnum()
    {
        List<Web3AuditEvent> events = [.. Specs().Select(s => s.Build())];

        AssertCovers(events.Select(e => e.Kind), Enum.GetValues<Web3AuditEventKind>());
        AssertCovers(events.Select(e => e.Disposition), Enum.GetValues<AuditDisposition>());
        AssertCovers(events.Select(e => e.Comparison), Enum.GetValues<AuditComparison>());
        AssertCovers(events.Select(e => e.ObservedOutcome), Enum.GetValues<AuditObservedOutcome>());
        AssertCovers(events.Select(e => e.ExpectationLink), Enum.GetValues<AuditExpectationLink>());
        Assert.IsTrue(events.Any(e => e.ActionWithheld));
        Assert.IsTrue(events.Any(e => !e.ActionWithheld));

        // Kind None is not a valid kind, so no event can carry it.
        static void AssertCovers<T>(IEnumerable<T> seen, T[] all)
            where T : struct, Enum
        {
            HashSet<T> set = [.. seen];
            foreach (T value in all.Where(v => !(typeof(T) == typeof(Web3AuditEventKind) && Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture) == 0)))
            {
                Assert.Contains(value, set, $"{typeof(T).Name}.{value} is not covered");
            }
        }
    }
}
