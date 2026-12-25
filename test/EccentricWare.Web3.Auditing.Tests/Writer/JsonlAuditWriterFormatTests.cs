using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EccentricWare.Web3.Auditing.Tests.Events;

namespace EccentricWare.Web3.Auditing.Tests.Writer;

/// <summary>
/// The file format: one canonical record plus a newline per line, UTF-8 without a byte order mark, every line valid JSON, the
/// bytes equal to the independent reference encoder, and the file named by its UTC creation time and a sequence number.
/// </summary>
[TestClass]
public sealed partial class JsonlAuditWriterFormatTests
{
    [GeneratedRegex(@"^audit-\d{8}T\d{9}Z-\d{6}\.jsonl$")]
    private static partial Regex FileName();

    private static async Task WriteAllAsync(JsonlAuditWriter writer, IEnumerable<Web3AuditEvent> events)
    {
        foreach (Web3AuditEvent e in events)
        {
            AuditReceipt receipt = await writer.WriteAsync(e, CancellationToken.None);
            Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status, e.EventId);
            Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason, e.EventId);
        }
    }

    // Every line is complete valid JSON whose bytes are the reference encoder's record, and the file is exactly those lines.
    private static void AssertFileHoldsExactly(JsonlHarness harness, List<Web3AuditEvent> events, bool parseEveryLine)
    {
        IReadOnlyList<AuditFileView> files = harness.Files();
        Assert.HasCount(1, files);
        byte[] actual = files[0].Bytes;

        byte[] expected = [.. events.SelectMany(JsonlHarness.ExpectedLine)];
        Assert.IsTrue(expected.AsSpan().SequenceEqual(actual), "the file is the concatenation of the reference record and a newline for each event");
        Assert.AreNotEqual((byte)0xEF, actual[0], "no byte order mark");
        Assert.AreEqual((byte)'{', actual[0]);
        Assert.AreEqual((byte)'\n', actual[^1]);

        IReadOnlyList<byte[]> lines = files[0].CompleteLines();
        Assert.HasCount(events.Count, lines);
        for (int i = 0; i < lines.Count; i++)
        {
            if (parseEveryLine)
            {
                using JsonDocument doc = JsonDocument.Parse(lines[i]);
                Assert.AreEqual(JsonValueKind.Object, doc.RootElement.ValueKind);
                Assert.AreEqual(events[i].EventId, doc.RootElement.GetProperty("eventId").GetString());
                Assert.AreEqual(events[i].Scope, doc.RootElement.GetProperty("scope").GetString());
            }

            Assert.HasCount(events[i].GetCanonicalEncodedSize(), lines[i], "the line is the canonical record, so its length is the cached size");
            Assert.AreEqual(events[i].ContentFingerprint, Fnv.Hash64(lines[i]), "FNV-1a of the line is the event's fingerprint");
        }
    }

    [TestMethod]
    public async Task FixedEvents_AreWrittenAsOneParseableLineEach_WithBytesEqualToTheReferenceEncoder()
    {
        using JsonlHarness harness = JsonlHarness.Create();
        List<Web3AuditEvent> events =
        [
            EventSpec.Smallest().Build(),
            (EventSpec.Verification() with { EventId = "evt-v" }).Build(),
            (EventSpec.Decision() with { EventId = "evt-d" }).Build(),
            (EventSpec.Outcome() with { EventId = "evt-o" }).Build(),
            (EventSpec.Decision() with { EventId = "evt-lists", FindingCodes = ["A", "B"], GapCodes = ["G"], EvidenceReferences = ["e:1", "e:2"], ActionWithheld = true, Disposition = AuditDisposition.Deny, ParentEventId = "evt-p" }).Build(),
        ];
        // Every content property changed once (the variant table the equality tests walk), each with its own event ID so no write is a
        // duplicate. The table holds ASCII values only, so this test needs no skip under invariant globalization.
        foreach ((string name, (EventSpec baseline, EventSpec variant)[] pairs) in EventVariants.Table())
        {
            for (int i = 0; i < pairs.Length; i++)
            {
                events.Add((pairs[i].variant with { EventId = $"var-{name}-{i}", Scope = "tenant-var" }).Build());
            }
        }

        await WriteAllAsync(harness.Writer, events);

        AssertFileHoldsExactly(harness, events, parseEveryLine: true);
    }

    [TestMethod]
    public async Task EveryEnumValue_IsWrittenAsItsCanonicalName()
    {
        using JsonlHarness harness = JsonlHarness.Create();
        int n = 0;
        List<Web3AuditEvent> events = [.. EnumEncodingCoverageTests.Specs().Select(s => (s with { EventId = $"enum-{n++}", Scope = "tenant-enum" }).Build())];

        await WriteAllAsync(harness.Writer, events);

        AssertFileHoldsExactly(harness, events, parseEveryLine: true);
    }

    // Fifteen four-byte characters and one more: 64 UTF-8 bytes, the identifier limit, and a different key from the maximal event's.
    private static string AnotherSixtyFourByteId(int lastCodePoint) => string.Concat(Enumerable.Repeat("\U0001D400", 15)) + char.ConvertFromUtf32(lastCodePoint);

    [TestMethod]
    public async Task TheLargestValidEvents_AreWrittenInFullAndParse()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        using JsonlHarness harness = JsonlHarness.Create();
        List<Web3AuditEvent> events =
        [
            MaximalEvents.Spec().Build(),
            (MaximalEvents.VerificationSpec() with { EventId = AnotherSixtyFourByteId(0x1D40F) }).Build(),
            (MaximalEvents.OutcomeSpec() with { EventId = AnotherSixtyFourByteId(0x1D410) }).Build(),
        ];
        Assert.IsTrue(events.All(e => e.GetCanonicalEncodedSize() <= JsonlAuditWriterOptions.DefaultMaxEventBytes), "the default limit admits every valid event");

        await WriteAllAsync(harness.Writer, events);

        AssertFileHoldsExactly(harness, events, parseEveryLine: true);
    }

    [TestMethod]
    public async Task NonAsciiEvents_AreWrittenByteExactAsRawUtf8_NeverEscaped()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        using JsonlHarness harness = JsonlHarness.Create();
        List<Web3AuditEvent> events =
        [
            (EventSpec.Smallest() with { Scope = "caf\u00E9" }).Build(),
            (EventSpec.Smallest() with { Scope = "\u65E5\u672C", EventId = "e2" }).Build(),
            (EventSpec.Smallest() with { Scope = "\U0001D49C", EventId = "e3" }).Build(),
            (EventSpec.Decision() with { Scope = "caf\u00E9", Producer = "\u65E5\u672C", EventId = "\U0001D49C-1", OperationId = "\u0645-op", AttemptId = "\u00FC1", RequestReference = "r\u00E9q", FindingCodes = ["TX-01"], EvidenceReferences = ["evidence:\u00FC", "\U00020BB7"] }).Build(),
        ];

        await WriteAllAsync(harness.Writer, events);

        AssertFileHoldsExactly(harness, events, parseEveryLine: true);
        string text = Encoding.UTF8.GetString(harness.Files()[0].Bytes);
        Assert.DoesNotContain("\\u", text, "no \\uXXXX escape: the canonical record writes raw UTF-8");
        Assert.Contains("\U0001D49C", text);
    }

    [TestMethod]
    public async Task RandomMultibyteEvents_AreWrittenByteExact_AndTheFirstOnesParse()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxFileBytes = 64L * 1024 * 1024, MaxTotalBytes = 64L * 1024 * 1024 });
        List<Web3AuditEvent> events = [.. RandomEvents.Generate(500, 20261224)];
        HashSet<(string, string)> keys = [.. events.Select(e => (e.Scope, e.EventId))];
        events = [.. events.Where(e => keys.Remove((e.Scope, e.EventId)))]; // the generator can repeat a key: keep the first

        await WriteAllAsync(harness.Writer, events);

        AssertFileHoldsExactly(harness, events, parseEveryLine: true);
    }

    [TestMethod]
    public async Task AFileIsNamedByItsUtcCreationTimeAndASequenceNumber_AndStartsEmptyOfOtherFiles()
    {
        DateTimeOffset start = new(2026, 12, 24, 13, 14, 15, 678, TimeSpan.Zero);
        using JsonlHarness harness = JsonlHarness.Create(clock: new ManualClock(start));
        int line = TestEvents.Numbered(0).GetCanonicalEncodedSize() + 1;

        Assert.IsEmpty(harness.Files(), "the writer creates no data file until the first write");

        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        AuditFileView file = harness.Files().Single();
        Assert.AreEqual("audit-20261224T131415678Z-000000.jsonl", file.Name);
        Assert.IsTrue(FileName().IsMatch(file.Name));
        Assert.HasCount(line, file.Bytes);
        Assert.IsTrue(File.Exists(harness.Directory.Combine(JsonlAuditWriter.LockFileName)), "the lock file sits beside the data files");
    }

    [TestMethod]
    public async Task EachNewFile_GetsTheNextSequenceNumber_EvenInTheSameMillisecond()
    {
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxFileBytes = TestEvents.Numbered(0).GetCanonicalEncodedSize() + 1, MaxTotalBytes = 1_000_000, MaxEventBytes = TestEvents.Numbered(0).GetCanonicalEncodedSize() });

        for (int i = 0; i < 4; i++)
        {
            await harness.Writer.WriteAsync(TestEvents.Numbered(i), CancellationToken.None);
        }

        string[] names = [.. harness.Files().Select(f => f.Name.Split('-')[^1])];
        CollectionAssert.AreEqual(new[] { "000000.jsonl", "000001.jsonl", "000002.jsonl", "000003.jsonl" }, names);
    }

    [TestMethod]
    public async Task ANewWriterInTheSameMillisecond_NeverReusesAFileName()
    {
        // A restart in the same millisecond with the same sequence number would collide: the writer skips a name that exists.
        using JsonlHarness harness = JsonlHarness.Create();
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        byte[] first = harness.Files()[0].Bytes;

        JsonlAuditWriter second = harness.Restart();
        AuditReceipt receipt = await second.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);

        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
        IReadOnlyList<AuditFileView> files = harness.Files();
        Assert.HasCount(2, files);
        Assert.IsTrue(first.AsSpan().SequenceEqual(files[0].Bytes), "the first file is untouched");
        Assert.AreNotEqual(files[0].Name, files[1].Name);
    }

    [TestMethod]
    public async Task TheLineIsReadableWhileTheWriterHoldsTheFile_AfterTheReceiptIsAccepted()
    {
        // ACCEPTED means the line was written and flushed to the operating system, so another handle sees it at once.
        using JsonlHarness harness = JsonlHarness.Create();
        Web3AuditEvent entry = TestEvents.Numbered(7);

        AuditReceipt receipt = await harness.Writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status);
        Assert.IsTrue(JsonlHarness.ExpectedLine(entry).AsSpan().SequenceEqual(harness.Files().Single().Bytes), "the bytes are in the file before the writer is disposed or flushed again");
    }

    [TestMethod]
    public async Task ALongerRun_KeepsEveryLineCompleteAndInOrder()
    {
        using JsonlHarness harness = JsonlHarness.Create();
        List<Web3AuditEvent> events = [.. Enumerable.Range(0, 300).Select(i => TestEvents.Numbered(i))];

        await WriteAllAsync(harness.Writer, events);

        AssertFileHoldsExactly(harness, events, parseEveryLine: false);
    }
}
