using System.Data.Common;
using System.Text;
using System.Transactions;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using EccentricWare.Web3.Auditing.Tests.Ef;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace EccentricWare.Web3.Auditing.Tests.Documentation;

// Hosts whose model sets something for every property of a CLR type, as the migrations page names it.
internal sealed class BoolsAsIntegersContext(DbContextOptions<BoolsAsIntegersContext> options) : DbContext(options)
{
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) => configurationBuilder.Properties<bool>().HaveConversion<int>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.AddWeb3Auditing();
}

internal sealed class ShortStringsContext(DbContextOptions<ShortStringsContext> options) : DbContext(options)
{
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) => configurationBuilder.Properties<string>().HaveColumnType("varchar(200)");

    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.AddWeb3Auditing();
}

internal static class HelperSql
{
    // What Migrate runs on PostgreSQL for a migration that calls the helper and records this context's model.
    public static string With(DbContext context)
    {
        MigrationBuilder builder = new(context.Database.ProviderName);
        builder.CreateWeb3AuditTable();
        IReadOnlyList<MigrationCommand> commands = context.GetService<IMigrationsSqlGenerator>()
            .Generate(builder.Operations, context.GetService<IDesignTimeModel>().Model);
        return string.Join("\n", commands.Select(c => c.CommandText));
    }
}

// The known limits that the user pages state, each run as the page describes it, so that a page cannot keep a limit that the code no
// longer has. These tests pin behaviour that a host must plan around, not behaviour that the package promises.
[TestClass]
public sealed class DocumentedLimitTests
{
    // Stands in for an interceptor that redacts what a host saves.
    private sealed class RedactsTheRecord : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            foreach (var row in eventData.Context!.ChangeTracker.Entries<Web3AuditRecord>())
            {
                row.Property(r => r.Record).CurrentValue = "redacted";
            }

            return ValueTask.FromResult(result);
        }
    }

    // Stands in for an interceptor that sets something for the session in a transaction and never ends it.
    private sealed class LeavesATransactionOpen : DbConnectionInterceptor
    {
        public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            await using DbCommand command = connection.CreateCommand();
            command.CommandText = "BEGIN";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    // A naming rule applied to the whole model after the audit table is mapped, as a naming-convention helper does.
    private sealed class RenamingContext(DbContextOptions<RenamingContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.AddWeb3Auditing();
            foreach (var property in modelBuilder.Model.GetEntityTypes().SelectMany(e => e.GetProperties()))
            {
                property.SetColumnName("c_" + property.GetColumnName());
            }
        }
    }

    private sealed class RenamingFactory(string connectionString) : IDbContextFactory<RenamingContext>
    {
        public RenamingContext CreateDbContext() => new(new DbContextOptionsBuilder<RenamingContext>().UseSqlite(connectionString).Options);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AWrongSqliteFileName_InADirectoryThatExists_CreatesAnEmptyDatabase_AndTheWriteIsUnknown()
    {
        using TempDirectory directory = new();
        string path = directory.Combine("mistyped.db");
        EfAuditWriter<AuditTestContext> writer = new(
            new TestContextFactory(b => b.UseSqlite(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString())),
            new EfAuditWriterOptions());

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), (receipt.Status, receipt.Reason));
        Assert.IsTrue(File.Exists(path));
    }

    // Neither lock stops the durability check, which only an exclusive lock does: the save is what waits and fails.
    [TestMethod]
    [Timeout(60_000)]
    [DataRow("BEGIN IMMEDIATE")]
    [DataRow("BEGIN; SELECT COUNT(*) FROM web3_audit_events")]
    public async Task AWriteTransactionOrALongRead_InARollbackJournalDatabase_LeavesTheWriteUnknown(string held)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        file.Execute("PRAGMA journal_mode=DELETE");
        EfAuditWriter<AuditTestContext> writer = new(
            file.NewFactory(),
            new EfAuditWriterOptions { CommandTimeout = TimeSpan.FromSeconds(1), ResolutionTimeout = TimeSpan.FromSeconds(1) });
        using SqliteConnection holder = new(file.ConnectionString);
        holder.Open();
        using SqliteCommand command = holder.CreateCommand();
        command.CommandText = held;
        command.ExecuteNonQuery();

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), (receipt.Status, receipt.Reason));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ARewritingInterceptor_LetsADifferentEventUnderTheSameKeyPassAsADuplicate()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = new(file.NewFactory(b => b.AddInterceptors(new RedactsTheRecord())), new EfAuditWriterOptions());
        Web3AuditEvent first = TestEvents.Numbered(1);
        Web3AuditEvent other = (EventSpec.Decision() with { EventId = first.EventId, Producer = "another.producer" }).Build();
        Assert.AreNotEqual(first, other);

        AuditReceipt stored = await writer.WriteAsync(first, CancellationToken.None);
        AuditReceipt receipt = await writer.WriteAsync(other, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (stored.Status, stored.Reason));
        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry), (receipt.Status, receipt.Reason));
        Assert.IsTrue(receipt.IsCommittedFor(writer.WriterId, other));
        Assert.AreEqual("redacted", Assert.ContainsSingle(file.Records(first.Scope, first.EventId)));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ATransactionLeftOpenInPlainSql_GivesCommittedWithNoRow_OnSqlite()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = new(file.NewFactory(b => b.AddInterceptors(new LeavesATransactionOpen())), new EfAuditWriterOptions());

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason));
        Assert.AreEqual(0, file.RowCount());
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheHelpersColumnTypes_FollowAConversionOrColumnType_OfTheMigrationsModel()
    {
        using BoolsAsIntegersContext integers = new(new DbContextOptionsBuilder<BoolsAsIntegersContext>().UseNpgsql(o => o.SetPostgresVersion(AuditSqlScripts.PostgresMajor, 0)).Options);
        using ShortStringsContext strings = new(new DbContextOptionsBuilder<ShortStringsContext>().UseNpgsql(o => o.SetPostgresVersion(AuditSqlScripts.PostgresMajor, 0)).Options);

        string converted = HelperSql.With(integers);
        string shortened = HelperSql.With(strings);

        Assert.Contains("action_withheld integer NOT NULL", converted);
        Assert.Contains("record text NOT NULL", converted);
        Assert.Contains("action_withheld boolean NOT NULL", shortened);
        Assert.Contains("record varchar(200) NOT NULL", shortened);
        Assert.Contains("scope varchar(200) COLLATE \"C\" NOT NULL", shortened);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AModelWideNamingRule_ThatTheCreatedTableDoesNotFollow_LeavesEveryWriteUnknown()
    {
        using SqliteFile file = new();
        file.Execute(AuditSqlScripts.Read(AuditSqlScripts.SqlitePath)); // the names the helper creates too
        EfAuditWriter<RenamingContext> writer = new(new RenamingFactory(file.ConnectionString), new EfAuditWriterOptions());
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt first = await writer.WriteAsync(entry, CancellationToken.None);
        AuditReceipt retry = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), (first.Status, first.Reason));
        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), (retry.Status, retry.Reason));
        Assert.AreEqual(0, file.RowCount());
    }

    // The enlistment limit of the EF page is PostgreSQL's alone because of this.
    [TestMethod]
    public void TheSqliteProvider_RefusesToEnlistInASystemTransaction()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        using SqliteConnection connection = new(file.ConnectionString);
        connection.Open();
        using CommittableTransaction transaction = new();

        Assert.Throws<Exception>(() => connection.EnlistTransaction(transaction));
    }

    // What the reading page says about the globalisation mode. The invariant CI leg runs the other half.
    [TestMethod]
    [Timeout(60_000)]
    public async Task ARowWithANonAsciiEventId_CannotBePagedPast_UnderInvariantGlobalization()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        // Put there as another process, with globalisation support, would have: this one may not be able to build the event.
        foreach ((string id, int item) in new[] { ("\u00E9vt-1", 0), ("evt-2", 1) })
        {
            file.Execute(
                "INSERT INTO web3_audit_events (scope, event_id, producer, operation_id, item_ordinal, attempt_id, kind, observed_at_ms, action_withheld, content_fingerprint, schema_version, record) "
                + "VALUES ('tenant-a', $id, 'p', 'op-1', $item, 'a-1', 'verification', 0, 0, '0000000000000000', 1, '{}')",
                c =>
                {
                    c.Parameters.AddWithValue("$id", id);
                    c.Parameters.AddWithValue("$item", item);
                });
        }

        EfAuditReader<AuditTestContext> reader = new(file.NewFactory(), new EfAuditReaderOptions());

        using AuditRowPage whole = await reader.ReadRowsByOperationAsync("tenant-a", "op-1", pageSize: 10);
        using AuditRowPage cut = await reader.ReadRowsByOperationAsync("tenant-a", "op-1", pageSize: 1);

        Assert.AreEqual(AuditReadStatus.Success, whole.Status);
        Assert.AreEqual(2, whole.Count);
        Assert.AreEqual(TestEnv.RuntimeCanNormalise ? AuditReadStatus.Success : AuditReadStatus.CorruptRecord, cut.Status);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task RemovingTheLockFile_LetsASecondWriterStart_WhoseRetentionDeletesTheFirstOnesLiveFile()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows does not delete a file that is held open with these sharing modes.");
        }

        using TempDirectory directory = new();
        // The smallest quota the writer accepts, so that the second writer's first file needs the room of every other one.
        JsonlAuditWriterOptions options = new() { DirectoryPath = directory.Path, MaxFileBytes = 8192, MaxTotalBytes = 8192 };
        Web3AuditEvent mine = TestEvents.Numbered(1);
        Web3AuditEvent theirs = TestEvents.Numbered(2);
        using JsonlAuditWriter first = new(options);
        Assert.AreEqual(AuditReceiptStatus.Accepted, (await first.WriteAsync(mine, CancellationToken.None)).Status);
        Assert.ThrowsExactly<IOException>(() => new JsonlAuditWriter(options), "with the lock file there, a second writer is refused");

        File.Delete(directory.Combine(JsonlAuditWriter.LockFileName));
        using JsonlAuditWriter second = new(options);
        Assert.AreEqual(AuditReceiptStatus.Accepted, (await second.WriteAsync(theirs, CancellationToken.None)).Status);
        AuditReceipt retry = await first.WriteAsync(mine, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry), (retry.Status, retry.Reason));
        string onDisk = string.Concat(Directory.GetFiles(directory.Path, "*.jsonl").Select(File.ReadAllText));
        Assert.DoesNotContain(mine.EventId, onDisk, "the line the retry answers for is in no file");
        Assert.Contains(theirs.EventId, onDisk);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TruncatingTheOpenFile_LeavesNulBytesBeforeTheNextLine_WhichTheReaderSampleReports()
    {
        using JsonlHarness harness = JsonlHarness.Create();
        Web3AuditEvent a = TestEvents.Numbered(1);
        Web3AuditEvent b = TestEvents.Numbered(2);
        Web3AuditEvent c = TestEvents.Numbered(3);
        await harness.Writer.WriteAsync(a, CancellationToken.None);
        string path = harness.Files().Single().Path;

        // What copytruncate does once it has copied the file.
        using (FileStream other = new(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            other.SetLength(0);
        }

        Assert.AreEqual(AuditReceiptStatus.Accepted, (await harness.Writer.WriteAsync(b, CancellationToken.None)).Status);
        Assert.AreEqual(AuditReceiptStatus.Accepted, (await harness.Writer.WriteAsync(c, CancellationToken.None)).Status);

        byte[] bytes;
        using (FileStream reading = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            using MemoryStream copy = new();
            reading.CopyTo(copy);
            bytes = copy.ToArray();
        }

        int hole = JsonlHarness.ExpectedLine(a).Length;
        Assert.AreEqual(-1, bytes.AsSpan(0, hole).IndexOfAnyExcept((byte)0), "the writer wrote at its own offset, so only NUL bytes come before it");
        CollectionAssert.AreEqual(JsonlHarness.ExpectedLine(b), bytes.AsSpan(hole, JsonlHarness.ExpectedLine(b).Length).ToArray());

        (List<(string Scope, string EventId)> keys, List<int> unreadable) = DocSamples.ReadAuditKeys(path);

        CollectionAssert.AreEqual(new[] { 1 }, unreadable, "the line that holds the NUL bytes and b");
        CollectionAssert.AreEqual(new[] { (c.Scope, c.EventId) }, keys, "the lines after it are still read");
    }

    [TestMethod]
    public void TheReaderSample_ReportsEveryKindOfLineItCannotUse_AndReadsOn()
    {
        using TempDirectory directory = new();
        string path = directory.Combine("audit-20260101T000000000Z-000000.jsonl");
        Web3AuditEvent entry = TestEvents.Numbered(1);
        // Not JSON; JSON with no scope; JSON that is not an object; a scope that is not a string; a null scope; a null event ID; then a
        // good line.
        File.WriteAllBytes(path, [.. Encoding.UTF8.GetBytes("{\"scope\"\n{}\n7\n{\"scope\":7,\"eventId\":\"e\"}\n{\"scope\":null,\"eventId\":\"e\"}\n{\"scope\":\"s\",\"eventId\":null}\n"), .. JsonlHarness.ExpectedLine(entry)]);

        (List<(string Scope, string EventId)> keys, List<int> unreadable) = DocSamples.ReadAuditKeys(path);

        CollectionAssert.AreEqual(new[] { 1, 2, 3, 4, 5, 6 }, unreadable);
        CollectionAssert.AreEqual(new[] { (entry.Scope, entry.EventId) }, keys);
    }
}

// The same for the limits that need PostgreSQL.
[TestClass]
[TestCategory(PostgresFixture.Category)]
public sealed class DocumentedPostgresLimitTests
{
    private sealed class LeavesATransactionOpen : DbConnectionInterceptor
    {
        public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            await using DbCommand command = connection.CreateCommand();
            command.CommandText = "BEGIN";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public TestContext TestContext { get; set; } = null!;

    private Task<PostgresScope> ScopeAsync() => PostgresFixture.Durable.ScopeAsync(GetType(), TestContext.CancellationToken);

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow(false, AuditReceiptStatus.Committed, AuditReceiptReason.Retained)]
    [DataRow(true, AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable)]
    public async Task ATransactionLeftOpenInPlainSql_GivesCommittedWithNoRow_UnlessTheStrictCheckIsOn(bool strict, AuditReceiptStatus status, AuditReceiptReason reason)
    {
        await using PostgresScope pg = await ScopeAsync();
        EfAuditWriter<AuditTestContext> writer = new(
            pg.NewFactory(b => b.AddInterceptors(new LeavesATransactionOpen())),
            new EfAuditWriterOptions { AssertDurableCommit = true, StrictDurabilityCheck = strict });

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), CancellationToken.None);

        Assert.AreEqual((status, reason), (receipt.Status, receipt.Reason));
        Assert.IsEmpty(await pg.RecordsAsync(TestContext.CancellationToken));
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow(false, AuditReceiptStatus.Committed, AuditReceiptReason.Retained)]
    [DataRow(true, AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable)]
    public async Task AConnectionEnlistedBehindEfCoresBack_IsNotSeen_UnlessTheStrictCheckIsOn(bool strict, AuditReceiptStatus status, AuditReceiptReason reason)
    {
        await using PostgresScope pg = await ScopeAsync();
        using CommittableTransaction transaction = new();
        TestContextFactory factory = pg.NewFactory();
        factory.OnCreated = context =>
        {
            context.Database.OpenConnection();
            ((NpgsqlConnection)context.Database.GetDbConnection()).EnlistTransaction(transaction); // not Database.EnlistTransaction
        };
        EfAuditWriter<AuditTestContext> writer = new(factory, new EfAuditWriterOptions { AssertDurableCommit = true, StrictDurabilityCheck = strict });

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), CancellationToken.None);
        transaction.Rollback();

        Assert.AreEqual((status, reason), (receipt.Status, receipt.Reason));
        Assert.IsEmpty(await pg.RecordsAsync(TestContext.CancellationToken));
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow(true, AuditReceiptStatus.Committed, AuditReceiptReason.Retained, 1)]
    [DataRow(false, AuditReceiptStatus.Unknown, AuditReceiptReason.None, 0)]
    public async Task AModelWideConversion_IsFollowedByTheHelpersTable_AndNotByTheScripts(bool helper, AuditReceiptStatus status, AuditReceiptReason reason, int rows)
    {
        await using PostgresScope pg = await PostgresFixture.Durable.EmptyScopeAsync(TestContext.CancellationToken);
        DbContextOptions<BoolsAsIntegersContext> options = new DbContextOptionsBuilder<BoolsAsIntegersContext>().UseNpgsql(pg.ConnectionString).Options;
        await using (BoolsAsIntegersContext context = new(options))
        {
            string sql = helper ? HelperSql.With(context) : AuditSqlScripts.Read(AuditSqlScripts.PostgresPath);
            await AuditSqlScripts.ApplyToPostgresAsync(pg.ConnectionString, sql, TestContext.CancellationToken);
        }

        PooledDbContextFactory<BoolsAsIntegersContext> factory = new(options);
        EfAuditWriter<BoolsAsIntegersContext> writer = new(factory, new EfAuditWriterOptions { AssertDurableCommit = true });
        EfAuditReader<BoolsAsIntegersContext> reader = new(factory, new EfAuditReaderOptions());
        Web3AuditEvent entry = pg.Event(1);

        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((status, reason), (receipt.Status, receipt.Reason));
        Assert.HasCount(rows, await pg.RecordsAsync(TestContext.CancellationToken));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => (await reader.ReadRowAsync(entry.Scope, entry.EventId)).Dispose());
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task AModelWideColumnType_ShortensTheHelpersRecordColumn()
    {
        await using PostgresScope pg = await PostgresFixture.Durable.EmptyScopeAsync(TestContext.CancellationToken);
        DbContextOptions<ShortStringsContext> options = new DbContextOptionsBuilder<ShortStringsContext>().UseNpgsql(pg.ConnectionString).Options;
        await using (ShortStringsContext context = new(options))
        {
            await AuditSqlScripts.ApplyToPostgresAsync(pg.ConnectionString, HelperSql.With(context), TestContext.CancellationToken);
        }

        EfAuditWriter<ShortStringsContext> writer = new(new PooledDbContextFactory<ShortStringsContext>(options), new EfAuditWriterOptions { AssertDurableCommit = true });
        Web3AuditEvent entry = pg.Event(1);
        Assert.IsGreaterThan(200, JsonlHarness.ExpectedLine(entry).Length - 1, "the record does not fit the column");

        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), (receipt.Status, receipt.Reason));
        Assert.IsEmpty(await pg.RecordsAsync(TestContext.CancellationToken));
    }
}
