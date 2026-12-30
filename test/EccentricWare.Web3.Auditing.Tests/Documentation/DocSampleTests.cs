using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace EccentricWare.Web3.Auditing.Tests.Documentation;

/// <summary>Runs the documentation samples, so a sample that compiles but misbehaves still fails.</summary>
[TestClass]
public sealed class DocSampleTests
{
    [TestMethod]
    public async Task QuickStart_WritesTheDeniedRequestToAFileAsAccepted_NeverCommitted()
    {
        using TempDirectory dir = new();

        AuditReceipt receipt = await DocSamples.RecordADeniedRequestAsync(dir.Path);

        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status);
        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
        string line = Assert.ContainsSingle(File.ReadAllLines(Assert.ContainsSingle(Directory.GetFiles(dir.Path, "audit-*.jsonl"))));
        using JsonDocument record = JsonDocument.Parse(line);
        Assert.AreEqual("evt-0001", record.RootElement.GetProperty("eventId").GetString());
        Assert.AreEqual("tenant-a", record.RootElement.GetProperty("scope").GetString());
        Assert.IsTrue(record.RootElement.GetProperty("withheld").GetBoolean());
    }

    [TestMethod]
    public async Task JsonlOptionsSample_BuildsAWriterWithItsOwnIdentity_AndItWrites()
    {
        using TempDirectory dir = new();
        (Web3AuditEvent decision, _) = DocSamples.PlannedDispatch();

        using (JsonlAuditWriter writer = DocSamples.SmallJsonlWriterForATest(dir.Path))
        {
            AuditReceipt receipt = await writer.WriteAsync(decision, CancellationToken.None);

            Assert.AreEqual("jsonl:test", writer.WriterId);
            Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status);
        }

        Assert.HasCount(1, Directory.GetFiles(dir.Path, "audit-*.jsonl"));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task LogMirrorSample_MirrorsTheDecisionWithItsKeys_AndTheGateLooksOnlyAtTheAuthoritativeWriter()
    {
        CapturingLogger log = new();
        LogMirrorAuditWriter mirror = DocSamples.CreateMirror(log);
        (Web3AuditEvent decision, _) = DocSamples.PlannedDispatch();
        MemoryAuditWriter authoritative = TestEvents.Writer(writerId: "memory:test");
        using CancellationTokenSource request = new();
        request.Cancel();

        bool mayDispatch = await DocSamples.RecordAndMirrorAsync(authoritative, "memory:test", mirror, decision, request.Token);

        Assert.IsFalse(mayDispatch, "neither a cancelled write nor a mirror opens the gate");
        CapturedEntry entry = Assert.ContainsSingle(log.Entries);
        Assert.AreEqual(decision.EventId, entry["AuditEventId"]);
        Assert.IsFalse(entry.Fields.Contains("CanonicalRecord"));
    }

    [TestMethod]
    [Timeout(60_000)]
    public void LogWarningsSample_GivesTheWriterALoggerUnderThePackagesCategory_AndItWarns()
    {
        using TempDirectory dir = new();
        File.WriteAllText(dir.Combine("audit-20261226T100000000Z-000000.jsonl"), "{\"cut");
        CapturingLogger log = new();

        using JsonlAuditWriter writer = DocSamples.CreateWriterThatWarns(dir.Path, log);

        CollectionAssert.AreEqual(new[] { "EccentricWare.Web3.Auditing" }, log.Categories.ToArray());
        Assert.AreEqual(2000, Assert.ContainsSingle(log.Entries).Id.Id);
    }

    [TestMethod]
    public void VerificationAndPlannedDispatchSamples_BuildValidEvents()
    {
        Web3AuditEvent verification = DocSamples.StandaloneVerification();
        (Web3AuditEvent decision, Web3AuditEvent outcome) = DocSamples.PlannedDispatch();

        Assert.AreEqual(Web3AuditEventKind.Verification, verification.Kind);
        Assert.AreEqual(decision.EventId, outcome.ParentEventId);
        Assert.AreEqual(AuditObservedOutcome.Succeeded, outcome.ObservedOutcome);
    }

    [TestMethod]
    public async Task OptionsInspectAndSizeSamples_Work()
    {
        MemoryAuditWriter writer = DocSamples.SmallWriterForATest();
        Assert.AreEqual("memory:test", writer.WriterId);
        (Web3AuditEvent decision, Web3AuditEvent outcome) = DocSamples.PlannedDispatch();
        await writer.WriteAsync(decision, CancellationToken.None);
        await writer.WriteAsync(outcome, CancellationToken.None);

        (ImmutableArray<Web3AuditEvent> events, MemoryAuditWriterStatistics statistics) = DocSamples.Inspect(writer);

        Assert.HasCount(2, events);
        Assert.AreEqual(2, statistics.AppendedEvents);
        Assert.AreEqual(decision.GetCanonicalEncodedSize(), DocSamples.EncodedSizeOf(decision));
    }

    [TestMethod]
    public async Task ReceiptSamples_DescribeEveryOutcomeAndGateOnCommittedOnly()
    {
        MemoryAuditWriter writer = DocSamples.SmallWriterForATest();
        (Web3AuditEvent decision, _) = DocSamples.PlannedDispatch();
        AuditReceipt retained = await writer.WriteAsync(decision, CancellationToken.None);
        AuditReceipt duplicate = await writer.WriteAsync(decision, CancellationToken.None);
        AuditReceipt cancelled = await writer.WriteAsync(decision, new CancellationToken(true));
        Web3AuditEvent conflicting = (EventSpec.Decision() with { EventId = decision.EventId, Scope = decision.Scope, OperationId = decision.OperationId, Disposition = AuditDisposition.Deny }).Build();
        AuditReceipt conflict = await writer.WriteAsync(conflicting, CancellationToken.None);

        Assert.StartsWith("stored or handed on, but not verified durable (volatile, best-effort, or a durable writer that could not verify)", DocSamples.Describe(retained, writer.WriterId, decision));
        Assert.StartsWith("an identical event is already stored, but not verified durable", DocSamples.Describe(duplicate, writer.WriterId, decision));
        Assert.StartsWith("cancelled", DocSamples.Describe(cancelled, writer.WriterId, decision));
        Assert.StartsWith("the writer is at its admission limit", DocSamples.Describe(new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.Saturated, writer.WriterId, decision), writer.WriterId, decision));
        Assert.StartsWith("the storage could not be used", DocSamples.Describe(new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable, writer.WriterId, decision), writer.WriterId, decision));
        Assert.StartsWith("a different event", DocSamples.Describe(conflict, writer.WriterId, conflicting));
        Assert.StartsWith("not a receipt", DocSamples.Describe(retained, "other-writer", decision), "wrong writer identity");
        Assert.IsFalse(DocSamples.MayDispatch(retained, writer.WriterId, decision), "ACCEPTED never passes the durable gate");

        AuditReceipt committed = new(AuditReceiptStatus.Committed, AuditReceiptReason.Retained, "durable-1", decision);
        Assert.IsTrue(DocSamples.MayDispatch(committed, "durable-1", decision));
        Assert.IsFalse(DocSamples.MayDispatch(committed, "mirror-1", decision));
        Assert.AreEqual("committed: the writer checked the durability settings or, where it makes no check, took the host's assertion", DocSamples.Describe(committed, "durable-1", decision));

        AuditReceipt unknown = new(AuditReceiptStatus.Unknown, AuditReceiptReason.None, "durable-1", decision);
        Assert.StartsWith("ambiguous", DocSamples.Describe(unknown, "durable-1", decision));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task EfSqliteRemedySamples_GiveCommittedOnATableAddedToAnExistingDatabase_WhichIsAcceptedAsItStands()
    {
        // A database that existed before the audit table keeps SQLite's default delete journal, with synchronous FULL.
        using SqliteFile file = new();
        file.Execute("CREATE TABLE business (id INTEGER PRIMARY KEY)");
        AuditSqlScripts.ApplyToSqlite(file.ConnectionString, AuditSqlScripts.Read(AuditSqlScripts.SqlitePath));
        DocSamples.HostDbContextFactory asItStands = new(file.ConnectionString);
        PooledDbContextFactory<DocSamples.HostDbContext> extra = new(new DbContextOptionsBuilder<DocSamples.HostDbContext>()
            .UseSqlite(file.ConnectionString)
            .AddInterceptors(new DocSamples.SynchronousExtraInterceptor())
            .Options);

        bool before = await DocSamples.RecordDurablyThenMayDispatchAsync(asItStands, TestEvents.Numbered(1));
        bool withExtra = await DocSamples.RecordDurablyThenMayDispatchAsync(extra, TestEvents.Numbered(2));
        long synchronousAfterASynchronousOpening;
        using (DocSamples.HostDbContext context = extra.CreateDbContext())
        {
            context.Database.OpenConnection();
            using System.Data.Common.DbCommand command = context.Database.GetDbConnection().CreateCommand();
            command.CommandText = "PRAGMA synchronous";
            synchronousAfterASynchronousOpening = (long)command.ExecuteScalar()!;
        }

        string? mode = await DocSamples.SwitchToWriteAheadLoggingAsync(file.ConnectionString);
        bool afterWal = await DocSamples.RecordDurablyThenMayDispatchAsync(asItStands, TestEvents.Numbered(3));

        Assert.IsFalse(before, "delete with synchronous FULL is not verified durable");
        Assert.IsTrue(withExtra, "synchronous EXTRA on the writer's connection");
        Assert.AreEqual(3L, synchronousAfterASynchronousOpening, "the interceptor covers a synchronous opening too");
        Assert.AreEqual("wal", mode);
        Assert.IsTrue(afterWal, "the journal mode stays in the file");
        Assert.AreEqual(3, file.RowCount());
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ReceiptSample_DescribesADurableWritersAcceptedReceipt_AsStoredButNotVerified_NotAsVolatileOrBestEffort()
    {
        // An EF Core writer reports Durable. On synchronous=NORMAL it stores the row and answers ACCEPTED, because it cannot verify
        // durability. The sample must not call that a volatile or best-effort writer's receipt.
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = new(file.NewFactory(b => b.AddInterceptors(new PragmaInterceptor("synchronous=NORMAL"))), new EfAuditWriterOptions());
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt first = await writer.WriteAsync(entry, CancellationToken.None);
        AuditReceipt again = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual(AuditWriterDurability.Durable, ((IAuditWriter)writer).Durability);
        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), (first.Status, first.Reason));
        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry), (again.Status, again.Reason));
        Assert.Contains("a durable writer that could not verify", DocSamples.Describe(first, writer.WriterId, entry));
        Assert.Contains("a durable writer that could not verify", DocSamples.Describe(again, writer.WriterId, entry));
        Assert.DoesNotContain("held by a volatile", DocSamples.Describe(first, writer.WriterId, entry));
    }

    [TestMethod]
    public void ReceiptSample_ADescriptionOfAReasonlessPair_SaysToCheckTheStatus_NotThatNothingWasStored()
    {
        // COMMITTED / None means stored and ACCEPTED / None stored or handed on. FAILED / None means nothing was stored.
        Web3AuditEvent entry = TestEvents.Numbered(1);
        AuditReceipt accepted = new(AuditReceiptStatus.Accepted, AuditReceiptReason.None, "w", entry);
        AuditReceipt failed = new(AuditReceiptStatus.Failed, AuditReceiptReason.None, "w", entry);

        Assert.AreEqual("no specific reason: check Status; FAILED stored nothing, ACCEPTED stored it or handed it on", DocSamples.Describe(accepted, "w", entry));
        Assert.AreEqual("no specific reason: check Status; FAILED stored nothing, ACCEPTED stored it or handed it on", DocSamples.Describe(failed, "w", entry));
    }

    [TestMethod]
    public async Task JsonlQuickStartSample_WritesALine_AndAnswersAcceptedNeverCommitted()
    {
        using TempDirectory dir = new();
        (Web3AuditEvent decision, _) = DocSamples.PlannedDispatch();

        AuditReceipt receipt = await DocSamples.RecordToAFileAsync(dir.Path, decision);

        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status);
        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
        Assert.IsFalse(receipt.IsCommittedFor(receipt.WriterId, decision));
        Assert.HasCount(1, Directory.GetFiles(dir.Path, "audit-*.jsonl"));
        Assert.StartsWith("stored or handed on, but not verified durable (volatile, best-effort", DocSamples.Describe(receipt, receipt.WriterId, decision));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task EfSamples_WriteACommittedRowThroughTheFactory_AndStageInsideTheCallersSave()
    {
        using SqliteFile file = new();
        DocSamples.HostDbContextFactory factory = new(file.ConnectionString);
        using (DocSamples.HostDbContext setup = factory.CreateDbContext())
        {
            setup.Database.EnsureCreated();
        }

        Web3AuditEvent committed = TestEvents.Numbered(1);
        Web3AuditEvent staged = TestEvents.Numbered(2);

        bool mayDispatch = await DocSamples.RecordDurablyThenMayDispatchAsync(factory, committed);
        using (DocSamples.HostDbContext db = factory.CreateDbContext())
        {
            await DocSamples.SaveBusinessChangesWithTheAuditRowAsync(db, staged);
        }

        Assert.IsTrue(mayDispatch, "a SQLite file with the default synchronous setting is verified durable");
        Assert.AreEqual(2, file.RowCount());
        Assert.HasCount(1, file.Records(committed.Scope, committed.EventId));
        Assert.HasCount(1, file.Records(staged.Scope, staged.EventId));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task EfReadSamples_ListAnOperationAndFindAnEvent()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        DocSamples.HostDbContextFactory factory = new(file.ConnectionString);
        EfAuditWriter<DocSamples.HostDbContext> writer = new(factory, new EfAuditWriterOptions());
        Web3AuditEvent entry = TestEvents.Numbered(1);
        await writer.WriteAsync(entry, CancellationToken.None);
        EntityFrameworkCore.EfAuditReader<DocSamples.HostDbContext> reader = DocSamples.CreateReader(file.ConnectionString);

        List<string> lines = await DocSamples.ListAnOperationAsync(reader, entry.Scope, entry.OperationId);

        Assert.AreEqual($"{entry.ItemOrdinal} {entry.Kind} {entry.Disposition} {entry.EventId}", Assert.ContainsSingle(lines));
        Assert.AreEqual(entry, await DocSamples.FindAsync(reader, entry.Scope, entry.EventId, CancellationToken.None));
        Assert.IsNull(await DocSamples.FindAsync(reader, entry.Scope, "evt-none", CancellationToken.None));
    }

    [TestMethod]
    public async Task JsonlReadSample_SkipsAnIncompleteLastLine_AndCollapsesDuplicatesByKey()
    {
        using TempDirectory dir = new();
        string path = dir.Combine("audit-20260101T000000000Z-000000.jsonl");
        Web3AuditEvent a = TestEvents.Numbered(1);
        Web3AuditEvent b = TestEvents.Numbered(2);
        Web3AuditEvent c = TestEvents.Numbered(3);
        byte[] cLine = JsonlHarness.ExpectedLine(c);
        File.WriteAllBytes(path, [.. JsonlHarness.ExpectedLine(a), .. JsonlHarness.ExpectedLine(b), .. JsonlHarness.ExpectedLine(a), .. cLine[..(cLine.Length / 2)]]);

        (List<(string Scope, string EventId)> keys, List<int> unreadable) = DocSamples.ReadAuditKeys(path);

        CollectionAssert.AreEqual(new[] { (a.Scope, a.EventId), (b.Scope, b.EventId) }, keys, "the duplicate of a is collapsed and the half line of c is skipped");
        Assert.IsEmpty(unreadable);

        // The same reader over a file the writer is still holding open.
        using JsonlHarness harness = JsonlHarness.Create();
        await harness.Writer.WriteAsync(a, CancellationToken.None);
        await harness.Writer.WriteAsync(b, CancellationToken.None);
        CollectionAssert.AreEqual(new[] { (a.Scope, a.EventId), (b.Scope, b.EventId) }, DocSamples.ReadAuditKeys(harness.Files().Single().Path).Keys);
    }

    [TestMethod]
    public async Task FakeDurableWriterSample_GivesAGateTestACommittedReceipt()
    {
        DocSamples.FakeDurableWriter durable = new("durable-1");
        (Web3AuditEvent decision, _) = DocSamples.PlannedDispatch();

        AuditReceipt receipt = await durable.WriteAsync(decision, CancellationToken.None);

        Assert.IsTrue(DocSamples.MayDispatch(receipt, "durable-1", decision));
    }

    // A test-only writer that reports whatever level and identity it is given, and returns a receipt of the given status.
    private sealed class ReportingWriter(string? writerId, AuditWriterDurability durability, AuditReceiptStatus status) : IAuditWriter
    {
        public string? WriterId => writerId;

        public AuditWriterDurability Durability => durability;

        public ValueTask<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new AuditReceipt(status, status == AuditReceiptStatus.Committed ? AuditReceiptReason.Retained : AuditReceiptReason.None, writerId ?? "unnamed", entry));
    }

    // An older writer: one method, so it reports null and Unspecified through the interface.
    private sealed class OldStyleWriter : IAuditWriter
    {
        public ValueTask<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new AuditReceipt(AuditReceiptStatus.Committed, AuditReceiptReason.Retained, "durable-1", entry));
    }

    [TestMethod]
    public void RequireDurableWriterSample_RejectsEveryLevelButDurable_AndAWrongIdentity()
    {
        IAuditWriter unspecified = new OldStyleWriter();
        MemoryAuditWriter memory = new(new MemoryAuditWriterOptions { WriterId = "durable-1" });
        ReportingWriter bestEffort = new("durable-1", AuditWriterDurability.BestEffortPersistent, AuditReceiptStatus.Accepted);
        ReportingWriter durableWrongId = new("durable-2", AuditWriterDurability.Durable, AuditReceiptStatus.Committed);
        ReportingWriter durableNoId = new(null, AuditWriterDurability.Durable, AuditReceiptStatus.Committed);

        InvalidOperationException a = Assert.ThrowsExactly<InvalidOperationException>(() => DocSamples.RequireDurableWriter(unspecified, "durable-1"));
        InvalidOperationException b = Assert.ThrowsExactly<InvalidOperationException>(() => DocSamples.RequireDurableWriter(memory, "durable-1"), "memory has the right identity and is still volatile");
        InvalidOperationException c = Assert.ThrowsExactly<InvalidOperationException>(() => DocSamples.RequireDurableWriter(bestEffort, "durable-1"), "a file writer has the right identity and is still not durable");
        Assert.ThrowsExactly<InvalidOperationException>(() => DocSamples.RequireDurableWriter(durableWrongId, "durable-1"), "wrong identity");
        Assert.ThrowsExactly<InvalidOperationException>(() => DocSamples.RequireDurableWriter(durableNoId, "durable-1"), "a durable writer that reports no identity cannot be checked");

        Assert.Contains("Unspecified", a.Message);
        Assert.Contains("Volatile", b.Message);
        Assert.Contains("BestEffortPersistent", c.Message);
    }

    [TestMethod]
    public async Task RequireDurableWriterSample_AcceptsAFakeDurableWriter_ButTheGateStaysIsCommittedFor()
    {
        DocSamples.FakeDurableWriter durable = new("durable-1");
        (Web3AuditEvent decision, _) = DocSamples.PlannedDispatch();

        DocSamples.RequireDurableWriter(durable, "durable-1");
        AuditReceipt committed = await durable.WriteAsync(decision, CancellationToken.None);
        Assert.IsTrue(DocSamples.MayDispatch(committed, "durable-1", decision));

        // A writer that passes the configuration check can still answer ACCEPTED (it could not establish durability) or lie
        // about another event. The check at configuration time never replaces the check on each receipt.
        ReportingWriter accepting = new("durable-1", AuditWriterDurability.Durable, AuditReceiptStatus.Accepted);
        DocSamples.RequireDurableWriter(accepting, "durable-1");
        Assert.IsFalse(DocSamples.MayDispatch(await accepting.WriteAsync(decision, CancellationToken.None), "durable-1", decision), "ACCEPTED does not pass the gate");

        Web3AuditEvent other = TestEvents.Decision("evt-other");
        Assert.IsFalse(DocSamples.MayDispatch(committed, "durable-1", other), "a receipt for another event does not pass the gate");
        Assert.IsFalse(DocSamples.MayDispatch(committed, "mirror-1", decision), "a receipt under another identity does not pass the gate");
    }

    [TestMethod]
    public void TheDocSampleWriters_ReportTheirMembers_ThroughTheInterface()
    {
        IAuditWriter fake = ViaInterface.Of(new DocSamples.FakeDurableWriter("durable-1"));
        IAuditWriter sketch = ViaInterface.Of(new DocSamples.SketchWriter("sketch-1"));

        Assert.AreEqual("durable-1", fake.WriterId);
        Assert.AreEqual(AuditWriterDurability.Durable, fake.Durability);
        Assert.AreEqual("sketch-1", sketch.WriterId);
        Assert.AreEqual(AuditWriterDurability.Durable, sketch.Durability);
    }

    [TestMethod]
    public async Task WriterSkeletonSample_IsIdempotentAndDetectsConflicts()
    {
        DocSamples.SketchWriter writer = new("sketch-1");
        (Web3AuditEvent decision, _) = DocSamples.PlannedDispatch();
        Web3AuditEvent conflicting = (EventSpec.Decision() with { EventId = decision.EventId, Scope = decision.Scope, OperationId = decision.OperationId, Disposition = AuditDisposition.Deny }).Build();

        AuditReceipt first = await writer.WriteAsync(decision, CancellationToken.None);
        AuditReceipt retry = await writer.WriteAsync(decision, CancellationToken.None);
        AuditReceipt clash = await writer.WriteAsync(conflicting, CancellationToken.None);
        AuditReceipt cancelled = await writer.WriteAsync(TestEvents.Decision("evt-new"), new CancellationToken(true));

        Assert.IsTrue(first.IsCommittedFor("sketch-1", decision));
        Assert.AreEqual(AuditReceiptReason.DuplicateRetry, retry.Reason);
        Assert.IsTrue(retry.IsCommittedFor("sketch-1", decision));
        Assert.AreEqual(AuditReceiptReason.Conflict, clash.Reason);
        Assert.IsFalse(clash.IsCommittedFor("sketch-1", conflicting));
        Assert.AreEqual(AuditReceiptReason.Cancelled, cancelled.Reason);
    }

    [TestMethod]
    public void RejectInvalidSample_ReturnsFalseWithoutLeakingTheValue()
    {
        Assert.IsTrue(DocSamples.TryBuildVerification("tenant-a", "evt-9", out Web3AuditEvent? ok));
        Assert.IsNotNull(ok);
        Assert.IsFalse(DocSamples.TryBuildVerification("tenant-a", "evt 9", out Web3AuditEvent? bad));
        Assert.IsNull(bad);
    }
}
