using System.Diagnostics;
using System.Reflection;
using System.Transactions;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// The receipt rules of <see cref="EfAuditWriter{TContext}"/> on real SQLite files: when COMMITTED is returned (only when durability is
/// established), identical retries, conflicts, event size, the order of the checks, and what is loud instead of a receipt.
/// </summary>
[TestClass]
public sealed class EfAuditWriterReceiptTests
{
    internal static EfAuditWriter<AuditTestContext> NewWriter(TestContextFactory factory, EfAuditWriterOptions? options = null) => new(factory, options ?? new EfAuditWriterOptions());

    // ---- COMMITTED only when durability is established ----

    [TestMethod]
    [Timeout(60_000)]
    public async Task ANewEvent_OnASqliteFileWithTheDefaultSynchronousSetting_IsCommittedAndStoredOnce()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory());
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Committed, receipt.Status);
        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
        Assert.IsTrue(receipt.IsCommittedFor(writer.WriterId, entry));
        Assert.AreEqual(ReferenceEncoder.Encode(entry), Assert.ContainsSingle(file.Records(entry.Scope, entry.EventId)));
        Assert.AreEqual(0, writer.InFlightWrites, "the admission slot is returned");
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow("synchronous=FULL", AuditReceiptStatus.Committed)]
    [DataRow("synchronous=EXTRA", AuditReceiptStatus.Committed)]
    [DataRow("synchronous=NORMAL", AuditReceiptStatus.Accepted)]
    [DataRow("synchronous=OFF", AuditReceiptStatus.Accepted)]
    public async Task OnASqliteFile_TheSynchronousSettingDecidesBetweenCommittedAndAccepted(string pragma, AuditReceiptStatus expected)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        PragmaInterceptor setting = new(pragma);
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory(b => b.AddInterceptors(setting)));
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual(expected, receipt.Status, pragma);
        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
        Assert.AreEqual(expected == AuditReceiptStatus.Committed, receipt.IsCommittedFor(writer.WriterId, entry));
        Assert.AreEqual(1, file.RowCount(), "the row is stored either way: only the claim differs");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheSynchronousSetting_IsReadOnTheConnectionTheWriterSavesWith()
    {
        // synchronous is per connection. OFF is set only on the first connection, which is the writer's; any other connection
        // (a separate one opened to read the pragma) would report the default FULL and wrongly allow COMMITTED.
        using SqliteFile file = new SqliteFile().CreateSchema();
        PragmaInterceptor setting = new("synchronous=OFF") { FirstConnectionOnly = true };
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory(b => b.AddInterceptors(setting)));

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status);
        Assert.AreEqual(1, setting.Opens, "one connection served the pragma read and the save");
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AnInMemorySqliteDatabase_IsNeverCommitted_EvenWhenTheHostAssertsDurability(bool assertDurableCommit)
    {
        using SqliteConnection keeper = new("Data Source=:memory:");
        keeper.Open();
        TestContextFactory factory = new(b => b.UseSqlite(keeper));
        using (AuditTestContext setup = factory.CreateDbContext())
        {
            setup.Database.EnsureCreated();
        }

        EfAuditWriter<AuditTestContext> writer = NewWriter(factory, new EfAuditWriterOptions { AssertDurableCommit = assertDurableCommit });
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);
        AuditReceipt retry = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status, "an in-memory database is not durable, whatever synchronous says");
        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
        Assert.AreEqual(AuditReceiptStatus.Accepted, retry.Status);
        Assert.AreEqual(AuditReceiptReason.DuplicateRetry, retry.Reason);
    }

    // An empty data source is a temporary database: SQLite drops it when the connection closes. Unlike an in-memory database it reports a
    // journal mode and a synchronous setting that both count, so only the missing file keeps it from COMMITTED.
    [TestMethod]
    [Timeout(60_000)]
    public async Task ATemporarySqliteDatabase_WhoseSettingsBothCount_IsNeverCommitted_BecauseItHasNoFile()
    {
        using SqliteConnection keeper = new("Data Source=");
        keeper.Open();
        TestContextFactory factory = new(b => b.UseSqlite(keeper));
        using (AuditTestContext setup = factory.CreateDbContext())
        {
            setup.Database.EnsureCreated();
        }

        using (SqliteCommand command = keeper.CreateCommand())
        {
            command.CommandText = "PRAGMA journal_mode";
            Assert.AreEqual("delete", command.ExecuteScalar(), "the journal mode is one that counts");
            command.CommandText = "PRAGMA synchronous=EXTRA";
            command.ExecuteNonQuery();
            command.CommandText = "PRAGMA synchronous";
            Assert.AreEqual(3L, command.ExecuteScalar(), "synchronous is EXTRA, which a delete journal needs");
            command.CommandText = "SELECT file FROM pragma_database_list WHERE name = 'main'";
            Assert.AreEqual(string.Empty, command.ExecuteScalar(), "the main database has no file");
        }

        EfAuditWriter<AuditTestContext> writer = NewWriter(factory);
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);
        AuditReceipt retry = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason));
        Assert.IsFalse(receipt.IsCommittedFor(writer.WriterId!, entry));
        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry), (retry.Status, retry.Reason));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ForSqlite_TheHostAssertionCannotOverrideTheVerifiedSettings()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = NewWriter(
            file.NewFactory(b => b.AddInterceptors(new PragmaInterceptor("synchronous=OFF"))),
            new EfAuditWriterOptions { AssertDurableCommit = true });

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AProviderOtherThanSqlite_IsAcceptedUnlessTheHostAssertsDurability()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        Action<DbContextOptionsBuilder<AuditTestContext>> notSqlite = b => b.ReplaceService<IDatabaseProvider, RenamedProvider>();

        EfAuditWriter<AuditTestContext> unasserted = NewWriter(file.NewFactory(notSqlite));
        EfAuditWriter<AuditTestContext> asserted = NewWriter(file.NewFactory(notSqlite), new EfAuditWriterOptions { AssertDurableCommit = true });
        Web3AuditEvent first = TestEvents.Numbered(1);
        Web3AuditEvent second = TestEvents.Numbered(2);

        AuditReceipt withoutAssertion = await unasserted.WriteAsync(first, CancellationToken.None);
        AuditReceipt withAssertion = await asserted.WriteAsync(second, CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Accepted, withoutAssertion.Status);
        Assert.IsFalse(withoutAssertion.IsCommittedFor(unasserted.WriterId, first));
        Assert.AreEqual(AuditReceiptStatus.Committed, withAssertion.Status);
        Assert.IsTrue(withAssertion.IsCommittedFor(asserted.WriterId, second));
        Assert.AreEqual(2, file.RowCount());
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AProviderOtherThanSqlite_AssertedDurable_DoesNotLookAtSqliteSettings()
    {
        // The host's assertion is the only evidence for another provider: the writer never reads a SQLite pragma for it.
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = NewWriter(
            file.NewFactory(b =>
            {
                b.ReplaceService<IDatabaseProvider, RenamedProvider>();
                b.AddInterceptors(new PragmaInterceptor("synchronous=OFF"));
            }),
            new EfAuditWriterOptions { AssertDurableCommit = true });

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Committed, receipt.Status);
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow("synchronous=FULL", false, AuditReceiptStatus.Committed)]
    [DataRow("synchronous=FULL", true, AuditReceiptStatus.Committed)]
    [DataRow("synchronous=OFF", false, AuditReceiptStatus.Accepted)]
    [DataRow("synchronous=OFF", true, AuditReceiptStatus.Accepted)]
    public async Task ForSqlite_TheStrictDurabilityCheck_ChangesNothing(string pragma, bool assertDurableCommit, AuditReceiptStatus expected)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        TransactionCounter transactions = new();
        EfAuditWriter<AuditTestContext> writer = NewWriter(
            file.NewFactory(b => b.AddInterceptors(new PragmaInterceptor(pragma), transactions)),
            new EfAuditWriterOptions { StrictDurabilityCheck = true, AssertDurableCommit = assertDurableCommit });

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual((expected, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason));
        Assert.AreEqual(0, transactions.Started);
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow(false, AuditReceiptStatus.Accepted)]
    [DataRow(true, AuditReceiptStatus.Committed)]
    public async Task ForAnotherProvider_TheStrictDurabilityCheck_ChangesNothing(bool assertDurableCommit, AuditReceiptStatus expected)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        TransactionCounter transactions = new();
        EfAuditWriter<AuditTestContext> writer = NewWriter(
            file.NewFactory(b =>
            {
                b.ReplaceService<IDatabaseProvider, RenamedProvider>();
                b.AddInterceptors(transactions);
            }),
            new EfAuditWriterOptions { StrictDurabilityCheck = true, AssertDurableCommit = assertDurableCommit });

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual((expected, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason));
        Assert.AreEqual(0, transactions.Started);
    }

    // A context that asks, for its own saves, for a transaction even round a single statement.
    private sealed class AlwaysTransactionContext : DbContext
    {
        public AlwaysTransactionContext(DbContextOptions<AlwaysTransactionContext> options)
            : base(options) => Database.AutoTransactionBehavior = AutoTransactionBehavior.Always;

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.AddWeb3Auditing();
    }

    // What the context's AutoTransactionBehavior was as each save began, and on which context.
    private sealed class SaveSettings : SaveChangesInterceptor
    {
        public List<(DbContext Context, AutoTransactionBehavior Behaviour)> Saves { get; } = [];

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Saves.Add((eventData.Context!, eventData.Context!.Database.AutoTransactionBehavior));
            return ValueTask.FromResult(result);
        }
    }

    // The writer's one INSERT needs no transaction, and in one the BEGIN or the COMMIT would wait outside CommandTimeout.
    [TestMethod]
    [Timeout(60_000)]
    public async Task AContextThatAlwaysWantsATransaction_GetsNoneForTheAuditSave_AndKeepsItsSettingWhenPooled()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        TransactionCounter transactions = new();
        SaveSettings settings = new();
        PooledDbContextFactory<AlwaysTransactionContext> factory = new(
            new DbContextOptionsBuilder<AlwaysTransactionContext>().UseSqlite(file.ConnectionString).AddInterceptors(transactions, settings).Options,
            poolSize: 1);
        EfAuditWriter<AlwaysTransactionContext> writer = new(factory, new EfAuditWriterOptions());

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason));
        Assert.AreEqual(0, transactions.Started);
        (DbContext saved, AutoTransactionBehavior duringTheSave) = Assert.ContainsSingle(settings.Saves);
        Assert.AreEqual(AutoTransactionBehavior.WhenNeeded, duringTheSave);
        using AlwaysTransactionContext next = factory.CreateDbContext();
        Assert.AreSame(saved, next, "the pool did not hand the writer's context out again, so nothing is shown about its setting");
        Assert.AreEqual(AutoTransactionBehavior.Always, next.Database.AutoTransactionBehavior);
    }

    // ---- a save that leaves no row ----

    private sealed class SuppressesTheSave(int reported = 0) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(reported));
    }

    private sealed class TakesTheRowOutOfTheSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            eventData.Context!.ChangeTracker.Clear();
            return ValueTask.FromResult(result);
        }
    }

    private sealed class DeletesTheRow : SaveChangesInterceptor
    {
        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            await eventData.Context!.Database.ExecuteSqlRawAsync("DELETE FROM web3_audit_events", cancellationToken);
            return result;
        }
    }

    // A save that returns and reports nothing written is not taken at its word: the one read decides, and finds no row here.
    [TestMethod]
    [Timeout(60_000)]
    [DataRow("an interceptor suppresses the save")]
    [DataRow("an interceptor takes the audit row out of the save")]
    [DataRow("the context's SaveChangesAsync does not call the base")]
    public async Task ASaveThatReportsNoRowWritten_AndStoredNone_IsUnknown(string what)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        Web3AuditEvent entry = TestEvents.Numbered(1);
        IAuditWriter writer = what switch
        {
            "an interceptor suppresses the save" => NewWriter(file.NewFactory(b => b.AddInterceptors(new SuppressesTheSave()))),
            "an interceptor takes the audit row out of the save" => NewWriter(file.NewFactory(b => b.AddInterceptors(new TakesTheRowOutOfTheSave()))),
            _ => new EfAuditWriter<ReportsNoRowContext>(ReportsNoRow(file, stores: false), new EfAuditWriterOptions()),
        };

        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), (receipt.Status, receipt.Reason));
        Assert.IsFalse(receipt.IsCommittedFor(writer.WriterId!, entry));
        Assert.AreEqual(0, file.RowCount());
    }

    // An override that stores the row and then answers for itself: the read finds the row, which is why it says DuplicateRetry.
    [TestMethod]
    [Timeout(60_000)]
    public async Task ASaveThatReportsNoRowWritten_AndStoredIt_IsSettledByTheRead()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<ReportsNoRowContext> writer = new(ReportsNoRow(file, stores: true), new EfAuditWriterOptions());
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry), (receipt.Status, receipt.Reason));
        Assert.AreEqual(1, file.RowCount());
    }

    // A suppressed save over a row that an earlier write stored: the same read as after a failed save tells a retry from a conflict.
    [TestMethod]
    [Timeout(60_000)]
    public async Task ASuppressedSaveOverAStoredRow_IsADuplicateRetryOrAConflict()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        Web3AuditEvent entry = TestEvents.Decision("evt-1");
        await NewWriter(file.NewFactory()).WriteAsync(entry, CancellationToken.None);
        EfAuditWriter<AuditTestContext> suppressed = NewWriter(file.NewFactory(b => b.AddInterceptors(new SuppressesTheSave())));

        AuditReceipt retry = await suppressed.WriteAsync(entry, CancellationToken.None);
        AuditReceipt other = await suppressed.WriteAsync((EventSpec.Decision() with { EventId = "evt-1", PolicyReference = "policy:other" }).Build(), CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry), (retry.Status, retry.Reason));
        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Conflict), (other.Status, other.Reason));
        Assert.AreEqual(1, file.RowCount());
    }

    private static ReportsNoRowFactory ReportsNoRow(SqliteFile file, bool stores) =>
        new(new DbContextOptionsBuilder<ReportsNoRowContext>().UseSqlite(file.ConnectionString).Options, stores);

    // The documented blind spot: the save says it wrote a row, and the receipt claims a row that is not there.
    [TestMethod]
    [Timeout(60_000)]
    [DataRow("the save is suppressed and reported as one row")]
    [DataRow("the INSERT is suppressed")]
    [DataRow("the row is deleted after the save")]
    public async Task AnInterceptorOfTheHosts_ThatLeavesNoRow_IsNotSeen(string what)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        IInterceptor host = what switch
        {
            "the save is suppressed and reported as one row" => new SuppressesTheSave(reported: 1),
            "the INSERT is suppressed" => new SuppressesTheInsert(),
            _ => new DeletesTheRow(),
        };
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory(b => b.AddInterceptors(host)));
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason));
        Assert.IsTrue(receipt.IsCommittedFor(writer.WriterId, entry));
        Assert.AreEqual(0, file.RowCount(), "nothing was stored: the page says so");
    }

    // ---- identity, retry and conflict ----

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheStoredRow_HasEveryColumnFilledFromTheEvent_AndTheRecordTextExactly()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory());
        Web3AuditEvent decision = (EventSpec.Decision() with { EventId = "evt-d", ItemOrdinal = 2, ActionWithheld = true, Disposition = AuditDisposition.Deny, FindingCodes = ["TX-01"] }).Build();
        Web3AuditEvent outcome = (EventSpec.Outcome() with { EventId = "evt-o", ObservedOutcome = AuditObservedOutcome.NotDispatched, ParentEventId = "evt-d" }).Build();

        await writer.WriteAsync(decision, CancellationToken.None);
        await writer.WriteAsync(outcome, CancellationToken.None);

        Dictionary<string, object> d = file.Row(decision.Scope, decision.EventId);
        Assert.AreEqual("tenant-a", d["scope"]);
        Assert.AreEqual("evt-d", d["event_id"]);
        Assert.AreEqual("security.engine", d["producer"]);
        Assert.AreEqual("op-0001", d["operation_id"]);
        Assert.AreEqual(2L, d["item_ordinal"]);
        Assert.AreEqual("attempt-1", d["attempt_id"]);
        Assert.AreEqual("decision", d["kind"]);
        Assert.AreEqual(EventSpec.Observed.ToUnixTimeMilliseconds(), d["observed_at_ms"]);
        Assert.AreEqual(DBNull.Value, d["parent_event_id"]);
        Assert.AreEqual("deny", d["disposition"]);
        Assert.AreEqual(DBNull.Value, d["outcome"]);
        Assert.AreEqual(1L, d["action_withheld"]);
        Assert.AreEqual(decision.ContentFingerprint.ToString("x16", System.Globalization.CultureInfo.InvariantCulture), d["content_fingerprint"]);
        Assert.AreEqual(1L, d["schema_version"]);
        Assert.AreEqual(ReferenceEncoder.Encode(decision), d["record"]);

        Dictionary<string, object> o = file.Row(outcome.Scope, outcome.EventId);
        Assert.AreEqual("outcome", o["kind"]);
        Assert.AreEqual("evt-d", o["parent_event_id"]);
        Assert.AreEqual(DBNull.Value, o["disposition"]);
        Assert.AreEqual("notDispatched", o["outcome"]);
        Assert.AreEqual(0L, o["action_withheld"]);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AHealthySingleRowWrite_IssuesOneInsert_AndNoExplicitTransactionOrConfirmationQuery()
    {
        // The design leans on the provider's atomic single statement: no redundant transaction, no read after a healthy write.
        using SqliteFile file = new SqliteFile().CreateSchema();
        CommandScript script = new();
        TransactionCounter transactions = new();
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory(b => b.AddInterceptors(script, transactions)));

        await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual(1, script.Inserts);
        Assert.AreEqual(0, script.Selects, "a healthy write is not followed by a read");
        Assert.AreEqual(0, transactions.Started, "EF Core runs one INSERT as a single atomic statement");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AnIdenticalRetry_IsCommittedAsDuplicateRetry_AndStoresNothingNew()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        CommandScript script = new();
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory(b => b.AddInterceptors(script)));
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt first = await writer.WriteAsync(entry, CancellationToken.None);
        AuditReceipt sameObject = await writer.WriteAsync(entry, CancellationToken.None);
        AuditReceipt rebuilt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (first.Status, first.Reason));
        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry), (sameObject.Status, sameObject.Reason));
        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry), (rebuilt.Status, rebuilt.Reason));
        Assert.IsTrue(sameObject.IsCommittedFor(writer.WriterId, entry), "the prior content was verified, so a retry may be committed");
        Assert.AreEqual(1, file.RowCount());
        Assert.AreEqual(2, script.Selects, "each retry resolved with exactly one read");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AnIdenticalRetry_OnAnUnverifiedSetting_StaysAccepted()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory(b => b.AddInterceptors(new PragmaInterceptor("synchronous=NORMAL"))));
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt first = await writer.WriteAsync(entry, CancellationToken.None);
        AuditReceipt retry = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), (first.Status, first.Reason));
        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry), (retry.Status, retry.Reason));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ARebuiltEventWithADifferentObservedAt_IsAConflict_AndTheStoredRecordIsUnchanged()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory());
        Web3AuditEvent original = TestEvents.Numbered(1);
        Web3AuditEvent rebuilt = (EventSpec.Decision() with { EventId = original.EventId, ObservedAt = EventSpec.Observed.AddMilliseconds(1) }).Build();

        AuditReceipt first = await writer.WriteAsync(original, CancellationToken.None);
        AuditReceipt conflict = await writer.WriteAsync(rebuilt, CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Committed, first.Status);
        Assert.AreEqual(AuditReceiptStatus.Failed, conflict.Status);
        Assert.AreEqual(AuditReceiptReason.Conflict, conflict.Reason);
        Assert.IsTrue(conflict.IsBoundTo(writer.WriterId, rebuilt));
        Assert.IsFalse(conflict.IsCommittedFor(writer.WriterId, rebuilt));
        Assert.AreEqual(ReferenceEncoder.Encode(original), Assert.ContainsSingle(file.Records(original.Scope, original.EventId)), "the first record wins and is never overwritten");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AConflictOnAnyField_IsDetectedFromTheRecord_NotFromTheFingerprint()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory());
        Web3AuditEvent original = TestEvents.Numbered(1);
        await writer.WriteAsync(original, CancellationToken.None);

        foreach (EventSpec variant in new[]
        {
            EventSpec.Decision() with { FindingCodes = ["X"] },
            EventSpec.Decision() with { Producer = "other.engine" },
            EventSpec.Decision() with { ActionWithheld = true, Disposition = AuditDisposition.Deny },
            EventSpec.Decision() with { OperationId = "op-0002" },
            EventSpec.Decision() with { ItemOrdinal = 1 },
        })
        {
            Web3AuditEvent changed = (variant with { EventId = original.EventId }).Build();

            AuditReceipt receipt = await writer.WriteAsync(changed, CancellationToken.None);

            Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Conflict), (receipt.Status, receipt.Reason));
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ASameFingerprintDifferentRecord_IsAConflict_BecauseRecordsAreComparedNeverFingerprintsAlone()
    {
        // The row already stored for the key carries the new event's fingerprint but another record. A writer that trusted the
        // fingerprint would call this a duplicate.
        using SqliteFile file = new SqliteFile().CreateSchema();
        Web3AuditEvent entry = TestEvents.Numbered(1);
        Web3AuditEvent other = (EventSpec.Decision() with { EventId = entry.EventId, FindingCodes = ["X"] }).Build();
        InsertRaw(file, entry, record: ReferenceEncoder.Encode(other));
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory());

        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Conflict), (receipt.Status, receipt.Reason));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AKeyThatDiffersOnlyByCase_OnACaseInsensitiveColumn_FailsClosedAsAConflict()
    {
        // The documented collation requirement: a case-insensitive database turns a distinct key into a PK violation, and the
        // resolution read finds another event's record. The writer reports a conflict, never a silent duplicate.
        using SqliteFile file = new();
        using (AuditTestContext context = file.NewFactory().CreateDbContext())
        {
            context.Database.EnsureCreated();
        }

        file.Execute("DROP TABLE web3_audit_events");
        file.Execute(CaseInsensitiveDdl);
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory());
        Web3AuditEvent lower = TestEvents.Decision("evt-case");
        Web3AuditEvent upper = TestEvents.Decision("EVT-CASE");

        AuditReceipt first = await writer.WriteAsync(lower, CancellationToken.None);
        AuditReceipt second = await writer.WriteAsync(upper, CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Committed, first.Status);
        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Conflict), (second.Status, second.Reason));
        Assert.AreEqual(1, file.RowCount());
    }

    private const string CaseInsensitiveDdl =
        "CREATE TABLE web3_audit_events (scope TEXT NOT NULL COLLATE NOCASE, event_id TEXT NOT NULL COLLATE NOCASE, producer TEXT NOT NULL, operation_id TEXT NOT NULL, item_ordinal INTEGER NOT NULL, attempt_id TEXT NOT NULL, kind TEXT NOT NULL, observed_at_ms INTEGER NOT NULL, parent_event_id TEXT NULL, disposition TEXT NULL, outcome TEXT NULL, action_withheld INTEGER NOT NULL, content_fingerprint TEXT NOT NULL, schema_version INTEGER NOT NULL, record TEXT NOT NULL, CONSTRAINT pk_web3_audit_events PRIMARY KEY (scope, event_id))";

    [TestMethod]
    [Timeout(60_000)]
    public async Task TwoScopes_MayUseTheSameEventId()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory());

        AuditReceipt a = await writer.WriteAsync(TestEvents.Numbered(1, scope: "tenant-a"), CancellationToken.None);
        AuditReceipt b = await writer.WriteAsync(TestEvents.Numbered(1, scope: "tenant-b"), CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (a.Status, a.Reason));
        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (b.Status, b.Reason));
        Assert.AreEqual(2, file.RowCount());
    }

    // ---- size ----

    [TestMethod]
    [Timeout(60_000)]
    public async Task AnEventOverMaxEventBytes_IsRejectedBeforeTheDatabaseIsTouched_AndAtTheLimitItIsAdmitted()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        TestContextFactory factory = file.NewFactory();
        Web3AuditEvent smallest = EventSpec.Smallest().Build();
        Web3AuditEvent oneByteOver = (EventSpec.Smallest() with { EventId = "ee" }).Build();
        Assert.AreEqual(128, smallest.GetCanonicalEncodedSize());
        Assert.AreEqual(129, oneByteOver.GetCanonicalEncodedSize());
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory, new EfAuditWriterOptions { MaxEventBytes = 128 });

        AuditReceipt over = await writer.WriteAsync(oneByteOver, CancellationToken.None);
        int createdForOversize = factory.Creates;
        AuditReceipt atLimit = await writer.WriteAsync(smallest, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.EventTooLarge), (over.Status, over.Reason));
        Assert.AreEqual(0, createdForOversize, "an oversized event never reaches the factory");
        Assert.AreEqual(AuditReceiptStatus.Committed, atLimit.Status);
        Assert.AreEqual(1, file.RowCount());
    }

    // ---- the order of the checks, and what is loud ----

    [TestMethod]
    [Timeout(60_000)]
    public void ANullEvent_Throws_Synchronously()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory());

        Assert.ThrowsExactly<ArgumentNullException>(() => writer.WriteAsync(null!, CancellationToken.None).AsTask());
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AnAlreadyCancelledToken_IsFailedAsCancelled_WithoutTouchingTheFactory()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        TestContextFactory factory = file.NewFactory();
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory);

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), new CancellationToken(true));

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled), (receipt.Status, receipt.Reason));
        Assert.AreEqual(0, factory.Creates);
        Assert.AreEqual(0, file.RowCount());
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ACancelledToken_IsCheckedBeforeTheSize_SoACancelledOversizedEventIsCancelled()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        TestContextFactory factory = file.NewFactory();
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory, new EfAuditWriterOptions { MaxEventBytes = 128 });

        AuditReceipt receipt = await writer.WriteAsync(OutcomeBattery.OversizedEvent(), new CancellationToken(true));

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled), (receipt.Status, receipt.Reason), "the order is cancelled, then size, then admission");
        Assert.AreEqual(0, factory.Creates);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ACancellationBetweenCreatingTheContextAndTheSave_IsFailedAsCancelled_NotResolvedAsUnknown()
    {
        // Another provider: no PRAGMA runs, so nothing but the writer's own last check sits between the context and the save. A save
        // started with a cancelled token would be treated as dispatched and resolved to UNKNOWN.
        using SqliteFile file = new SqliteFile().CreateSchema();
        using CancellationTokenSource cts = new();
        CommandScript script = new();
        TestContextFactory factory = file.NewFactory(b =>
        {
            b.ReplaceService<IDatabaseProvider, RenamedProvider>();
            b.AddInterceptors(script);
        });
        factory.OnCreated = _ => cts.Cancel();
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory);

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), cts.Token);

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled), (receipt.Status, receipt.Reason));
        Assert.AreEqual(0, script.Inserts);
        Assert.AreEqual(0, script.Selects, "nothing was dispatched, so nothing is resolved");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AnAmbientTransaction_Throws_BeforeAnythingElse_EvenWithACancelledTokenAndAnOversizedEvent()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        TestContextFactory factory = file.NewFactory();
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory, new EfAuditWriterOptions { MaxEventBytes = 128 });

        using (TransactionScope scope = new(TransactionScopeAsyncFlowOption.Enabled))
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None).AsTask());
            Assert.ThrowsExactly<InvalidOperationException>(() => writer.WriteAsync(TestEvents.Numbered(1), new CancellationToken(true)).AsTask());
            Assert.ThrowsExactly<InvalidOperationException>(() => writer.WriteAsync(OutcomeBattery.OversizedEvent(), CancellationToken.None).AsTask());
            await Task.Yield();
            Assert.ThrowsExactly<InvalidOperationException>(() => writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None).AsTask(), "the transaction flows into an async continuation");
            scope.Complete();
        }

        Assert.AreEqual(0, factory.Creates, "nothing was touched");
        Assert.AreEqual(0, file.RowCount());
        Assert.AreEqual(0, writer.InFlightWrites);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AnAmbientTransaction_IsRejectedWhenItReachesTheWriterThroughAnAwait()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory());

        async Task WriteInsideAsync()
        {
            await Task.Delay(1);
            await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        }

        using TransactionScope scope = new(TransactionScopeAsyncFlowOption.Enabled);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(WriteInsideAsync);
        scope.Complete();

        Assert.AreEqual(0, file.RowCount());
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task OutsideAScopeOrInsideASuppressedOne_TheWriteWorks_AndSurvivesTheOuterScopeRollingBack()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory());
        AuditReceipt inside;

        using (TransactionScope outer = new(TransactionScopeAsyncFlowOption.Enabled))
        {
            using TransactionScope suppress = new(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
            inside = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
            suppress.Complete();

            // the outer scope is disposed without Complete: it rolls back
        }

        Assert.AreEqual(AuditReceiptStatus.Committed, inside.Status);
        Assert.AreEqual(1, file.RowCount(), "an independent audit write is not part of the caller's transaction");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AContextThatAlreadyHasATransaction_IsDisposedAndRejected_BeforeAnythingIsStored()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        List<AuditTestContext> created = [];
        TestContextFactory factory = file.NewFactory();
        factory.OnCreated = context =>
        {
            context.Database.BeginTransaction();
            created.Add(context);
        };
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None).AsTask());

        Assert.HasCount(1, created);
        Assert.ThrowsExactly<ObjectDisposedException>(() => created[0].ChangeTracker.Entries().ToList(), "the writer disposed the context it rejected");
        Assert.AreEqual(0, file.RowCount());
        Assert.AreEqual(0, writer.InFlightWrites, "the slot is returned even though the write threw");

        // the writer recovers once the factory returns clean contexts
        factory.OnCreated = null;
        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        Assert.AreEqual(AuditReceiptStatus.Committed, receipt.Status);
    }

    // The audit save writes everything the context tracks as changed, so what the factory left unsaved would be committed with the row.
    [TestMethod]
    [Timeout(60_000)]
    [DataRow("added")]
    [DataRow("modified")]
    [DataRow("changed and not yet detected")]
    [DataRow("deleted")]
    public async Task AContextWithChangesThatAreNotSaved_IsDisposedAndRejected_BeforeAnythingIsStored(string change)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        file.Execute("INSERT INTO business_rows (Id, Name) VALUES (1, 'kept')");
        List<AuditTestContext> created = [];
        TestContextFactory factory = file.NewFactory();
        factory.OnCreated = context =>
        {
            switch (change)
            {
                case "added":
                    context.Add(new BusinessRow { Id = 2, Name = "new" });
                    break;
                case "modified":
                    BusinessRow modified = context.Set<BusinessRow>().Single();
                    modified.Name = "other";
                    context.Entry(modified).State = EntityState.Modified;
                    break;
                case "changed and not yet detected":
                    context.Set<BusinessRow>().Single().Name = "other";
                    break;
                default:
                    context.Remove(context.Set<BusinessRow>().Single());
                    break;
            }

            created.Add(context);
        };
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory);

        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None).AsTask());

        Assert.Contains("not saved", error.Message);
        Assert.HasCount(1, created, "no resolution read follows a misconfiguration");
        Assert.ThrowsExactly<ObjectDisposedException>(() => created[0].ChangeTracker.Entries().ToList(), "the writer disposed the context it rejected");
        Assert.AreEqual(0, file.RowCount());
        AssertOnlyTheKeptBusinessRow(file);
        Assert.AreEqual(0, writer.InFlightWrites, "the slot is returned even though the write threw");
    }

    // Tracking alone is harmless: the save writes nothing for an entity that has not changed. With change detection off, the save
    // does not write a change that nothing detected, so that passes too.
    [TestMethod]
    [Timeout(60_000)]
    [DataRow("tracked and unchanged")]
    [DataRow("changed, with change detection off")]
    public async Task AContextThatOnlyTracksWhatTheSaveWouldNotWrite_IsUsed(string what)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        file.Execute("INSERT INTO business_rows (Id, Name) VALUES (1, 'kept')");
        TestContextFactory factory = file.NewFactory();
        factory.OnCreated = context =>
        {
            BusinessRow row = context.Set<BusinessRow>().Single();
            if (what == "changed, with change detection off")
            {
                context.ChangeTracker.AutoDetectChangesEnabled = false;
                row.Name = "other";
            }
        };
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory);

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason));
        Assert.AreEqual(1, file.RowCount());
        AssertOnlyTheKeptBusinessRow(file);
    }

    // The check runs change detection, which runs code of the host's. What that throws is treated like the rest of the context's
    // first use: an InvalidOperationException stays loud, anything else stored nothing and is a receipt.
    [TestMethod]
    [Timeout(60_000)]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AChangeDetectionThatThrows_StoresNothing(bool misconfiguration)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        TestContextFactory factory = file.NewFactory();
        factory.OnCreated = context => context.ChangeTracker.DetectingAllChanges += (_, _) =>
            throw (misconfiguration ? new InvalidOperationException("injected") : new TimeoutException("injected"));
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory);

        Task<AuditReceipt> write = writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None).AsTask();

        if (misconfiguration)
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => write);
        }
        else
        {
            AuditReceipt receipt = await write;
            Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable), (receipt.Status, receipt.Reason));
        }

        Assert.AreEqual(1, factory.Creates, "no resolution read: nothing was sent");
        Assert.AreEqual(0, file.RowCount());
    }

    // The check is of what the factory handed over. What a host's interceptor adds during the save is saved with the audit row.
    [TestMethod]
    [Timeout(60_000)]
    public async Task WhatASaveInterceptorOfTheHostsAdds_IsNotRefused_AndIsSavedWithTheAuditRow()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory(b => b.AddInterceptors(new AddsABusinessRow())));

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason));
        Assert.AreEqual(1, file.RowCount());
        using AuditTestContext context = file.NewFactory().CreateDbContext();
        Assert.AreEqual("outbox", Assert.ContainsSingle(context.Set<BusinessRow>().ToList()).Name);
    }

    // With a row added, the save is two statements, which EF Core puts in a transaction, and SQLite's provider times its BEGIN and
    // COMMIT by the connection string's "Default Timeout", not by CommandTimeout. This holds that documented limit and its remedy.
    // A context set to Never gets the transaction too, because the writer sets WhenNeeded.
    [TestMethod]
    [Timeout(60_000)]
    [DataRow(AutoTransactionBehavior.WhenNeeded, false)]
    [DataRow(AutoTransactionBehavior.Never, false)]
    [DataRow(AutoTransactionBehavior.WhenNeeded, true)]
    public async Task ASaveAHostsInterceptorAddsARowTo_WaitsForALockAtBeginOrCommit_AsLongAsTheConnectionString_NotTheCommandTimeout(AutoTransactionBehavior hostSetting, bool atCommit)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        if (atCommit)
        {
            // In delete mode a reader lets the write begin and insert, and holds up its COMMIT. In WAL, which EF Core gives a file
            // it creates, another writer holds up the BEGIN.
            file.Execute("PRAGMA journal_mode=DELETE");
        }

        string connectionString = new SqliteConnectionStringBuilder(file.ConnectionString) { DefaultTimeout = 3 }.ToString();
        TransactionCounter transactions = new();
        TestContextFactory factory = new(b => b.UseSqlite(connectionString).AddInterceptors(transactions, new AddsABusinessRow(), new PragmaInterceptor("synchronous=EXTRA")));
        factory.OnCreated = context => context.Database.AutoTransactionBehavior = hostSetting;
        EfAuditWriter<AuditTestContext> writer = NewWriter(
            factory,
            new EfAuditWriterOptions { CommandTimeout = TimeSpan.FromSeconds(1), ResolutionTimeout = TimeSpan.FromSeconds(1) });
        Web3AuditEvent entry = TestEvents.Numbered(1);
        AuditReceipt blocked;
        TimeSpan waited;

        using (SqliteConnection holder = new(file.ConnectionString))
        {
            holder.Open();
            using SqliteCommand hold = holder.CreateCommand();
            hold.CommandText = atCommit ? "BEGIN; SELECT COUNT(*) FROM web3_audit_events" : "BEGIN IMMEDIATE";
            hold.ExecuteScalar();
            Stopwatch clock = Stopwatch.StartNew();

            blocked = await writer.WriteAsync(entry, CancellationToken.None);
            waited = clock.Elapsed;

            using SqliteCommand rollback = holder.CreateCommand();
            rollback.CommandText = "ROLLBACK";
            rollback.ExecuteNonQuery();
        }

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), (blocked.Status, blocked.Reason));
        Assert.AreEqual(1, transactions.Started);
        Assert.IsGreaterThanOrEqualTo(2_500, (long)waited.TotalMilliseconds, "CommandTimeout, one second, did not end the wait");
        Assert.IsLessThan(15_000, (long)waited.TotalMilliseconds, "the connection string's timeout, not the provider's default of 30 seconds, ended it");
        Assert.AreEqual(0, file.RowCount());

        AuditReceipt retry = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (retry.Status, retry.Reason));
        using AuditTestContext stored = file.NewFactory().CreateDbContext();
        Assert.AreEqual("outbox", Assert.ContainsSingle(stored.Set<BusinessRow>().ToList()).Name);
    }

    private static void AssertOnlyTheKeptBusinessRow(SqliteFile file)
    {
        using AuditTestContext context = file.NewFactory().CreateDbContext();
        BusinessRow row = Assert.ContainsSingle(context.Set<BusinessRow>().ToList());
        Assert.AreEqual((1, "kept"), (row.Id, row.Name), "the audit write wrote no business data");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AContextWhoseModelLacksTheAuditEntity_IsRejectedLoudly_NotReportedAsStorageUnavailable()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        UnmappedFactory factory = new(file.ConnectionString);
        EfAuditWriter<UnmappedContext> writer = new(factory, new EfAuditWriterOptions());

        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None).AsTask());

        Assert.Contains("AddWeb3Auditing", error.Message);
        Assert.AreEqual(1, factory.Creates, "no resolution read follows a misconfiguration");
        Assert.AreEqual(0, file.RowCount());
    }

    // ---- failures before the save began ----

    [TestMethod]
    [Timeout(60_000)]
    public async Task AFactoryThatThrows_IsStorageUnavailable_WithNoResolutionRead()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        TestContextFactory factory = file.NewFactory();
        factory.FailCreate = _ => new InvalidOperationException("no container");
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory);

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable), (receipt.Status, receipt.Reason));
        Assert.AreEqual(1, factory.Creates, "nothing was dispatched, so there is nothing to resolve");
        Assert.AreEqual(0, writer.InFlightWrites);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ADatabaseThatCannotBeOpened_IsStorageUnavailable_AndNothingIsStored()
    {
        using TempDirectory directory = new();
        string missing = directory.Combine("no-such-folder/audit.db");
        TestContextFactory factory = new(b => b.UseSqlite(new SqliteConnectionStringBuilder { DataSource = missing, Pooling = false }.ToString()));
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory);

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable), (receipt.Status, receipt.Reason));
        Assert.AreEqual(1, factory.Creates);
        Assert.IsFalse(Directory.Exists(directory.Combine("no-such-folder")), "the writer never creates storage");
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AFailureWhileOpeningTheConnection_IsStorageUnavailable_AndNoInsertWasSent(bool anotherProvider)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        CommandScript script = new();
        PragmaInterceptor open = new() { OnOpened = _ => throw new IOException("connection refused") };
        TestContextFactory factory = file.NewFactory(b =>
        {
            if (anotherProvider)
            {
                b.ReplaceService<IDatabaseProvider, RenamedProvider>();
            }

            b.AddInterceptors(script, open);
        });
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory);

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable), (receipt.Status, receipt.Reason));
        Assert.AreEqual(0, script.Inserts);
        Assert.AreEqual(0, script.Selects, "a failure before the save is not resolved");
        Assert.AreEqual(1, factory.Creates);
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ACancellationAfterTheChecksButBeforeTheSave_IsFailedAsCancelled_AndNoInsertWasSent(bool anotherProvider)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        using CancellationTokenSource cts = new();
        CommandScript script = new();
        PragmaInterceptor open = new() { OnOpened = _ => cts.Cancel() };
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory(b =>
        {
            if (anotherProvider)
            {
                b.ReplaceService<IDatabaseProvider, RenamedProvider>();
            }

            b.AddInterceptors(script, open);
        }));

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), cts.Token);

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled), (receipt.Status, receipt.Reason));
        Assert.AreEqual(0, script.Inserts);
        Assert.AreEqual(0, file.RowCount());
    }

    // ---- identity and capability ----

    [TestMethod]
    [Timeout(60_000)]
    public void TheWriter_ReportsItsIdentityAndDurable_ThroughTheInterface()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> generated = NewWriter(file.NewFactory());
        EfAuditWriter<AuditTestContext> named = NewWriter(file.NewFactory(), new EfAuditWriterOptions { WriterId = "ef:main-store" });

        IAuditWriter viaGenerated = ViaInterface.Of(generated);
        IAuditWriter viaNamed = ViaInterface.Of(named);

        Assert.StartsWith("ef:", viaGenerated.WriterId);
        Assert.AreEqual(generated.WriterId, viaGenerated.WriterId);
        Assert.AreNotEqual(generated.WriterId, NewWriter(file.NewFactory()).WriterId, "each instance gets its own identity");
        Assert.AreEqual("ef:main-store", viaNamed.WriterId);
        Assert.AreEqual(AuditWriterDurability.Durable, viaNamed.Durability);
        Assert.AreEqual(AuditWriterDurability.Durable, viaGenerated.Durability);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheWriter_ImplementsTheCapabilityMembersItself_NotTheInterfaceDefaults()
    {
        InterfaceMapping map = typeof(EfAuditWriter<AuditTestContext>).GetInterfaceMap(typeof(IAuditWriter));

        foreach (string accessor in new[] { "get_WriterId", "get_Durability" })
        {
            int index = Array.FindIndex(map.InterfaceMethods, m => m.Name == accessor);
            Assert.IsGreaterThanOrEqualTo(0, index, accessor);
            Assert.AreEqual(typeof(EfAuditWriter<AuditTestContext>), map.TargetMethods[index].DeclaringType, accessor);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task EveryReceipt_IsBoundToTheWriterAndTheExactEvent_AndIsACoherentPair()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory());
        Web3AuditEvent entry = TestEvents.Numbered(1);

        foreach (CancellationToken token in new[] { CancellationToken.None, CancellationToken.None, new CancellationToken(true) })
        {
            AuditReceipt receipt = await writer.WriteAsync(entry, token);

            Assert.IsTrue(receipt.IsBoundTo(writer.WriterId, entry));
            Assert.IsFalse(receipt.IsBoundTo(writer.WriterId, TestEvents.Numbered(2)));
            _ = new AuditReceipt(receipt.Status, receipt.Reason, receipt.WriterId, entry);
        }
    }

    // ---- helpers ----

    private static void InsertRaw(SqliteFile file, Web3AuditEvent entry, string record) => file.Execute(
        "INSERT INTO web3_audit_events (scope, event_id, producer, operation_id, item_ordinal, attempt_id, kind, observed_at_ms, parent_event_id, disposition, outcome, action_withheld, content_fingerprint, schema_version, record) VALUES ($s, $e, 'p', 'o', 0, 'a', 'decision', 0, NULL, NULL, NULL, 0, $f, 1, $r)",
        c =>
        {
            c.Parameters.AddWithValue("$s", entry.Scope);
            c.Parameters.AddWithValue("$e", entry.EventId);
            c.Parameters.AddWithValue("$f", entry.ContentFingerprint.ToString("x16", System.Globalization.CultureInfo.InvariantCulture));
            c.Parameters.AddWithValue("$r", record);
        });

    internal sealed class UnmappedFactory(string connectionString) : IDbContextFactory<UnmappedContext>
    {
        private int _creates;

        public int Creates => Volatile.Read(ref _creates);

        public UnmappedContext CreateDbContext()
        {
            Interlocked.Increment(ref _creates);
            return new UnmappedContext(new DbContextOptionsBuilder<UnmappedContext>().UseSqlite(connectionString).Options);
        }
    }
}
