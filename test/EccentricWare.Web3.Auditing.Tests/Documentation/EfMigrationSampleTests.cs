using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using HostDbContext = EccentricWare.Web3.Auditing.Tests.Documentation.DocSamples.HostDbContext;

namespace EccentricWare.Web3.Auditing.Tests.Documentation;

/// <summary>
/// The migration sample of docs/migrations.md on real SQLite files, applied with <c>Migrate</c> by the host's context (test code: the
/// package never calls it). The schema it builds is compared with the one <c>EnsureCreated</c> builds from the model and with the one
/// the checked-in script builds, and a writer must work on it.
/// <para>
/// SQLite's catalogue holds no column length (every string column is <c>TEXT</c>), so these comparisons cannot see a wrong length.
/// Lengths are compared on the migration operations (EfMigrationBuilderTests) and on PostgreSQL (EfMigrationPostgresTests).
/// </para>
/// </summary>
[TestClass]
public sealed class EfMigrationSampleTests
{
    private static DbContextOptions<HostDbContext> Options(string connectionString, Action<DbContextOptionsBuilder<HostDbContext>>? configure = null)
    {
        DbContextOptionsBuilder<HostDbContext> builder = new DbContextOptionsBuilder<HostDbContext>().UseSqlite(connectionString);
        configure?.Invoke(builder);
        return builder.Options;
    }

    private static string ConnectionStringFor(TempDirectory directory, string name) => new SqliteConnectionStringBuilder { DataSource = directory.Combine(name), Pooling = false }.ToString();

    private static void Migrate(string connectionString, string? target = null)
    {
        using HostDbContext context = new(Options(connectionString));
        context.GetService<IMigrator>().Migrate(target);
    }

    // Every table and index of the audit schema, as SQLite stores its definition, with the whitespace collapsed.
    private static List<string> Objects(string connectionString)
    {
        using SqliteConnection connection = new(connectionString);
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT type || ' ' || name || ': ' || sql FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' AND name NOT LIKE '__EF%' ORDER BY type, name";
        using SqliteDataReader reader = command.ExecuteReader();
        List<string> objects = [];
        while (reader.Read())
        {
            objects.Add(System.Text.RegularExpressions.Regex.Replace(reader.GetString(0), @"\s+", " "));
        }

        return objects;
    }

    [TestMethod]
    [Timeout(60_000)]
    public void Migrate_WithTheSample_BuildsTheSameSqliteSchemaAsTheModelAndAsTheCheckedInScript()
    {
        using TempDirectory directory = new();
        string migrated = ConnectionStringFor(directory, "migrated.db");
        string created = ConnectionStringFor(directory, "created.db");
        string scripted = ConnectionStringFor(directory, "scripted.db");

        Migrate(migrated);
        using (HostDbContext context = new(Options(created)))
        {
            context.Database.EnsureCreated();
        }

        AuditSqlScripts.ApplyToSqlite(scripted, AuditSqlScripts.Read(AuditSqlScripts.SqlitePath));

        // The definitions SQLite stores, then what its catalogue says about columns and indexes.
        List<string> expected = Objects(created);
        Assert.HasCount(3, expected, "the model has one table and two indexes");
        CollectionAssert.AreEqual(expected, Objects(migrated), "the migration against the model");
        CollectionAssert.AreEqual(expected, Objects(scripted), "the script against the model");
        CollectionAssert.AreEqual(AuditCatalogue.Sqlite(created), AuditCatalogue.Sqlite(migrated));
        CollectionAssert.AreEqual(AuditCatalogue.Sqlite(created), AuditCatalogue.Sqlite(scripted));
        CollectionAssert.AreEqual(
            new[]
            {
                "index | ix_web3_audit_events_scope_observed_event | 0 | c | 0 | 0 | scope | BINARY | 0",
                "index | ix_web3_audit_events_scope_observed_event | 0 | c | 0 | 1 | observed_at_ms | BINARY | 0",
                "index | ix_web3_audit_events_scope_observed_event | 0 | c | 0 | 2 | event_id | BINARY | 0",
                "index | ix_web3_audit_events_scope_operation_item_event | 0 | c | 0 | 0 | scope | BINARY | 0",
                "index | ix_web3_audit_events_scope_operation_item_event | 0 | c | 0 | 1 | operation_id | BINARY | 0",
                "index | ix_web3_audit_events_scope_operation_item_event | 0 | c | 0 | 2 | item_ordinal | BINARY | 0",
                "index | ix_web3_audit_events_scope_operation_item_event | 0 | c | 0 | 3 | event_id | BINARY | 0",
                "index | sqlite_autoindex_web3_audit_events_1 | 1 | pk | 0 | 0 | scope | BINARY | 0",
                "index | sqlite_autoindex_web3_audit_events_1 | 1 | pk | 0 | 1 | event_id | BINARY | 0",
            },
            AuditCatalogue.Sqlite(migrated).Where(l => l.StartsWith("index", StringComparison.Ordinal)).ToArray());
        SqliteConnection.ClearAllPools();
    }

    [TestMethod]
    [Timeout(60_000)]
    public void AfterMigrate_TheModelHasNoPendingChanges_AndAModelOnlyChangeIsOne()
    {
        using TempDirectory directory = new();
        string connectionString = ConnectionStringFor(directory, "pending.db");
        Migrate(connectionString);

        using (HostDbContext context = new(Options(connectionString)))
        {
            Assert.IsFalse(context.Database.HasPendingModelChanges(), "the snapshot describes the model, whatever the migration's bodies call");
            CollectionAssert.AreEqual(new[] { "20260101000000_AddWeb3AuditEvents" }, context.Database.GetAppliedMigrations().ToArray());
            Assert.IsEmpty(context.Database.GetPendingMigrations().ToArray());
        }

        using (HostDbContext changed = new(Options(connectionString, b => b.ReplaceService<IModelCustomizer, ExtraIndexCustomizer>())))
        {
            Assert.IsTrue(changed.Database.HasPendingModelChanges(), "an index added to the model is a pending change");
        }

        // A second run applies nothing: the history table makes a migration idempotent, not the statements.
        Migrate(connectionString);
        SqliteConnection.ClearAllPools();
    }

    [TestMethod]
    [Timeout(60_000)]
    public void MigratingDown_DropsTheTableAndItsIndexes_AndTheRowsInIt()
    {
        using TempDirectory directory = new();
        string connectionString = ConnectionStringFor(directory, "down.db");
        Migrate(connectionString);
        using (HostDbContext context = new(Options(connectionString)))
        {
            context.StageWeb3Audit(TestEvents.Numbered(1));
            context.SaveChanges();
        }

        Migrate(connectionString, Migration.InitialDatabase);

        Assert.IsEmpty(Objects(connectionString));
        SqliteConnection.ClearAllPools();
    }

    [TestMethod]
    [Timeout(60_000)]
    public void Migrate_OntoAnExistingTable_Fails_BecauseNothingIsCreatedConditionally()
    {
        using TempDirectory directory = new();
        string connectionString = ConnectionStringFor(directory, "existing.db");
        AuditSqlScripts.ApplyToSqlite(connectionString, "CREATE TABLE web3_audit_events (scope TEXT)");

        SqliteException error = Assert.ThrowsExactly<SqliteException>(() => Migrate(connectionString));

        Assert.Contains("already exists", error.Message);
        CollectionAssert.AreEqual(new[] { "table web3_audit_events: CREATE TABLE web3_audit_events (scope TEXT)" }, Objects(connectionString));
        SqliteConnection.ClearAllPools();
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AWriter_StoresAndCommitsAnEvent_OnADatabaseMigratedWithTheSample()
    {
        using TempDirectory directory = new();
        string connectionString = ConnectionStringFor(directory, "writer.db");
        Migrate(connectionString);
        EfAuditWriter<HostDbContext> writer = new(new MigratedFactory(Options(connectionString)), new EfAuditWriterOptions());
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);
        AuditReceipt retry = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason));
        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry), (retry.Status, retry.Reason));
        SqliteConnection.ClearAllPools();
    }

    // What docs/migrations.md and docs/ef-writer.md say of the journal mode: EF Core switches to wal only a database file that it
    // creates itself, so one built by the script, or migrated after something else created the file, stays in delete mode.
    [TestMethod]
    [Timeout(60_000)]
    [DataRow("new file, Migrate", "wal", AuditReceiptStatus.Committed)]
    [DataRow("empty file, Migrate", "delete", AuditReceiptStatus.Accepted)]
    [DataRow("new file, script", "delete", AuditReceiptStatus.Accepted)]
    public async Task OnlyAFileThatEfCoreCreated_IsInWal_AndCommitsAtTheDefaultSynchronous(string route, string journalMode, AuditReceiptStatus status)
    {
        using TempDirectory directory = new();
        string connectionString = ConnectionStringFor(directory, "journal.db");
        if (route == "empty file, Migrate")
        {
            using SqliteConnection first = new(connectionString);
            first.Open();
        }

        if (route == "new file, script")
        {
            AuditSqlScripts.ApplyToSqlite(connectionString, AuditSqlScripts.Read(AuditSqlScripts.SqlitePath));
        }
        else
        {
            Migrate(connectionString);
        }

        EfAuditWriter<HostDbContext> writer = new(new MigratedFactory(Options(connectionString)), new EfAuditWriterOptions());

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual((status, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason));
        using SqliteConnection connection = new(connectionString);
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode";
        Assert.AreEqual(journalMode, command.ExecuteScalar());
        SqliteConnection.ClearAllPools();
    }

    // SQLite has no schemas. EF Core ignores a model's schema there, so a model shared with PostgreSQL still works, with no schema
    // given to the helper (which refuses one).
    [TestMethod]
    [Timeout(60_000)]
    public async Task AModelWithASchema_WritesToTheUnqualifiedTableOnSqlite()
    {
        using TempDirectory directory = new();
        string connectionString = ConnectionStringFor(directory, "schema.db");
        Migrate(connectionString);
        DbContextOptions<HostDbContext> options = Options(connectionString, b => b.ReplaceService<IModelCustomizer, DefaultSchemaCustomizer>());
        await using (HostDbContext context = new(options))
        {
            Assert.AreEqual(DefaultSchemaCustomizer.Schema, context.Model.FindEntityType(typeof(Web3AuditRecord))!.GetSchema(), "the model names a schema");
        }

        EfAuditWriter<HostDbContext> writer = new(new MigratedFactory(options), new EfAuditWriterOptions());

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason));
        SqliteConnection.ClearAllPools();
    }

    private sealed class MigratedFactory(DbContextOptions<HostDbContext> options) : IDbContextFactory<HostDbContext>
    {
        public HostDbContext CreateDbContext() => new(options);
    }
}
