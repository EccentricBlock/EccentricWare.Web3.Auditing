using System.Text;
using System.Text.Json;

namespace EccentricWare.Web3.Auditing.Tests.Events;

/// <summary>
/// The internal encoder writes the canonical record that every durable-ish writer stores. It shares its walker with the pass
/// <c>AuditEncodedSize</c> measures, so agreement between the two proves only the sinks: these tests tie both to the independent
/// <see cref="ReferenceEncoder"/>: the bytes equal the reference text, their count equals the cached size, and their FNV-1a
/// equals the cached fingerprint, over fixed cases, every enum value, the largest events and thousands of random ones.
/// </summary>
[TestClass]
public sealed class AuditCanonicalEncoderTests
{
    private const byte Canary = 0xAA;

    private static List<(string Name, Web3AuditEvent Event)> AsciiCases()
    {
        List<(string, Web3AuditEvent)> cases =
        [
            ("smallest", EventSpec.Smallest().Build()),
            ("verification", EventSpec.Verification().Build()),
            ("decision", EventSpec.Decision().Build()),
            ("outcome", EventSpec.Outcome().Build()),
            ("verification with every list", (EventSpec.Verification() with { FindingCodes = ["A", "B"], GapCodes = ["G", "H"], EvidenceReferences = ["e:1", "e:2", "e:3"] }).Build()),
            ("withheld unknown decision", (EventSpec.Decision() with { ActionWithheld = true, Disposition = AuditDisposition.Unknown, ParentEventId = "evt-p" }).Build()),
            ("sixteen codes and eight references", (EventSpec.Decision() with
            {
                FindingCodes = [.. Enumerable.Range(0, 16).Select(i => $"F{i}")],
                GapCodes = [.. Enumerable.Range(0, 16).Select(i => $"G{i}")],
                EvidenceReferences = [.. Enumerable.Range(0, 8).Select(i => $"e:{i}")],
            }).Build()),
        ];

        // Every enum value on every kind that may carry it (the same specs the enum coverage test walks).
        int n = 0;
        foreach (EventSpec spec in EnumEncodingCoverageTests.Specs())
        {
            cases.Add(($"enum spec {n++}", spec.Build()));
        }

        // Every content property changed once (the variant table the equality tests walk), baseline and variant.
        foreach ((string property, (EventSpec baseline, EventSpec variant)[] pairs) in EventVariants.Table())
        {
            for (int i = 0; i < pairs.Length; i++)
            {
                cases.Add(($"{property} baseline {i}", pairs[i].baseline.Build()));
                cases.Add(($"{property} variant {i}", pairs[i].variant.Build()));
            }
        }

        // Decimal digit boundaries of the two numbers.
        foreach (int item in new[] { 0, 1, 9, 10, 99, 100, 12345, int.MaxValue })
        {
            cases.Add(($"item {item}", (EventSpec.Decision() with { ItemOrdinal = item }).Build()));
        }

        foreach (long ms in new long[] { 0, 1, 9, 10, 999, 1000, 1_766_485_815_123, 253_402_300_799_999 })
        {
            cases.Add(($"observedAt {ms}", (EventSpec.Decision() with { ObservedAt = DateTimeOffset.FromUnixTimeMilliseconds(ms) }).Build()));
        }

        return cases;
    }

    // How many of the non-ASCII cases (the fixed ones first, then the seeded random ones) are also parsed with System.Text.Json.
    // Parsing is slower than the byte comparison, so it covers the fixed cases and a sample of the random ones.
    private const int JsonParsedNonAsciiCases = 308;

    private static List<(string Name, Web3AuditEvent Event)> NonAsciiCases()
    {
        List<(string, Web3AuditEvent)> cases =
        [
            ("maximal decision", MaximalEvents.Spec().Build()),
            ("maximal verification", MaximalEvents.VerificationSpec().Build()),
            ("maximal outcome", MaximalEvents.OutcomeSpec().Build()),
            ("one-byte scope", (EventSpec.Smallest() with { Scope = "cafe" }).Build()),
            ("two-byte scope", (EventSpec.Smallest() with { Scope = "caf\u00E9" }).Build()),
            ("three-byte scope", (EventSpec.Smallest() with { Scope = "\u65E5\u672C" }).Build()),
            ("four-byte scope", (EventSpec.Smallest() with { Scope = "\U0001D49C" }).Build()),
            ("every field multibyte", (EventSpec.Decision() with
            {
                Scope = "caf\u00E9", Producer = "\u65E5\u672C", EventId = "\U0001D49C-1", OperationId = "\u0645-op", AttemptId = "\u00FC1",
                RequestReference = "r\u00E9q", FindingCodes = ["TX-01"], EvidenceReferences = ["evidence:\u00FC", "\U00020BB7"],
            }).Build()),
        ];

        int n = 0;
        foreach (Web3AuditEvent e in RandomEvents.Generate(2000, 20261223))
        {
            cases.Add(($"random {n++}", e));
        }

        return cases;
    }

    // -1 means every byte is still the canary.
    private static void AssertUntouched(ReadOnlySpan<byte> bytes, string message) => Assert.AreEqual(-1, bytes.IndexOfAnyExcept(Canary), message);

    private static void AssertEncodes(string name, Web3AuditEvent e)
    {
        int size = e.GetCanonicalEncodedSize();
        string text = ReferenceEncoder.Encode(e);
        byte[] expected = Encoding.UTF8.GetBytes(text);

        // A destination larger than needed, with a canary after the record: the encoder must write exactly `size` bytes.
        byte[] buffer = new byte[size + 16];
        Array.Fill(buffer, Canary);
        int written = AuditCanonicalEncoder.Write(e, buffer);

        Assert.AreEqual(size, written, $"{name}: the byte count is GetCanonicalEncodedSize()");
        Assert.IsTrue(expected.AsSpan().SequenceEqual(buffer.AsSpan(0, written)), $"{name}: the bytes equal the independent encoder: {text}");
        Assert.AreEqual(e.ContentFingerprint, Fnv.Hash64(buffer.AsSpan(0, written)), $"{name}: FNV-1a of the bytes is ContentFingerprint");
        AssertUntouched(buffer.AsSpan(size), $"{name}: nothing is written past the record");

        // A destination of exactly the right length is enough.
        byte[] exact = new byte[size];
        Assert.AreEqual(size, AuditCanonicalEncoder.Write(e, exact));
        Assert.IsTrue(expected.AsSpan().SequenceEqual(exact), $"{name}: exact-length destination");
    }

    [TestMethod]
    public void Bytes_Length_AndFingerprint_MatchTheIndependentEncoder_ForFixedAsciiCases()
    {
        List<(string Name, Web3AuditEvent Event)> cases = AsciiCases();

        Assert.IsGreaterThan(80, cases.Count);
        foreach ((string name, Web3AuditEvent e) in cases)
        {
            AssertEncodes(name, e);
        }
    }

    [TestMethod]
    public void Bytes_Length_AndFingerprint_MatchTheIndependentEncoder_ForMultibyteMaximalAndRandomEvents()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        List<(string Name, Web3AuditEvent Event)> cases = NonAsciiCases();

        Assert.IsGreaterThan(2000, cases.Count);
        foreach ((string name, Web3AuditEvent e) in cases)
        {
            AssertEncodes(name, e);
        }
    }

    [TestMethod]
    public void TheLargestValidEvents_FitTheirCachedSize_ByteForByte()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        foreach (EventSpec spec in new[] { MaximalEvents.Spec(), MaximalEvents.VerificationSpec(), MaximalEvents.OutcomeSpec() })
        {
            Web3AuditEvent e = spec.Build();
            byte[] exact = new byte[e.GetCanonicalEncodedSize()];

            Assert.AreEqual(exact.Length, AuditCanonicalEncoder.Write(e, exact));
            Assert.IsLessThanOrEqualTo(MemoryAuditWriterOptions.DefaultMaxEventBytes, exact.Length);
        }
    }

    [TestMethod]
    public void TheOutput_IsValidJson_WhoseValuesMatchTheEvent()
    {
        foreach ((string name, Web3AuditEvent e) in AsciiCases())
        {
            AssertJsonMatches(name, e);
        }
    }

    [TestMethod]
    public void TheOutput_IsValidJson_WhoseMultibyteValuesMatchTheEvent()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        foreach ((string name, Web3AuditEvent e) in NonAsciiCases().Take(JsonParsedNonAsciiCases))
        {
            AssertJsonMatches(name, e);
        }
    }

    private static void AssertJsonMatches(string name, Web3AuditEvent e)
    {
        byte[] bytes = new byte[e.GetCanonicalEncodedSize()];
        AuditCanonicalEncoder.Write(e, bytes);

        // JsonDocument rejects trailing content, so this also proves the record has no trailing newline or padding.
        using JsonDocument doc = JsonDocument.Parse(bytes);
        JsonElement root = doc.RootElement;
        Assert.AreEqual(JsonValueKind.Object, root.ValueKind, name);

        string[] known =
        [
            "v", "kind", "scope", "producer", "eventId", "operationId", "item", "attemptId", "observedAt", "parentEventId", "disposition",
            "comparison", "withheld", "outcome", "expectationLink", "requestRef", "expectationRef", "policyRef", "factsRef", "engineRef",
            "packRef", "findings", "gaps", "evidence",
        ];
        foreach (JsonProperty p in root.EnumerateObject())
        {
            Assert.Contains(p.Name, known, $"{name}: unexpected member {p.Name}");
        }

        Assert.AreEqual(1, root.GetProperty("v").GetInt32(), name);
        Assert.AreEqual(Camel(e.Kind), root.GetProperty("kind").GetString(), name);
        Assert.AreEqual(e.Scope, root.GetProperty("scope").GetString(), name);
        Assert.AreEqual(e.Producer, root.GetProperty("producer").GetString(), name);
        Assert.AreEqual(e.EventId, root.GetProperty("eventId").GetString(), name);
        Assert.AreEqual(e.OperationId, root.GetProperty("operationId").GetString(), name);
        Assert.AreEqual(e.ItemOrdinal, root.GetProperty("item").GetInt32(), name);
        Assert.AreEqual(e.AttemptId, root.GetProperty("attemptId").GetString(), name);
        Assert.AreEqual(e.ObservedAt.ToUnixTimeMilliseconds(), root.GetProperty("observedAt").GetInt64(), name);

        AssertOptionalText(name, root, "parentEventId", e.ParentEventId);
        AssertOptionalText(name, root, "requestRef", e.RequestReference);
        AssertOptionalText(name, root, "expectationRef", e.ExpectationReference);
        AssertOptionalText(name, root, "policyRef", e.PolicyReference);
        AssertOptionalText(name, root, "factsRef", e.FactsReference);
        AssertOptionalText(name, root, "engineRef", e.EngineReference);
        AssertOptionalText(name, root, "packRef", e.PackReference);
        AssertOptionalText(name, root, "disposition", e.Disposition == AuditDisposition.None ? null : Camel(e.Disposition));
        AssertOptionalText(name, root, "comparison", e.Comparison == AuditComparison.None ? null : Camel(e.Comparison));
        AssertOptionalText(name, root, "outcome", e.ObservedOutcome == AuditObservedOutcome.None ? null : Camel(e.ObservedOutcome));
        AssertOptionalText(name, root, "expectationLink", e.ExpectationLink == AuditExpectationLink.Unspecified ? null : Camel(e.ExpectationLink));

        Assert.AreEqual(e.ActionWithheld, root.TryGetProperty("withheld", out JsonElement withheld) && withheld.GetBoolean(), $"{name}: withheld");
        AssertList(name, root, "findings", e.FindingCodes);
        AssertList(name, root, "gaps", e.GapCodes);
        AssertList(name, root, "evidence", e.EvidenceReferences);
    }

    // The record names enum values in lower camel case: NotRun is "notRun". Derived here by rule, not copied from the library.
    private static string Camel<T>(T value)
        where T : struct, Enum
    {
        string name = value.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    private static void AssertOptionalText(string name, JsonElement root, string member, string? expected)
    {
        if (expected is null)
        {
            Assert.IsFalse(root.TryGetProperty(member, out _), $"{name}: {member} must be omitted");
        }
        else
        {
            Assert.AreEqual(expected, root.GetProperty(member).GetString(), $"{name}: {member}");
        }
    }

    private static void AssertList(string name, JsonElement root, string member, ImmutableArray<string> expected)
    {
        if (expected.Length == 0)
        {
            Assert.IsFalse(root.TryGetProperty(member, out _), $"{name}: an empty {member} list must be omitted");
            return;
        }

        string?[] actual = [.. root.GetProperty(member).EnumerateArray().Select(x => x.GetString())];
        CollectionAssert.AreEqual(expected.ToArray(), actual, $"{name}: {member}");
    }

    [TestMethod]
    public void ADestinationShorterThanTheRecord_Throws_AndNothingIsWritten()
    {
        Web3AuditEvent e = (EventSpec.Decision() with { FindingCodes = ["TX-01"] }).Build();
        int size = e.GetCanonicalEncodedSize();

        foreach (int length in new[] { 0, 1, size / 2, size - 1 })
        {
            byte[] destination = new byte[length];
            Array.Fill(destination, Canary);

            ArgumentException ex = Assert.ThrowsExactly<ArgumentException>(() => AuditCanonicalEncoder.Write(e, destination), $"length {length}");

            Assert.AreEqual("destination", ex.ParamName);
            AssertUntouched(destination, $"length {length}: a too-short destination must be left untouched");
        }
    }

    [TestMethod]
    public void ASliceOfALargerBuffer_IsNeverWrittenBeyond()
    {
        Web3AuditEvent e = EventSpec.Decision().Build();
        int size = e.GetCanonicalEncodedSize();
        byte[] big = new byte[size + 32];
        Array.Fill(big, Canary);

        Assert.ThrowsExactly<ArgumentException>(() => AuditCanonicalEncoder.Write(e, big.AsSpan(0, size - 1)));
        AssertUntouched(big, "a refused write touches nothing, inside or beyond the slice");

        Assert.AreEqual(size, AuditCanonicalEncoder.Write(e, big.AsSpan(4, size)));
        AssertUntouched(big.AsSpan(0, 4), "bytes before the slice are untouched");
        AssertUntouched(big.AsSpan(4 + size), "bytes after the slice are untouched");
        Assert.IsTrue(Encoding.UTF8.GetBytes(ReferenceEncoder.Encode(e)).AsSpan().SequenceEqual(big.AsSpan(4, size)));
    }

    [TestMethod]
    public void ANullEvent_Throws()
    {
        ArgumentNullException ex = Assert.ThrowsExactly<ArgumentNullException>(() => AuditCanonicalEncoder.Write(null!, new byte[512]));

        Assert.AreEqual("entry", ex.ParamName);
    }

    [TestMethod]
    public void WritingTheRecord_AllocatesNothing()
    {
        Web3AuditEvent e = (EventSpec.Decision() with
        {
            ParentEventId = "evt-parent", FindingCodes = ["TX-01", "TX-02"], GapCodes = ["G1"], EvidenceReferences = ["e:1", "e:2"], ActionWithheld = true,
        }).Build();
        byte[] destination = new byte[e.GetCanonicalEncodedSize()];

        // Warm up: the first call caches the size and fingerprint on the event and may JIT.
        for (int i = 0; i < 50; i++)
        {
            AuditCanonicalEncoder.Write(e, destination);
        }

        // The counter is per thread, but a one-off cost on this thread (tiered JIT finishing, a lazily created runtime object, a test
        // host event under load) can land inside one batch. An encoder that allocates does so in every call, so it allocates in every
        // batch: the smallest batch is exact for the encoder and immune to a one-off. The assertion stays zero bytes.
        long allocated = long.MaxValue;
        List<long> batches = [];
        for (int batch = 0; batch < 20; batch++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
            {
                AuditCanonicalEncoder.Write(e, destination);
            }

            long inBatch = GC.GetAllocatedBytesForCurrentThread() - before;
            batches.Add(inBatch);
            allocated = Math.Min(allocated, inBatch);
        }

        Assert.AreEqual(0L, allocated, $"the encoder writes into the caller's span and allocates nothing; bytes per batch of 1000 calls: {string.Join(", ", batches)}");
    }
}
