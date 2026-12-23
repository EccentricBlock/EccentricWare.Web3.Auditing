using System.Reflection;
using System.Text;

namespace EccentricWare.Web3.Auditing.Tests.Events;

[TestClass]
public sealed class Web3AuditEventEqualityTests
{
    [TestMethod]
    public void EveryPublicContentProperty_HasVariants_SoANewFieldCannotBeForgotten()
    {
        Dictionary<string, (EventSpec Baseline, EventSpec Variant)[]> table = EventVariants.Table();
        string[] properties = typeof(Web3AuditEvent)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .Where(n => !EventVariants.DerivedProperties.Contains(n))
            .ToArray();

        foreach (string property in properties)
        {
            Assert.IsTrue(table.ContainsKey(property), $"Web3AuditEvent.{property} has no entry in EventVariants.Table(). Add variants, and check Equals, GetHashCode, the canonical record and the fingerprint cover it.");
        }

        foreach (string key in table.Keys)
        {
            Assert.Contains(key, properties, $"EventVariants.Table() names {key}, which is not a public content property");
        }
    }

    [TestMethod]
    public void Equals_IsContentEquality_OverEveryField_AndTheFingerprintFollowsIt()
    {
        foreach ((string property, (EventSpec Baseline, EventSpec Variant)[] pairs) in EventVariants.Table())
        {
            foreach ((EventSpec baseline, EventSpec variant) in pairs)
            {
                Web3AuditEvent a = baseline.Build();
                Web3AuditEvent same = baseline.Build();
                Web3AuditEvent changed = variant.Build();

                Assert.AreEqual(a, same, property);
                Assert.AreEqual(a.GetHashCode(), same.GetHashCode(), property);
                Assert.AreEqual(a.ContentFingerprint, same.ContentFingerprint, property);
                Assert.AreEqual(a.GetCanonicalEncodedSize(), same.GetCanonicalEncodedSize(), property);

                Assert.AreNotEqual(a, changed, $"changing {property} left the events equal");
                Assert.IsFalse(a.Equals((object)changed), property);
                Assert.AreNotEqual(a.ContentFingerprint, changed.ContentFingerprint, $"changing {property} left the fingerprint unchanged");
            }
        }
    }

    [TestMethod]
    public void Equals_HandlesNullAndOtherTypes()
    {
        Web3AuditEvent e = EventSpec.Decision().Build();

        Assert.IsFalse(e.Equals(null));
        Assert.IsFalse(e.Equals("not an event"));
        Assert.IsTrue(e.Equals((object)EventSpec.Decision().Build()));
    }

    [TestMethod]
    public void OperatorEquals_DoesNotExist_SoEqualsIsTheOnlyContentComparison()
    {
        // `a == b` on two events is reference equality, while Equals and GetHashCode are content equality.
        Assert.IsNull(typeof(Web3AuditEvent).GetMethod("op_Equality"));
        Web3AuditEvent a = EventSpec.Decision().Build();
        Web3AuditEvent b = EventSpec.Decision().Build();

        Assert.IsTrue(a.Equals(b));
        Assert.IsFalse(ReferenceEquals(a, b));
    }

    // Fingerprint.
    [TestMethod]
    public void Fingerprint_IsFnv1aOverTheCanonicalBytes_ForTheIndependentEncoder()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        List<Web3AuditEvent> events =
        [
            EventSpec.Verification().Build(),
            EventSpec.Decision().Build(),
            EventSpec.Outcome().Build(),
            (EventSpec.Decision() with { FindingCodes = ["TX-01"], GapCodes = ["G"], EvidenceReferences = ["e:1"], ActionWithheld = true, ParentEventId = "evt-p" }).Build(),
            (EventSpec.Decision() with { Scope = "caf\u00E9-\u65E5\u672C-\U0001D49C" }).Build(),
        ];
        events.AddRange(RandomEvents.Generate(2000, 20261223));

        foreach (Web3AuditEvent e in events)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(ReferenceEncoder.Encode(e));
            Assert.AreEqual(Fnv.Hash64(bytes), e.ContentFingerprint, ReferenceEncoder.Encode(e));
            Assert.AreEqual(bytes.Length, e.GetCanonicalEncodedSize());
        }
    }

    [TestMethod]
    public void Fingerprint_KnownAnswer_IsStableAcrossProcessesAndVersions()
    {
        // The record below was hashed with an independent FNV-1a implementation (Python) when this vector was recorded. A change
        // here means the schema or the algorithm changed: that is a breaking change for any writer that stores fingerprints.
        Web3AuditEvent e = new(
            Web3AuditEventKind.Decision,
            "tenant-a",
            "security",
            "evt-1",
            "op-1",
            0,
            "att-1",
            DateTimeOffset.FromUnixTimeMilliseconds(1798021815123),
            disposition: AuditDisposition.Allow,
            comparison: AuditComparison.Match,
            findingCodes: ["TX-01"]);

        const string Record =
            "{\"v\":1,\"kind\":\"decision\",\"scope\":\"tenant-a\",\"producer\":\"security\",\"eventId\":\"evt-1\",\"operationId\":\"op-1\",\"item\":0,\"attemptId\":\"att-1\",\"observedAt\":1798021815123,\"disposition\":\"allow\",\"comparison\":\"match\",\"findings\":[\"TX-01\"]}";
        Assert.AreEqual(Record, ReferenceEncoder.Encode(e));
        Assert.AreEqual(225, e.GetCanonicalEncodedSize());
        Assert.AreEqual(0x3c9fe687046d2e22UL, e.ContentFingerprint);
    }

    [TestMethod]
    public void Fingerprint_OfTheEmptyInput_IsTheOffsetBasis()
    {
        Assert.AreEqual(0xcbf29ce484222325UL, Fnv.Hash64([]));
        Assert.AreEqual(0xaf63dc4c8601ec8cUL, Fnv.Hash64("a"u8), "published FNV-1a 64 test vector for \"a\"");
        Assert.AreEqual(0x85944171f73967e8UL, Fnv.Hash64("foobar"u8), "published FNV-1a 64 test vector for \"foobar\"");
    }
}
