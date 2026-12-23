namespace EccentricWare.Web3.Auditing.Tests.Writer;

/// <summary>
/// A randomised differential test of <see cref="MemoryAuditWriter"/> against a deliberately naive reference model: a plain list,
/// linear key search, and content equality and sizes taken from the independent <see cref="ReferenceEncoder"/>. The model shares
/// no code with the writer. Fixed seeds make every run identical, and the test is a permanent regression net.
/// </summary>
[TestClass]
public sealed class MemoryAuditWriterDifferentialTests
{
    private const int Sequences = 20_000;

    private sealed class Model(int maxEventBytes, int maxEvents, int maxTotalBytes)
    {
        public List<(Web3AuditEvent Event, int Size, string Record)> Retained { get; } = [];
        public long Appended;
        public long AppendedBytes;
        public long Evicted;
        public long EvictedBytes;
        public long Duplicates;
        public long Conflicts;
        public long Oversized;
        public long Cancelled;

        public (AuditReceiptStatus, AuditReceiptReason) Write(Web3AuditEvent e, bool cancelled)
        {
            if (cancelled)
            {
                Cancelled++;
                return (AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled);
            }

            string record = ReferenceEncoder.Encode(e);
            int size = System.Text.Encoding.UTF8.GetByteCount(record);
            foreach ((Web3AuditEvent held, _, string heldRecord) in Retained)
            {
                if (held.Scope == e.Scope && held.EventId == e.EventId)
                {
                    if (heldRecord == record)
                    {
                        Duplicates++;
                        return (AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry);
                    }

                    Conflicts++;
                    return (AuditReceiptStatus.Failed, AuditReceiptReason.Conflict);
                }
            }

            if (size > maxEventBytes)
            {
                Oversized++;
                return (AuditReceiptStatus.Failed, AuditReceiptReason.EventTooLarge);
            }

            while (Retained.Count + 1 > maxEvents || Retained.Sum(r => (long)r.Size) + size > maxTotalBytes)
            {
                (_, int oldestSize, _) = Retained[0];
                Retained.RemoveAt(0);
                Evicted++;
                EvictedBytes += oldestSize;
            }

            Retained.Add((e, size, record));
            Appended++;
            AppendedBytes += size;
            return (AuditReceiptStatus.Accepted, AuditReceiptReason.Retained);
        }
    }

    private static (Web3AuditEvent[] First, Web3AuditEvent[] Twin) BuildPool()
    {
        string[] scopes = ["tenant-a", "t\u00E9nant-\u65E5\U0001D49C"];
        List<EventSpec> specs = [];
        foreach (string scope in scopes)
        {
            for (int id = 0; id < 5; id++)
            {
                EventSpec plain = EventSpec.Decision() with { Scope = scope, EventId = $"evt-{id}" };
                specs.Add(plain);
                specs.Add(plain with { FindingCodes = [$"X{id}"] });                                        // same key, different content
                specs.Add(plain with { ObservedAt = EventSpec.Observed.AddMilliseconds(1) });               // rebuilt with a new timestamp
                specs.Add(plain with { EvidenceReferences = TestEvents.LongRefs(4 + id % 3) });            // much larger
            }
        }

        // The smallest valid event, 128 bytes, in several keys.
        foreach (string id in new[] { "e", "f", "g" })
        {
            specs.Add(new EventSpec
            {
                Kind = Web3AuditEventKind.Verification, Scope = "s", Producer = "p", EventId = id, OperationId = "o", AttemptId = "a",
                ObservedAt = DateTimeOffset.UnixEpoch, Disposition = AuditDisposition.None, Comparison = AuditComparison.None,
                ExpectationLink = AuditExpectationLink.Unspecified, RequestReference = null, ExpectationReference = null,
                PolicyReference = null, FactsReference = null, EngineReference = null, PackReference = null,
            });
        }

        return ([.. specs.Select(s => s.Build())], [.. specs.Select(s => s.Build())]);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheWriterAgreesWithTheNaiveModel_OverTwentyThousandRandomSequences()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        (Web3AuditEvent[] pool, Web3AuditEvent[] twin) = BuildPool();
        int[] sizes = [.. pool.Select(e => e.GetCanonicalEncodedSize())];
        Assert.AreEqual(128, sizes.Min(), "the pool holds the smallest valid event");
        Assert.IsGreaterThan(600, sizes.Max(), "the pool holds large events");

        int[] eventLimits = [128, 200, 450, 600, 900, 4096];
        int[] totalLimits = [128, 300, 900, 1500, 2500, 6000];
        long operations = 0;
        long edgeSequences = 0;
        Dictionary<AuditReceiptReason, long> reasons = [];

        for (int seq = 0; seq < Sequences; seq++)
        {
            Random random = new(1_000_003 * (seq + 1));
            int maxEventBytes = eventLimits[random.Next(eventLimits.Length)];
            int maxTotalBytes = Math.Max(maxEventBytes, totalLimits[random.Next(totalLimits.Length)]);
            int maxEvents = random.Next(1, 7);
            if (seq % 40 == 0)
            {
                maxEventBytes = 128;
                maxTotalBytes = 128;
                edgeSequences++;
            }

            MemoryAuditWriter writer = TestEvents.Writer(maxEventBytes, maxEvents, maxTotalBytes);
            Model model = new(maxEventBytes, maxEvents, maxTotalBytes);
            int length = random.Next(8, 31);
            for (int step = 0; step < length; step++)
            {
                int index = random.Next(pool.Length);
                bool rebuilt = random.Next(3) == 0;
                Web3AuditEvent e = rebuilt ? twin[index] : pool[index];
                bool cancelled = random.Next(12) == 0;

                AuditReceipt receipt = await writer.WriteAsync(e, cancelled ? new CancellationToken(true) : CancellationToken.None);
                (AuditReceiptStatus status, AuditReceiptReason reason) = model.Write(e, cancelled);
                operations++;
                reasons[reason] = reasons.GetValueOrDefault(reason) + 1;

                string context = $"sequence {seq} step {step} limits {maxEventBytes}/{maxEvents}/{maxTotalBytes}";
                Assert.AreEqual(status, receipt.Status, context);
                Assert.AreEqual(reason, receipt.Reason, context);
                Assert.IsTrue(receipt.IsBoundTo(writer.WriterId, e), context);

                MemoryAuditWriterStatistics s = writer.GetStatistics();
                Assert.AreEqual(model.Retained.Count, s.RetainedEvents, context);
                Assert.AreEqual(model.Retained.Sum(r => (long)r.Size), s.RetainedEncodedBytes, context);
                Assert.AreEqual(model.Appended, s.AppendedEvents, context);
                Assert.AreEqual(model.AppendedBytes, s.AppendedEncodedBytes, context);
                Assert.AreEqual(model.Evicted, s.EvictedEvents, context);
                Assert.AreEqual(model.EvictedBytes, s.EvictedEncodedBytes, context);
                Assert.AreEqual(model.Duplicates, s.DuplicateRetries, context);
                Assert.AreEqual(model.Conflicts, s.RejectedConflicts, context);
                Assert.AreEqual(model.Oversized, s.RejectedOversized, context);
                Assert.AreEqual(model.Cancelled, s.CancelledWrites, context);
                Assert.IsLessThanOrEqualTo(maxEvents, s.RetainedEvents, context);
                Assert.IsLessThanOrEqualTo(maxTotalBytes, s.RetainedEncodedBytes, context);

                ImmutableArray<Web3AuditEvent> actual = writer.GetRetainedEvents();
                Assert.HasCount(model.Retained.Count, actual, context);
                for (int i = 0; i < actual.Length; i++)
                {
                    Assert.AreSame(model.Retained[i].Event, actual[i], $"{context}: retained order or instance at {i}");
                }
            }
        }

        Assert.IsGreaterThan(300_000, operations);
        foreach (AuditReceiptReason reason in new[] { AuditReceiptReason.Retained, AuditReceiptReason.DuplicateRetry, AuditReceiptReason.Conflict, AuditReceiptReason.EventTooLarge, AuditReceiptReason.Cancelled })
        {
            Assert.IsGreaterThan(1000, reasons.GetValueOrDefault(reason), $"{reason} was barely exercised");
        }

        Assert.IsGreaterThan(400, edgeSequences, "the MaxEventBytes == MaxTotalBytes == 128 edge was exercised");
    }
}
