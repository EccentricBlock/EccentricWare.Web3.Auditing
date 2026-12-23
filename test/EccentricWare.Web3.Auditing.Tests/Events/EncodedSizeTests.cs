using System.Text;
using System.Text.Json;

namespace EccentricWare.Web3.Auditing.Tests.Events;

[TestClass]
public sealed class EncodedSizeTests
{
    // The smallest valid event: one-character identifiers, no optional field, no codes.
    private static EventSpec Smallest() => new()
    {
        Kind = Web3AuditEventKind.Verification,
        Scope = "s",
        Producer = "p",
        EventId = "e",
        OperationId = "o",
        AttemptId = "a",
        ObservedAt = DateTimeOffset.UnixEpoch,
        Disposition = AuditDisposition.None,
        Comparison = AuditComparison.None,
        ExpectationLink = AuditExpectationLink.Unspecified,
        RequestReference = null,
        ExpectationReference = null,
        PolicyReference = null,
        FactsReference = null,
        EngineReference = null,
        PackReference = null,
    };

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
        Random random = new(20261223);
        string[] alphabet = ["a", "Z", "7", "_", "-", ".", ":", "\u00E9", "\u00FC", "\u65E5", "\u0645", "\U0001D49C", "\U00020BB7"];

        for (int n = 0; n < 2000; n++)
        {
            string Id(int maxBytes)
            {
                StringBuilder sb = new();
                int bytes = 0;
                int target = random.Next(1, 12);
                for (int i = 0; i < target; i++)
                {
                    string piece = i == 0 ? alphabet[random.Next(0, 3)] : alphabet[random.Next(alphabet.Length)];
                    int pieceBytes = Encoding.UTF8.GetByteCount(piece);
                    if (bytes + pieceBytes > maxBytes)
                    {
                        break;
                    }

                    sb.Append(piece);
                    bytes += pieceBytes;
                }

                return sb.ToString();
            }

            string[] Codes(int max) => Enumerable.Range(0, random.Next(0, max + 1)).Select(i => "C" + i + new string('x', random.Next(0, 20))).ToArray();
            string[] Refs(int max) => Enumerable.Range(0, random.Next(0, max + 1)).Select(i => Id(60) + i).Select(s => s.Length > 0 ? s : "r").ToArray();

            EventSpec spec = EventSpec.Decision() with
            {
                Scope = Id(64),
                Producer = Id(64),
                EventId = Id(63) + "e",
                OperationId = Id(64),
                AttemptId = Id(64),
                ItemOrdinal = random.Next(),
                ObservedAt = DateTimeOffset.FromUnixTimeMilliseconds(random.NextInt64(0, 253_402_300_799_999)),
                RequestReference = random.Next(2) == 0 ? null : Id(64),
                PolicyReference = random.Next(2) == 0 ? null : Id(64),
                FindingCodes = Codes(16),
                GapCodes = Codes(16).Select(c => "G" + c).ToArray(),
                EvidenceReferences = Refs(8),
                ActionWithheld = random.Next(2) == 0,
                Disposition = (AuditDisposition)random.Next(1, 6),
                Comparison = (AuditComparison)random.Next(0, 5),
            };

            Web3AuditEvent e = spec.Build();
            string json = ReferenceEncoder.Encode(e);
            Assert.AreEqual(Encoding.UTF8.GetByteCount(json), e.GetCanonicalEncodedSize(), json);
        }
    }

    [TestMethod]
    public void CanonicalRecord_IsValidJson_WhoseValuesNeedNoEscaping()
    {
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
        string four = string.Concat(Enumerable.Repeat("\U0001D400", 16)); // 64 bytes of 4-byte characters
        string[] codes = Enumerable.Range(0, 16).Select(i => string.Concat("Z", new string('Z', 46), (char)('a' + i))).ToArray();
        string[] refs = Enumerable.Range(0, 8).Select(i => string.Concat(Enumerable.Repeat("\U0001D400", 15)) + char.ConvertFromUtf32(0x1D400 + i)).ToArray();

        // Longest names and every optional field present on a decision.
        Web3AuditEvent e = new(
            Web3AuditEventKind.Decision,
            four,
            Rotate(four, 1),
            Rotate(four, 2),
            Rotate(four, 3),
            int.MaxValue,
            Rotate(four, 4),
            DateTimeOffset.FromUnixTimeMilliseconds(253_402_300_799_999),
            parentEventId: Rotate(four, 5),
            disposition: AuditDisposition.Unknown,
            comparison: AuditComparison.NotRequested,
            actionWithheld: true,
            expectationLink: AuditExpectationLink.SuppliedIncomplete,
            requestReference: Rotate(four, 6),
            expectationReference: Rotate(four, 7),
            policyReference: Rotate(four, 8),
            factsReference: Rotate(four, 9),
            engineReference: Rotate(four, 10),
            packReference: Rotate(four, 11),
            findingCodes: codes,
            gapCodes: codes.Select(c => "G" + c[1..]).ToArray(),
            evidenceReferences: refs);

        int size = e.GetCanonicalEncodedSize();

        Assert.AreEqual(ReferenceEncoder.EncodedBytes(e), size);
        Assert.IsLessThan(MemoryAuditWriterOptions.DefaultMaxEventBytes, size, $"worst-case event is {size} bytes");
        Assert.AreEqual(3_332, size);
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

    // Rotates the leading four-byte characters so the 11 identifiers differ without changing their byte length.
    private static string Rotate(string value, int step)
    {
        char[] chars = value.ToCharArray();
        // Each four-byte character is a surrogate pair; the low surrogate picks one of the 26 bold capital letters U+1D400..U+1D419.
        for (int i = 1; i < chars.Length; i += 2)
        {
            chars[i] = (char)(0xDC00 + ((step + (i / 2)) % 26));
        }

        return new string(chars);
    }
}
