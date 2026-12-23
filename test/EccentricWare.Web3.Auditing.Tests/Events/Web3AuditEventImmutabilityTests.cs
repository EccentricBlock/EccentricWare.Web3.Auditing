using System.Reflection;

namespace EccentricWare.Web3.Auditing.Tests.Events;

[TestClass]
public sealed class Web3AuditEventImmutabilityTests
{
    [TestMethod]
    public void MutatingTheInputArrays_AfterConstruction_DoesNotChangeTheEvent()
    {
        string[] findings = ["TX-01", "AA"];
        string[] gaps = ["GAP_1"];
        string[] evidence = ["ev:1", "ev:2"];
        Web3AuditEvent e = (EventSpec.Decision() with { FindingCodes = findings, GapCodes = gaps, EvidenceReferences = evidence }).Build();
        int size = e.GetCanonicalEncodedSize();
        Web3AuditEvent twin = (EventSpec.Decision() with { FindingCodes = ["TX-01", "AA"], GapCodes = ["GAP_1"], EvidenceReferences = ["ev:1", "ev:2"] }).Build();

        findings[0] = "CHANGED";
        gaps[0] = "CHANGED";
        evidence[1] = "CHANGED";
        Array.Clear(findings);

        CollectionAssert.AreEqual(new[] { "TX-01", "AA" }, e.FindingCodes.ToArray());
        CollectionAssert.AreEqual(new[] { "GAP_1" }, e.GapCodes.ToArray());
        CollectionAssert.AreEqual(new[] { "ev:1", "ev:2" }, e.EvidenceReferences.ToArray());
        Assert.AreEqual(size, e.GetCanonicalEncodedSize());
        Assert.AreEqual(twin, e);
    }

    [TestMethod]
    public void ExposedLists_CannotBeModifiedThroughTheirInterfaces()
    {
        Web3AuditEvent e = (EventSpec.Decision() with { FindingCodes = ["TX-01"] }).Build();

        System.Collections.IList list = e.FindingCodes;

        Assert.IsTrue(list.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => list[0] = "CHANGED");
        Assert.Throws<NotSupportedException>(() => list.Add("MORE"));
        Assert.AreEqual("TX-01", e.FindingCodes[0]);
    }

    [TestMethod]
    public void EveryPublicInstanceMember_IsReadOnly()
    {
        foreach (PropertyInfo p in typeof(Web3AuditEvent).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            Assert.IsNull(p.SetMethod, $"{p.Name} has a setter");
        }

        Assert.IsEmpty(typeof(Web3AuditEvent).GetFields(BindingFlags.Public | BindingFlags.Instance));
        Assert.IsTrue(typeof(Web3AuditEvent).IsSealed);
    }

    [TestMethod]
    public void NoFieldOrProperty_CanHoldBorrowedMemoryOrMutableBuffers()
    {
        BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        List<Type> held = [];
        held.AddRange(typeof(Web3AuditEvent).GetFields(all).Select(f => f.FieldType));
        held.AddRange(typeof(Web3AuditEvent).GetProperties(all).Select(p => p.PropertyType));

        foreach (Type t in held)
        {
            Assert.IsFalse(t.IsByRefLike, $"{t} is a ref struct");
            Assert.IsFalse(t.IsArray, $"{t} is an array");
            Assert.IsFalse(t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(Memory<>) || t.GetGenericTypeDefinition() == typeof(ReadOnlyMemory<>)), $"{t} is Memory");
            Assert.AreNotEqual(typeof(object), t);
            Assert.IsFalse(typeof(System.Collections.IDictionary).IsAssignableFrom(t), $"{t} is a dictionary");
        }
    }

    [TestMethod]
    public void Equality_IsContentEquality_OverEveryField()
    {
        EventSpec baseline = EventSpec.Decision() with { FindingCodes = ["A1", "B2"], GapCodes = ["G1"], EvidenceReferences = ["e:1"] };
        Web3AuditEvent e = baseline.Build();
        Web3AuditEvent same = baseline.Build();

        Assert.AreEqual(e, same);
        Assert.AreEqual(e.GetHashCode(), same.GetHashCode());
        Assert.IsTrue(e.Equals((object)same));
        Assert.IsFalse(e.Equals(null));

        EventSpec[] variants =
        [
            baseline with { Kind = Web3AuditEventKind.Verification, Disposition = AuditDisposition.None },
            baseline with { Scope = "tenant-b" },
            baseline with { Producer = "other" },
            baseline with { EventId = "evt-0002" },
            baseline with { OperationId = "op-0002" },
            baseline with { ItemOrdinal = 1 },
            baseline with { AttemptId = "attempt-2" },
            baseline with { ObservedAt = EventSpec.Observed.AddMilliseconds(1) },
            baseline with { ParentEventId = "evt-parent" },
            baseline with { Disposition = AuditDisposition.Deny },
            baseline with { Comparison = AuditComparison.Mismatch },
            baseline with { ActionWithheld = true },
            baseline with { ExpectationLink = AuditExpectationLink.Missing },
            baseline with { RequestReference = "req:other" },
            baseline with { ExpectationReference = "order:other" },
            baseline with { PolicyReference = "policy:other" },
            baseline with { FactsReference = "facts:other" },
            baseline with { EngineReference = "engine:other" },
            baseline with { PackReference = "pack:other" },
            baseline with { FindingCodes = ["B2", "A1"] },
            baseline with { FindingCodes = ["A1"] },
            baseline with { GapCodes = [] },
            baseline with { EvidenceReferences = ["e:2"] },
            baseline with { RequestReference = null },
        ];

        for (int i = 0; i < variants.Length; i++)
        {
            Assert.AreNotEqual(e, variants[i].Build(), $"variant {i} compared equal");
        }

        Assert.AreNotEqual(e, (EventSpec.Outcome("evt-0001") with { Scope = baseline.Scope }).Build());
        Assert.AreNotEqual(
            e,
            (baseline with { Kind = Web3AuditEventKind.Outcome, ParentEventId = "evt-p", Disposition = AuditDisposition.None, Comparison = AuditComparison.None, ExpectationLink = AuditExpectationLink.Unspecified, ExpectationReference = null, PolicyReference = null, FactsReference = null, EngineReference = null, PackReference = null, ObservedOutcome = AuditObservedOutcome.Failed }).Build());
    }

    [TestMethod]
    public void ChangingTheCallersArraysSpansAndLists_AfterConstruction_LeavesTheEventUnchanged()
    {
        // Through an array converted to a span.
        string[] findings = ["F1", "F2"];
        string[] gaps = ["G1"];
        string[] evidence = ["e:1", "e:2"];
        Web3AuditEvent fromArrays = new(
            Web3AuditEventKind.Decision, "s", "p", "e", "o", 0, "a", EventSpec.Observed,
            disposition: AuditDisposition.Allow, findingCodes: findings, gapCodes: gaps, evidenceReferences: evidence);

        // Through the live storage of a List<string>, the closest thing to a borrowed buffer a caller can hold.
        List<string> listFindings = ["F1", "F2"];
        List<string> listGaps = ["G1"];
        List<string> listEvidence = ["e:1", "e:2"];
        Web3AuditEvent fromLists = new(
            Web3AuditEventKind.Decision, "s", "p", "e", "o", 0, "a", EventSpec.Observed,
            disposition: AuditDisposition.Allow,
            findingCodes: System.Runtime.InteropServices.CollectionsMarshal.AsSpan(listFindings),
            gapCodes: System.Runtime.InteropServices.CollectionsMarshal.AsSpan(listGaps),
            evidenceReferences: System.Runtime.InteropServices.CollectionsMarshal.AsSpan(listEvidence));

        Web3AuditEvent expected = new(
            Web3AuditEventKind.Decision, "s", "p", "e", "o", 0, "a", EventSpec.Observed,
            disposition: AuditDisposition.Allow, findingCodes: ["F1", "F2"], gapCodes: ["G1"], evidenceReferences: ["e:1", "e:2"]);
        int size = expected.GetCanonicalEncodedSize();

        findings[0] = "CHANGED";
        gaps[0] = "CHANGED";
        evidence[1] = "CHANGED";
        listFindings[0] = "CHANGED";
        listGaps.Clear();
        listEvidence[1] = "CHANGED";
        listEvidence.Add("EXTRA");

        Assert.AreEqual(expected, fromArrays);
        Assert.AreEqual(expected, fromLists);
        Assert.AreEqual(size, fromArrays.GetCanonicalEncodedSize());
        Assert.AreEqual(size, fromLists.GetCanonicalEncodedSize());
        CollectionAssert.AreEqual(new[] { "F1", "F2" }, fromLists.FindingCodes.ToArray());
        CollectionAssert.AreEqual(new[] { "e:1", "e:2" }, fromLists.EvidenceReferences.ToArray());
    }

    [TestMethod]
    public void TheConstructorTakesCodeListsAsSpans_SoItCannotKeepTheCallersCollection()
    {
        ConstructorInfo ctor = typeof(Web3AuditEvent).GetConstructors().Single();
        ParameterInfo[] spans = ctor.GetParameters().Where(p => p.ParameterType == typeof(ReadOnlySpan<string>)).ToArray();

        Assert.HasCount(3, spans);
    }
}
