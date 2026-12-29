using System.Reflection;
using System.Text;
using System.Text.Json;

namespace EccentricWare.Web3.Auditing.Tests.Events;

[TestClass]
public sealed class EncodedSizeTests
{
    private static EventSpec Smallest() => EventSpec.Smallest();

    [TestMethod]
    public void MeasuringAndFingerprintingAnEvent_AllocatesNothing()
    {
        // The smallest event is ASCII, so it is measured under invariant globalisation too. The maximal events set every field,
        // with multibyte text and full lists.
        AssertFirstReadsAllocateNothing(Smallest());
        TestEnv.RequireNonAsciiIdentifiers();
        foreach (EventSpec spec in new[] { MaximalEvents.Spec(), MaximalEvents.VerificationSpec(), MaximalEvents.OutcomeSpec() })
        {
            AssertFirstReadsAllocateNothing(spec);
        }

        static void AssertFirstReadsAllocateNothing(EventSpec spec)
        {
            // The first read of either value runs the pass and fills the cache, so every call gets an event nothing has measured,
            // and every other call reads the fingerprint first.
            Web3AuditEvent[] events = [.. Enumerable.Range(0, 20_000).Select(_ => spec.Build())]; // 20 batches of 1,000
            int next = 0;
            long allocated = Allocations.SmallestBatch(i =>
            {
                Web3AuditEvent e = events[next++];
                if (i % 2 == 0)
                {
                    e.GetCanonicalEncodedSize();
                }

                _ = e.ContentFingerprint;
                e.GetCanonicalEncodedSize();
            });

            Assert.AreEqual(0L, allocated, events[0].Kind.ToString());
        }
    }

    [TestMethod]
    public void TheSizeAndTheFingerprint_AreReadFromTheCacheAfterTheFirstPass()
    {
        // A second pass gives the same values and allocates nothing, so only the cache itself can show whether it was read: the
        // test overwrites the two private fields with values no pass would produce.
        foreach (bool sizeFirst in new[] { true, false })
        {
            Web3AuditEvent e = Smallest().Build();
            _ = sizeFirst ? (ulong)e.GetCanonicalEncodedSize() : e.ContentFingerprint;
            Overwrite(e, "_encodedSize", 1);
            Overwrite(e, "_contentFingerprint", 2UL);

            Assert.AreEqual(1, e.GetCanonicalEncodedSize());
            Assert.AreEqual(2UL, e.ContentFingerprint);
        }

        static void Overwrite(Web3AuditEvent e, string field, object value)
        {
            FieldInfo? cache = typeof(Web3AuditEvent).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(cache, field + " is the field that caches the pass: rename it here too");
            cache.SetValue(e, value);
        }
    }

    [TestMethod]
    public void SmallestEvent_HasTheDocumentedWorkedExampleSize()
    {
        Web3AuditEvent e = Smallest().Build();

        const string expected =
            "{\"v\":1,\"kind\":\"verification\",\"scope\":\"s\",\"producer\":\"p\",\"eventId\":\"e\",\"operationId\":\"o\",\"item\":0,\"attemptId\":\"a\",\"observedAt\":0}";
        Assert.AreEqual(expected, ReferenceEncoder.Encode(e));
        Assert.AreEqual(Encoding.UTF8.GetByteCount(expected), e.GetCanonicalEncodedSize());
        Assert.AreEqual(128, e.GetCanonicalEncodedSize());
    }

    [TestMethod]
    public async Task Writer_WithTheMinimumLimit_AcceptsTheSmallestEventAndRejectsOneByteMore()
    {
        MemoryAuditWriter writer = TestEvents.Writer(
            maxEventBytes: MemoryAuditWriterOptions.MinimumEventBytes, maxEvents: 4, maxTotalBytes: 1024);

        AuditReceipt smallest = await writer.WriteAsync(Smallest().Build(), CancellationToken.None);
        Assert.AreEqual(AuditReceiptStatus.Accepted, smallest.Status);

        // A two-character scope adds one byte, so the event is 129 bytes and is over the limit.
        AuditReceipt larger = await writer.WriteAsync((Smallest() with { Scope = "ss" }).Build(), CancellationToken.None);
        Assert.AreEqual(AuditReceiptStatus.Failed, larger.Status);
        Assert.AreEqual(AuditReceiptReason.EventTooLarge, larger.Reason);
        Assert.HasCount(1, writer.GetRetainedEvents());
    }

    [TestMethod]
    public void MinimumEventBytes_IsExactlyTheSmallestValidEvent()
    {
        Assert.AreEqual(MemoryAuditWriterOptions.MinimumEventBytes, Smallest().Build().GetCanonicalEncodedSize());
        Assert.AreEqual(MemoryAuditWriterOptions.MinimumEventBytes, ReferenceEncoder.EncodedBytes(Smallest().Build()));

        // Every other valid shape is at least as large: a decision adds members, a longer identifier adds bytes.
        Assert.IsGreaterThan(MemoryAuditWriterOptions.MinimumEventBytes, (Smallest() with { Kind = Web3AuditEventKind.Decision, Disposition = AuditDisposition.Allow }).Build().GetCanonicalEncodedSize());
        Assert.IsGreaterThan(MemoryAuditWriterOptions.MinimumEventBytes, (Smallest() with { Scope = "ss" }).Build().GetCanonicalEncodedSize());
    }

    [TestMethod]
    public void DecisionWorkedExample_MatchesTheReadmeFigure()
    {
        Web3AuditEvent e = new(
            Web3AuditEventKind.Decision,
            "tenant-a",
            "security",
            "evt-1",
            "op-1",
            0,
            "att-1",
            new DateTimeOffset(2026, 12, 23, 10, 30, 15, 123, TimeSpan.Zero),
            disposition: AuditDisposition.Allow,
            comparison: AuditComparison.Match,
            findingCodes: ["TX-01"]);

        const string expected =
            "{\"v\":1,\"kind\":\"decision\",\"scope\":\"tenant-a\",\"producer\":\"security\",\"eventId\":\"evt-1\",\"operationId\":\"op-1\",\"item\":0,\"attemptId\":\"att-1\",\"observedAt\":1798021815123,\"disposition\":\"allow\",\"comparison\":\"match\",\"findings\":[\"TX-01\"]}";
        Assert.AreEqual(expected, ReferenceEncoder.Encode(e));
        Assert.AreEqual(Encoding.UTF8.GetByteCount(expected), e.GetCanonicalEncodedSize());
    }

    [TestMethod]
    public void MultibyteWorkedExample_CountsBytesNotCharacters()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        Web3AuditEvent ascii = (Smallest() with { Scope = "cafe" }).Build();
        Web3AuditEvent twoByte = (Smallest() with { Scope = "caf\u00E9" }).Build();
        Web3AuditEvent threeByte = (Smallest() with { Scope = "\u65E5\u672C" }).Build();
        Web3AuditEvent fourByte = (Smallest() with { Scope = "\U0001D49C" }).Build();

        Assert.AreEqual(128 + 3, ascii.GetCanonicalEncodedSize());
        Assert.AreEqual(128 + 4, twoByte.GetCanonicalEncodedSize()); // one extra byte for the two-byte character
        Assert.AreEqual(128 + 5, threeByte.GetCanonicalEncodedSize()); // 6 bytes for 2 characters, replacing 1
        Assert.AreEqual(128 + 3, fourByte.GetCanonicalEncodedSize()); // 4 bytes for 1 UTF-16 pair, replacing 1
    }

    [TestMethod]
    public void Model_AgreesWithTheIndependentEncoder_ForEveryKindAndOptionalField()
    {
        List<Web3AuditEvent> events = [];
        events.Add(Smallest().Build());
        events.Add(EventSpec.Verification().Build());
        events.Add((EventSpec.Verification() with { Comparison = AuditComparison.NotRequested, FindingCodes = ["A"], GapCodes = ["G", "H"], EvidenceReferences = ["e:1", "e:2", "e:3"] }).Build());
        events.Add(EventSpec.Decision().Build());
        events.Add((EventSpec.Decision() with { ActionWithheld = true, Disposition = AuditDisposition.Unknown, ParentEventId = "evt-p", ExpectationLink = AuditExpectationLink.SuppliedIncomplete }).Build());
        events.Add(EventSpec.Outcome().Build());
        events.Add((EventSpec.Outcome() with { ObservedOutcome = AuditObservedOutcome.NotDispatched, GapCodes = ["OUTCOME_UNCONFIRMED"] }).Build());

        foreach (AuditDisposition d in Enum.GetValues<AuditDisposition>().Where(d => d != AuditDisposition.None))
        {
            events.Add((EventSpec.Decision() with { Disposition = d }).Build());
        }

        foreach (AuditComparison c in Enum.GetValues<AuditComparison>())
        {
            events.Add((EventSpec.Decision() with { Comparison = c }).Build());
        }

        foreach (AuditExpectationLink l in Enum.GetValues<AuditExpectationLink>())
        {
            events.Add((EventSpec.Decision() with { ExpectationLink = l }).Build());
        }

        foreach (AuditObservedOutcome o in Enum.GetValues<AuditObservedOutcome>().Where(o => o != AuditObservedOutcome.None))
        {
            events.Add((EventSpec.Outcome() with { ObservedOutcome = o }).Build());
        }

        foreach (int item in new[] { 0, 9, 10, 99, 100, int.MaxValue })
        {
            events.Add((EventSpec.Decision() with { ItemOrdinal = item }).Build());
        }

        foreach (long ms in new long[] { 0, 9, 10, 999, 1000, 1_766_485_815_123, 253_402_300_799_999 })
        {
            events.Add((EventSpec.Decision() with { ObservedAt = DateTimeOffset.FromUnixTimeMilliseconds(ms) }).Build());
        }

        foreach (Web3AuditEvent e in events)
        {
            string json = ReferenceEncoder.Encode(e);
            Assert.AreEqual(Encoding.UTF8.GetByteCount(json), e.GetCanonicalEncodedSize(), json);
        }
    }

    [TestMethod]
    public void Model_AgreesWithTheIndependentEncoder_ForRandomEventsWithMultibyteValues()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        int count = 0;
        foreach (Web3AuditEvent e in RandomEvents.Generate(2000, 20261223))
        {
            string json = ReferenceEncoder.Encode(e);
            Assert.AreEqual(Encoding.UTF8.GetByteCount(json), e.GetCanonicalEncodedSize(), json);
            count++;
        }

        Assert.AreEqual(2000, count);
    }

    [TestMethod]
    public void SchemaVersion_IsOne_SoTheIndependentEncoderMayUseALiteral()
    {
        Assert.AreEqual(1, Web3AuditEvent.CurrentSchemaVersion);
        Assert.AreEqual(1, EventSpec.Decision().Build().SchemaVersion);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ConcurrentFirstUse_OfSizeAndFingerprint_YieldsIdenticalValuesOnEveryThread()
    {
        for (int round = 0; round < 200; round++)
        {
            Web3AuditEvent e = (EventSpec.Decision() with { FindingCodes = ["A", "B"], EventId = $"evt-{round}" }).Build();
            int expected = ReferenceEncoder.EncodedBytes(e);
            ulong expectedFingerprint = Fnv.Hash64(System.Text.Encoding.UTF8.GetBytes(ReferenceEncoder.Encode(e)));
            using Barrier barrier = new(8);

            (int Size, ulong Fingerprint)[] results = Enumerable.Range(0, 8).Select(i => Task.Factory.StartNew(
                () =>
                {
                    barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                    if (i % 2 == 0)
                    {
                        int size = e.GetCanonicalEncodedSize();
                        return (size, e.ContentFingerprint);
                    }

                    ulong fingerprint = e.ContentFingerprint;
                    return (e.GetCanonicalEncodedSize(), fingerprint);
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default)).ToArray().Select(t => t.GetAwaiter().GetResult()).ToArray();

            foreach ((int size, ulong fingerprint) in results)
            {
                Assert.AreEqual(expected, size);
                Assert.AreEqual(expectedFingerprint, fingerprint);
            }
        }
    }

    [TestMethod]
    public void CanonicalRecord_IsValidJson_WhoseValuesNeedNoEscaping()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        // Because identifiers and codes are restricted, the naive text is valid JSON and parses back to the same values.
        Web3AuditEvent e = (EventSpec.Decision() with
        {
            Scope = "caf\u00E9-\u65E5\u672C-\U0001D49C",
            FindingCodes = ["TX-01"],
            EvidenceReferences = ["evidence:\u00FC"],
        }).Build();

        using JsonDocument doc = JsonDocument.Parse(ReferenceEncoder.Encode(e));
        JsonElement root = doc.RootElement;

        Assert.AreEqual(e.Scope, root.GetProperty("scope").GetString());
        Assert.AreEqual(e.EventId, root.GetProperty("eventId").GetString());
        Assert.AreEqual(e.ObservedAt.ToUnixTimeMilliseconds(), root.GetProperty("observedAt").GetInt64());
        Assert.AreEqual("TX-01", root.GetProperty("findings")[0].GetString());
        Assert.AreEqual("evidence:\u00FC", root.GetProperty("evidence")[0].GetString());
    }

    [TestMethod]
    public void LargestValidDecision_FitsTheDefaultPerEventLimit()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        Web3AuditEvent e = MaximalEvents.Spec().Build();
        int size = e.GetCanonicalEncodedSize();

        Assert.AreEqual(ReferenceEncoder.EncodedBytes(e), size);
        Assert.IsLessThan(MemoryAuditWriterOptions.DefaultMaxEventBytes, size, $"worst-case event is {size} bytes");
        Assert.AreEqual(3_332, size);
    }

    [TestMethod]
    public void NoValidEventOfAnyKind_CanExceedTheDefaultPerEventLimit()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        // Required identity and reasons always fit the default limit: the largest event each kind can hold is below 4 KiB,
        // and the decision is the largest of the three.
        int decision = MaximalEvents.Spec().Build().GetCanonicalEncodedSize();
        int verification = MaximalEvents.VerificationSpec().Build().GetCanonicalEncodedSize();
        int outcome = MaximalEvents.OutcomeSpec().Build().GetCanonicalEncodedSize();

        Assert.AreEqual(3_332, decision);
        Assert.IsLessThan(decision, verification);
        Assert.IsLessThan(decision, outcome);
        Assert.IsLessThan(MemoryAuditWriterOptions.DefaultMaxEventBytes, Math.Max(decision, Math.Max(verification, outcome)));
    }

    [TestMethod]
    public void NoBuiltInJsonEncoder_ReproducesTheModelForNonAsciiValues()
    {
        // The model writes non-ASCII characters as raw UTF-8. System.Text.Json escapes them, so a JSONL writer built on it would
        // not match the model: it must write the canonical form by hand, or with a custom encoder, and test against the model.
        static int Written(string value, System.Text.Encodings.Web.JavaScriptEncoder encoder)
        {
            System.Buffers.ArrayBufferWriter<byte> buffer = new();
            using (System.Text.Json.Utf8JsonWriter writer = new(buffer, new System.Text.Json.JsonWriterOptions { Encoder = encoder }))
            {
                writer.WriteStringValue(value);
            }

            return buffer.WrittenCount;
        }

        static int Model(string value) => 2 + Encoding.UTF8.GetByteCount(value);

        System.Text.Encodings.Web.JavaScriptEncoder defaultEncoder = System.Text.Encodings.Web.JavaScriptEncoder.Default;
        System.Text.Encodings.Web.JavaScriptEncoder relaxed = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;

        // ASCII from the allowlist needs no escaping, so every encoder agrees with the model.
        Assert.AreEqual(Model("tenant-a_1.2:3"), Written("tenant-a_1.2:3", defaultEncoder));
        Assert.AreEqual(Model("tenant-a_1.2:3"), Written("tenant-a_1.2:3", relaxed));

        // The default encoder escapes every non-ASCII character as \uXXXX.
        foreach (string value in new[] { "caf\u00E9", "\u65E5\u672C", "\U0001D49C" })
        {
            Assert.AreNotEqual(Model(value), Written(value, defaultEncoder), $"default encoder, {value}");
        }

        // The relaxed encoder keeps BMP characters raw but escapes a supplementary-plane character as two \uXXXX escapes (12 bytes
        // plus quotes, against 4 plus quotes in the model).
        Assert.AreEqual(Model("caf\u00E9"), Written("caf\u00E9", relaxed));
        Assert.AreEqual(Model("\u65E5\u672C"), Written("\u65E5\u672C", relaxed));
        Assert.AreEqual(14, Written("\U0001D49C", relaxed));
        Assert.AreEqual(6, Model("\U0001D49C"));
    }

    [TestMethod]
    public void Size_IsStableAcrossRepeatedCalls_AndDoesNotDependOnTheInstance()
    {
        EventSpec spec = EventSpec.Decision() with { FindingCodes = ["A", "B"] };
        Web3AuditEvent a = spec.Build();
        Web3AuditEvent b = spec.Build();

        Assert.AreEqual(a.GetCanonicalEncodedSize(), a.GetCanonicalEncodedSize());
        Assert.AreEqual(a.GetCanonicalEncodedSize(), b.GetCanonicalEncodedSize());
    }
}
