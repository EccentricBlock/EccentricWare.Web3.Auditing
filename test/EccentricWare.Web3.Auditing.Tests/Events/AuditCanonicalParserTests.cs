using System.Text;

namespace EccentricWare.Web3.Auditing.Tests.Events;

/// <summary>
/// The strict parser accepts exactly what the canonical encoder produces. It is checked against the independent
/// <see cref="ReferenceEncoder"/> for valid records, and against hand-written and seeded random damage for everything else: no
/// input may throw, and a parsed record must re-encode to the input byte for byte.
/// </summary>
[TestClass]
public sealed class AuditCanonicalParserTests
{
    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static EventSpec FullDecision() => EventSpec.Decision() with
    {
        ParentEventId = "evt-parent", ActionWithheld = true, Disposition = AuditDisposition.Deny, Comparison = AuditComparison.Mismatch,
        FindingCodes = ["AMOUNT_MISMATCH", "TX-01"], GapCodes = ["PRIOR_ALLOWANCE_MISSING"], EvidenceReferences = ["evidence:capture-17", "evidence:facts-12"],
    };

    private static string Full => ReferenceEncoder.Encode(FullDecision().Build());

    private static void AssertParsesTo(Web3AuditEvent expected)
    {
        byte[] record = Utf8(ReferenceEncoder.Encode(expected));

        AuditRecordParseResult result = AuditCanonicalParser.Parse(record, out Web3AuditEvent? parsed);

        Assert.AreEqual(AuditRecordParseResult.Parsed, result, Encoding.UTF8.GetString(record));
        Assert.AreEqual(expected, parsed, Encoding.UTF8.GetString(record));
        Assert.AreEqual(expected.ContentFingerprint, parsed!.ContentFingerprint);
    }

    private static void AssertRejected(AuditRecordParseResult expected, ReadOnlySpan<byte> record, string why)
    {
        AuditRecordParseResult result = AuditCanonicalParser.Parse(record, out Web3AuditEvent? parsed);

        Assert.AreEqual(expected, result, why);
        Assert.IsNull(parsed, why);
    }

    private static void AssertCorrupt(string record, string why) => AssertRejected(AuditRecordParseResult.Corrupt, Utf8(record), why);

    // Replaces the first occurrence, and proves the text to damage was there.
    private static string Damage(string record, string old, string replacement)
    {
        int at = record.IndexOf(old, StringComparison.Ordinal);
        Assert.IsGreaterThanOrEqualTo(0, at, $"'{old}' is not in the record");
        return string.Concat(record.AsSpan(0, at), replacement, record.AsSpan(at + old.Length));
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheResultsZeroValue_IsCorrupt() => Assert.AreEqual(AuditRecordParseResult.Corrupt, default(AuditRecordParseResult));

    [TestMethod]
    [Timeout(60_000)]
    public void EveryShapeOfValidAsciiEvent_ParsesBackToAnEqualEvent()
    {
        AssertParsesTo(EventSpec.Smallest().Build());
        AssertParsesTo(EventSpec.Verification().Build());
        AssertParsesTo(EventSpec.Decision().Build());
        AssertParsesTo(EventSpec.Outcome().Build());
        AssertParsesTo(FullDecision().Build());
        AssertParsesTo((FullDecision() with
        {
            FindingCodes = [.. Enumerable.Range(0, 16).Select(i => $"F{i}")],
            GapCodes = [.. Enumerable.Range(0, 16).Select(i => $"G{i}")],
            EvidenceReferences = [.. Enumerable.Range(0, 8).Select(i => $"e:{i}")],
        }).Build());

        foreach (EventSpec spec in EnumEncodingCoverageTests.Specs())
        {
            AssertParsesTo(spec.Build());
        }

        foreach ((string _, (EventSpec baseline, EventSpec variant)[] pairs) in EventVariants.Table())
        {
            foreach ((EventSpec baseline, EventSpec variant) in pairs)
            {
                AssertParsesTo(baseline.Build());
                AssertParsesTo(variant.Build());
            }
        }

        foreach (int item in new[] { 0, 1, 9, 10, int.MaxValue })
        {
            AssertParsesTo((EventSpec.Decision() with { ItemOrdinal = item }).Build());
        }

        foreach (long ms in new long[] { 0, 1, 9, 10, 1_766_485_815_123, 253_402_300_799_999 })
        {
            AssertParsesTo((EventSpec.Decision() with { ObservedAt = DateTimeOffset.FromUnixTimeMilliseconds(ms) }).Build());
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheLargestAndRandomMultibyteEvents_ParseBackToAnEqualEvent()
    {
        TestEnv.RequireNonAsciiIdentifiers(); // these events use non-ASCII identifiers

        AssertParsesTo(MaximalEvents.Spec().Build());
        AssertParsesTo(MaximalEvents.VerificationSpec().Build());
        AssertParsesTo(MaximalEvents.OutcomeSpec().Build());
        foreach (Web3AuditEvent entry in RandomEvents.Generate(3000, seed: 23))
        {
            AssertParsesTo(entry);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ANonAsciiRecord_IsParsedOnlyWhenTheRuntimeCanCheckNormalisation()
    {
        byte[] record = Utf8(Damage(ReferenceEncoder.Encode(EventSpec.Decision().Build()), "tenant-a", "caf\u00E9"));

        AuditRecordParseResult result = AuditCanonicalParser.Parse(record, out _);

        // Under invariant globalization the constructor fails closed on non-ASCII identifiers, so the parser does too.
        Assert.AreEqual(TestEnv.RuntimeCanNormalise ? AuditRecordParseResult.Parsed : AuditRecordParseResult.Corrupt, result);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void EveryTruncationOfARecord_IsCorrupt()
    {
        byte[] record = Utf8(Full);
        for (int length = 0; length < record.Length; length++)
        {
            AssertRejected(AuditRecordParseResult.Corrupt, record.AsSpan(0, length), $"the first {length} bytes");
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void AnythingBeforeOrAfterTheRecord_IsCorrupt()
    {
        AssertCorrupt(Full + " ", "a trailing space");
        AssertCorrupt(Full + "\n", "a trailing newline, as a JSONL line carries");
        AssertCorrupt(Full + "}", "a trailing brace");
        AssertCorrupt(Full + "\0", "a trailing NUL");
        AssertCorrupt(Full + Full, "two records");
        AssertCorrupt(" " + Full, "a leading space");
        AssertCorrupt("\uFEFF" + Full, "a byte order mark");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ANonCanonicalSpelling_IsCorrupt()
    {
        AssertCorrupt(Damage(Full, "\"kind\":", "\"kind\": "), "a space after a colon");
        AssertCorrupt(Damage(Full, ",\"scope\"", ", \"scope\""), "a space after a comma");
        AssertCorrupt(Damage(Full, "tenant-a", "tenant\\u002Da"), "an escaped character");
        AssertCorrupt(Damage(Full, "\"scope\":\"tenant-a\",\"producer\":\"security.engine\"", "\"producer\":\"security.engine\",\"scope\":\"tenant-a\""), "two members swapped");
        AssertCorrupt(Damage(Full, "\"disposition\":\"deny\",\"comparison\":\"mismatch\"", "\"comparison\":\"mismatch\",\"disposition\":\"deny\""), "two optional members swapped");
        AssertCorrupt(Damage(Full, ",\"producer\"", ",\"scope\":\"tenant-a\",\"producer\""), "a duplicate member");
        AssertCorrupt(Damage(Full, "]}", "],\"evidence\":[\"evidence:x\"]}"), "a duplicate list");
        AssertCorrupt(Damage(Full, "]}", "],\"note\":\"x\"}"), "an unknown member");
        AssertCorrupt(Damage(Full, "\"withheld\":true", "\"withheld\":false"), "withheld written when false");
        AssertCorrupt(Damage(ReferenceEncoder.Encode(EventSpec.Decision().Build()), "}", ",\"findings\":[]}"), "an empty list written");
        AssertCorrupt(Damage(Full, "[\"AMOUNT_MISMATCH\",\"TX-01\"]", "[\"AMOUNT_MISMATCH\",\"TX-01\",]"), "a comma before the end of a list");
        AssertCorrupt(Damage(Full, "[\"AMOUNT_MISMATCH\",\"TX-01\"]", "[\"AMOUNT_MISMATCH\" \"TX-01\"]"), "a list without its comma");
        AssertCorrupt(Damage(Full, "[\"AMOUNT_MISMATCH\",\"TX-01\"]", "[\"AMOUNT_MISMATCH\",\"TX-01\""), "a list that is not closed");
        AssertCorrupt(Damage(Full, "\"item\":0", "\"item\":00"), "a leading zero");
        AssertCorrupt(Damage(Full, "\"item\":0", "\"item\":+0"), "a plus sign");
        AssertCorrupt(Damage(Full, "\"item\":0", "\"item\":-0"), "a minus sign");
        AssertCorrupt(Damage(Full, "\"item\":0", "\"item\":0.0"), "a fraction");
        AssertCorrupt(Damage(Full, "\"item\":0", "\"item\":0e0"), "an exponent");
        AssertCorrupt(Damage(Full, "\"item\":0", "\"item\":\"0\""), "a number written as text");
        AssertCorrupt(Damage(Full, "\"item\":0", "\"item\":"), "no digits");
        AssertCorrupt(Damage(Full, "{\"v\":1", "{\"V\":1"), "another spelling of a key");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void AMissingRequiredMember_IsCorrupt()
    {
        string record = ReferenceEncoder.Encode(EventSpec.Decision().Build());
        foreach (string member in new[] { "\"kind\":\"decision\",", "\"scope\":\"tenant-a\",", "\"producer\":\"security.engine\",", "\"eventId\":\"evt-0001\",", "\"operationId\":\"op-0001\",", "\"item\":0,", "\"attemptId\":\"attempt-1\",", "\"observedAt\":1798021815123," })
        {
            AssertCorrupt(Damage(record, member, string.Empty), "without " + member);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void AValueTheConstructorRejects_IsCorrupt_AndNothingIsThrown()
    {
        AssertCorrupt(Damage(Full, "tenant-a", string.Empty), "an empty identifier");
        AssertCorrupt(Damage(Full, "tenant-a", new string('z', 65)), "an identifier of 65 bytes");
        AssertCorrupt(Damage(Full, "tenant-a", "-tenant"), "an identifier that starts with a joiner");
        AssertCorrupt(Damage(Full, "tenant-a", "secretary"), "a credential marker");
        AssertCorrupt(Damage(Full, "tenant-a", "\u212B"), "a letter that is not in normalisation form C");
        AssertCorrupt(Damage(Full, "TX-01", "Z" + new string('z', 48)), "a code of 49 characters");
        AssertCorrupt(Damage(Full, "TX-01", "AMOUNT_MISMATCH"), "a duplicate code");
        AssertCorrupt(Damage(Full, "\"decision\"", "\"verdict\""), "an unknown kind");
        AssertCorrupt(Damage(Full, "\"deny\"", "\"refuse\""), "an unknown disposition");
        AssertCorrupt(Damage(Full, "\"mismatch\"", "\"Mismatch\""), "a comparison in another case");
        AssertCorrupt(Damage(Full, "\"linked\"", "\"loose\""), "an unknown expectation link");
        AssertCorrupt(Damage(Full, ",\"disposition\":\"deny\"", string.Empty), "a decision without a disposition");
        AssertCorrupt(Damage(Full, "\"decision\"", "\"verification\""), "a verification with decision fields");
        AssertCorrupt(Damage(Full, "evt-parent", "evt-0001"), "an event that is its own parent");
        string outcome = ReferenceEncoder.Encode(EventSpec.Outcome().Build());
        AssertCorrupt(Damage(outcome, "\"succeeded\"", "\"done\""), "an unknown outcome");
        AssertCorrupt(Damage(outcome, ",\"parentEventId\":\"evt-0001\"", string.Empty), "an outcome without a parent");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void AListBeyondItsLimit_IsCorrupt_AndNothingIsThrown()
    {
        string codes = string.Join(",", Enumerable.Range(0, 17).Select(i => $"\"F{i}\""));
        string references = string.Join(",", Enumerable.Range(0, 9).Select(i => $"\"e:{i}\""));
        string record = ReferenceEncoder.Encode(EventSpec.Decision().Build());

        AssertCorrupt(Damage(record, "}", $",\"findings\":[{codes}]}}"), "seventeen finding codes");
        AssertCorrupt(Damage(record, "}", $",\"gaps\":[{codes}]}}"), "seventeen gap codes");
        AssertCorrupt(Damage(record, "}", $",\"evidence\":[{references}]}}"), "nine evidence references");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ANumberOutOfRange_IsCorrupt_AndNothingIsThrown()
    {
        AssertCorrupt(Damage(Full, "\"item\":0", "\"item\":2147483648"), "one past the largest item ordinal");
        AssertCorrupt(Damage(Full, "\"item\":0", "\"item\":4294967296"), "an item ordinal that truncates to zero");
        AssertCorrupt(Damage(Full, "1798021815123", "253402300800000"), "one past the last instant");
        AssertCorrupt(Damage(Full, "1798021815123", new string('9', 40)), "a time longer than any integer");
        AssertCorrupt(Damage(Full, "1798021815123", "18446744073709551617"), "a time that wraps");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void InvalidUtf8_IsCorrupt()
    {
        byte[] good = Utf8(Full);
        int inValue = Full.IndexOf("tenant-a", StringComparison.Ordinal) + 1;
        int inKey = Full.IndexOf("producer", StringComparison.Ordinal);
        foreach (int at in new[] { inValue, inKey })
        {
            foreach (byte[] bad in new byte[][] { [0xFF], [0x80], [0xC0, 0xAF], [0xED, 0xA0, 0x80], [0xF4, 0x90, 0x80, 0x80] })
            {
                byte[] record = [.. good.AsSpan(0, at), .. bad, .. good.AsSpan(at + bad.Length)];
                AssertRejected(AuditRecordParseResult.Corrupt, record, $"{Convert.ToHexString(bad)} at {at}");
            }
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ARecordOverTheSizeLimit_IsCorrupt()
    {
        string record = Full + new string(' ', AuditCanonicalParser.MaxRecordBytes + 1 - Full.Length);
        Assert.AreEqual(4097, record.Length);

        AssertCorrupt(record, "4,097 bytes");
        AssertCorrupt(Damage(Full, "tenant-a", new string('z', 100_000)), "one very long value");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ARecordOverTheSizeLimit_IsRefusedBeforeAnyValueIsRead()
    {
        // The limit bounds what a damaged row can cost: without it this value would become a string of 200 KB.
        byte[] record = Utf8(Damage(Full, "tenant-a", new string('z', 100_000)));
        long smallest = long.MaxValue;
        for (int batch = 0; batch < 20; batch++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            AuditCanonicalParser.Parse(record, out _);
            smallest = Math.Min(smallest, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.AreEqual(0, smallest);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheSizeLimit_IsAboveTheLargestValidRecord()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        Assert.IsLessThan(AuditCanonicalParser.MaxRecordBytes, MaximalEvents.DecisionSize());
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ALaterSchemaVersion_IsUnsupported_AndNothingElseIsInterpreted()
    {
        foreach (string record in new[] { Damage(Full, "{\"v\":1", "{\"v\":2"), "{\"v\":2}", "{\"v\":10,\"anything\":[", "{\"v\":2," + new string('x', 10_000), "{\"v\":999999999999999999}" })
        {
            AssertRejected(AuditRecordParseResult.UnsupportedSchemaVersion, Utf8(record), record[..Math.Min(record.Length, 40)]);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void AVersionThatIsNotAPlainLaterNumber_IsCorrupt()
    {
        foreach (string record in new[]
        {
            Damage(Full, "{\"v\":1", "{\"v\":0"), Damage(Full, "{\"v\":1", "{\"v\":01"), "{\"v\":02,", "{\"v\":2", "{\"v\":2x", "{\"v\": 2,", "{\"v\":-2,", "{\"v\":\"2\",",
            "{\"v\":18446744073709551618,", "{\"v\":}", "{\"ver\":2,",
        })
        {
            AssertCorrupt(record, record[..Math.Min(record.Length, 40)]);
        }
    }

    [TestMethod]
    [Timeout(120_000)]
    public void RandomDamage_NeverThrows_AndOnlyACanonicalRecordIsEverParsed()
    {
        const int Seed = 4242;
        Random random = new(Seed);
        byte[][] originals =
        [
            Utf8(Full), Utf8(ReferenceEncoder.Encode(EventSpec.Outcome().Build())), Utf8(ReferenceEncoder.Encode(EventSpec.Smallest().Build())),
            Utf8(ReferenceEncoder.Encode(EventSpec.Verification().Build())),
        ];
        int parsedAfterDamage = 0;

        for (int iteration = 0; iteration < 60_000; iteration++)
        {
            byte[] original = originals[random.Next(originals.Length)];
            List<byte> bytes = [.. original];
            for (int edit = random.Next(1, 4); edit > 0 && bytes.Count > 0; edit--)
            {
                int at = random.Next(bytes.Count);
                switch (random.Next(5))
                {
                    case 0: bytes[at] = (byte)random.Next(256); break;
                    case 1: bytes[at] = original[random.Next(original.Length)]; break;
                    case 2: bytes.RemoveAt(at); break;
                    case 3: bytes.Insert(at, original[random.Next(original.Length)]); break;
                    default: bytes.InsertRange(at, original.Skip(random.Next(original.Length)).Take(random.Next(1, 40))); break;
                }
            }

            byte[] record = [.. bytes];
            string context = $"seed {Seed}, iteration {iteration}: {Convert.ToBase64String(record)}";
            AuditRecordParseResult result;
            Web3AuditEvent? parsed;
            try
            {
                result = AuditCanonicalParser.Parse(record, out parsed);
            }
            catch (Exception exception)
            {
                Assert.Fail($"{context} threw {exception.GetType().Name}");
                return;
            }

            if (result == AuditRecordParseResult.Parsed)
            {
                Assert.AreEqual(Convert.ToHexString(record), Convert.ToHexString(Utf8(ReferenceEncoder.Encode(parsed!))), context);
                parsedAfterDamage += record.AsSpan().SequenceEqual(original) ? 0 : 1;
            }
            else
            {
                Assert.IsNull(parsed, context);
            }
        }

        Assert.IsGreaterThan(0, parsedAfterDamage, "some damage yields a different valid record, so the canonical check was exercised");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void Parsing_AllocatesNoMoreThanBuildingTheEventFromNewStrings()
    {
        // The representative decision of the measurements: every decision input, two findings, one gap, two evidence references.
        Web3AuditEvent sample = FullDecision().Build();
        byte[] record = Utf8(ReferenceEncoder.Encode(sample));
        string[] findings = [.. sample.FindingCodes];
        string[] gaps = [.. sample.GapCodes];
        string[] evidence = [.. sample.EvidenceReferences];

        static string Fresh(string value) => new(value.AsSpan());

        static void FreshAll(string[] into, ImmutableArray<string> from)
        {
            for (int i = 0; i < into.Length; i++)
            {
                into[i] = Fresh(from[i]);
            }
        }

        long Build()
        {
            FreshAll(findings, sample.FindingCodes);
            FreshAll(gaps, sample.GapCodes);
            FreshAll(evidence, sample.EvidenceReferences);
            Web3AuditEvent built = new(
                sample.Kind, Fresh(sample.Scope), Fresh(sample.Producer), Fresh(sample.EventId), Fresh(sample.OperationId), sample.ItemOrdinal, Fresh(sample.AttemptId), sample.ObservedAt,
                Fresh(sample.ParentEventId!), sample.Disposition, sample.Comparison, sample.ActionWithheld, sample.ObservedOutcome, sample.ExpectationLink,
                Fresh(sample.RequestReference!), Fresh(sample.ExpectationReference!), Fresh(sample.PolicyReference!), Fresh(sample.FactsReference!), Fresh(sample.EngineReference!), Fresh(sample.PackReference!),
                findings, gaps, evidence);
            return built.GetCanonicalEncodedSize();
        }

        long Parse() => AuditCanonicalParser.Parse(record, out Web3AuditEvent? parsed) == AuditRecordParseResult.Parsed ? parsed!.GetCanonicalEncodedSize() : -1;

        Assert.AreEqual(record.Length, Parse());

        static long SmallestBatch(Func<long> call)
        {
            long smallest = long.MaxValue;
            long total = 0;
            for (int batch = 0; batch < 20; batch++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 1000; i++)
                {
                    total += call();
                }

                smallest = Math.Min(smallest, GC.GetAllocatedBytesForCurrentThread() - before);
            }

            Assert.IsGreaterThan(0, total);
            return smallest / 1000;
        }

        long building = SmallestBatch(Build);
        long parsing = SmallestBatch(Parse);

        Assert.IsLessThanOrEqualTo(building, parsing, $"parsing allocates {parsing} B, building the same event {building} B");
        Assert.IsLessThanOrEqualTo(1536, parsing, $"parsing allocates {parsing} B per record");
    }
}
