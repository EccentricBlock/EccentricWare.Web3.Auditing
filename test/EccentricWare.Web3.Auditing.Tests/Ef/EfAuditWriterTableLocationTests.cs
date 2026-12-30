using System.Data.Common;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// The settings the SQLite durability check reads are those of the main database, so the row has to go there. EF Core's INSERT names
/// the table without a schema, and SQLite looks such a name up in <c>temp</c>, then <c>main</c>, then each attached database. Every
/// writer here runs with <c>synchronous=EXTRA</c> on a main database that is a file, so that only the place of the table is left to
/// decide between COMMITTED and ACCEPTED.
/// </summary>
[TestClass]
public sealed class EfAuditWriterTableLocationTests
{
    private const string Table = "web3_audit_events";

    private static EfAuditWriter<AuditTestContext> NewWriter(TestContextFactory factory) => EfAuditWriterReceiptTests.NewWriter(factory);

    // A factory whose every connection first runs the statements, then asks for synchronous=EXTRA on the main database.
    private static TestContextFactory Factory(SqliteFile main, params string[] onOpen) => main.NewFactory(b => b.AddInterceptors(Opening(onOpen)));

    private static PragmaInterceptor Opening(string[] statements) => new("synchronous=EXTRA")
    {
        OnOpened = connection =>
        {
            foreach (string statement in statements)
            {
                Execute(connection, statement);
            }
        },
    };

    private static void Execute(DbConnection connection, string sql)
    {
        using DbCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string Attach(string path) => $"ATTACH '{path.Replace("'", "''", StringComparison.Ordinal)}' AS aux";

    // The statement that created the audit table, for the same table in another schema.
    private static string CreateIn(string schema)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        using Microsoft.Data.Sqlite.SqliteConnection connection = new(file.ConnectionString);
        connection.Open();
        using Microsoft.Data.Sqlite.SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"SELECT sql FROM sqlite_master WHERE type = 'table' AND name = '{Table}'";
        string sql = (string)command.ExecuteScalar()!;
        string created = sql.Replace($"CREATE TABLE \"{Table}\"", $"CREATE TABLE {schema}.\"{Table}\"", StringComparison.Ordinal);
        Assert.AreNotEqual(sql, created, "the table name was found in the statement");
        return created;
    }

    private static async Task AssertReceipts(AuditReceiptStatus expected, IAuditWriter writer, bool retry = true)
    {
        Web3AuditEvent entry = TestEvents.Numbered(1);
        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);
        Assert.AreEqual((expected, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason));
        Assert.AreEqual(expected == AuditReceiptStatus.Committed, receipt.IsCommittedFor(writer.WriterId!, entry));
        if (!retry)
        {
            return;
        }

        AuditReceipt again = await writer.WriteAsync(entry, CancellationToken.None);
        Assert.AreEqual((expected, AuditReceiptReason.DuplicateRetry), (again.Status, again.Reason), "a retry claims no more than the first write");
        Assert.AreEqual(expected == AuditReceiptStatus.Committed, again.IsCommittedFor(writer.WriterId!, entry));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ATableInMain_IsCommitted_AlsoWithTheSameNameInAnAttachedDatabase()
    {
        using SqliteFile main = new SqliteFile().CreateSchema();
        using SqliteFile aux = new SqliteFile().CreateSchema();

        await AssertReceipts(AuditReceiptStatus.Committed, NewWriter(Factory(main, Attach(aux.Path))));

        Assert.AreEqual(1, main.RowCount(), "main is searched before an attached database");
        Assert.AreEqual(0, aux.RowCount());
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow("synchronous=EXTRA", "journal_mode=WAL")]
    [DataRow("synchronous=OFF", "journal_mode=OFF")]
    public async Task ATableOnlyInAnAttachedFile_IsAccepted_WhateverThatDatabasesSettings_AndSoIsARetry(string level, string journal)
    {
        using SqliteFile main = new();
        using SqliteFile aux = new SqliteFile().CreateSchema();

        await AssertReceipts(AuditReceiptStatus.Accepted, NewWriter(Factory(main, Attach(aux.Path), "PRAGMA aux." + level, "PRAGMA aux." + journal)));

        Assert.AreEqual(1, aux.RowCount(), "the row went to the attached database");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ATableOnlyInAnAttachedInMemoryDatabase_IsAccepted()
    {
        using SqliteFile main = new();

        await AssertReceipts(AuditReceiptStatus.Accepted, NewWriter(Factory(main, "ATTACH ':memory:' AS aux", CreateIn("aux"))), retry: false);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ATemporaryTableOfTheSameName_ShadowsTheTableInMain_AndIsAccepted()
    {
        using SqliteFile main = new SqliteFile().CreateSchema();

        await AssertReceipts(AuditReceiptStatus.Accepted, NewWriter(Factory(main, CreateIn("temp"))), retry: false);

        Assert.AreEqual(0, main.RowCount(), "the row went to the temporary table and is gone");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ATemporaryViewOfTheSameName_ThatSendsTheRowElsewhere_IsAccepted()
    {
        using SqliteFile main = new SqliteFile().CreateSchema();
        using SqliteFile aux = new SqliteFile().CreateSchema();
        (string columns, string values) = InsertedRow(main);

        await AssertReceipts(
            AuditReceiptStatus.Accepted,
            NewWriter(Factory(
                main,
                Attach(aux.Path),
                $"CREATE TEMP VIEW {Table} AS SELECT * FROM aux.{Table}",
                $"CREATE TEMP TRIGGER redirect INSTEAD OF INSERT ON {Table} BEGIN INSERT INTO aux.{Table} ({columns}) VALUES ({values}); END")),
            retry: false);

        Assert.AreEqual((0L, 1L), (main.RowCount(), aux.RowCount()));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ATemporaryObjectThatDoesNotTakeTheName_ChangesNothing()
    {
        using SqliteFile main = new SqliteFile().CreateSchema();

        // A table of another name, and a trigger that has the table's name: a trigger does not take a table's name.
        await AssertReceipts(
            AuditReceiptStatus.Committed,
            NewWriter(Factory(main, "CREATE TEMP TABLE scratch (x)", $"CREATE TEMP TRIGGER {Table} AFTER INSERT ON scratch BEGIN SELECT 1; END")));
    }

    // A blind spot, stated on the EF page: the check looks up the table and not the triggers on it.
    [TestMethod]
    [Timeout(60_000)]
    public async Task ATriggerOfTheHosts_ThatMovesTheRowOutOfMain_IsNotSeen()
    {
        using SqliteFile main = new SqliteFile().CreateSchema();
        using SqliteFile aux = new SqliteFile().CreateSchema();

        (string columns, string values) = InsertedRow(main);

        await AssertReceipts(
            AuditReceiptStatus.Committed,
            NewWriter(Factory(
                main,
                Attach(aux.Path),
                $"CREATE TEMP TRIGGER move AFTER INSERT ON main.{Table} BEGIN INSERT INTO aux.{Table} ({columns}) VALUES ({values}); DELETE FROM main.{Table} WHERE event_id = new.event_id; END")),
            retry: false);

        Assert.AreEqual((0L, 1L), (main.RowCount(), aux.RowCount()));
    }

    // A blind spot, stated on the EF page: SQLite drops the row without an error, and EF Core's INSERT reports it written.
    [TestMethod]
    [Timeout(60_000)]
    public async Task ATriggerOfTheHosts_ThatDropsTheInsertWithoutAnError_IsNotSeen()
    {
        using SqliteFile main = new SqliteFile().CreateSchema();

        await AssertReceipts(
            AuditReceiptStatus.Committed,
            NewWriter(Factory(main, $"CREATE TEMP TRIGGER drop_row BEFORE INSERT ON main.{Table} BEGIN SELECT RAISE(IGNORE); END")),
            retry: false);

        Assert.AreEqual(0, main.RowCount());
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow(false, AuditReceiptStatus.Committed)]
    [DataRow(true, AuditReceiptStatus.Accepted)]
    public async Task ARenamedTable_IsLookedUpByTheNameInTheModel(bool attachedOnly, AuditReceiptStatus expected)
    {
        using SqliteFile holder = new();
        using SqliteFile empty = new();
        using (RenamedTableContext setup = new(Options(holder, [])))
        {
            setup.Database.EnsureCreated();
        }

        SqliteFile main = attachedOnly ? empty : holder;
        RenamedFactory factory = new(Options(main, attachedOnly ? [Attach(holder.Path)] : []));

        await AssertReceipts(expected, new EfAuditWriter<RenamedTableContext>(factory, new EfAuditWriterOptions()));
    }

    // SQLite compares names without regard to ASCII case, so the INSERT reaches a table that differs from the model only in case.
    [TestMethod]
    [Timeout(60_000)]
    public async Task ATableWhoseNameDiffersFromTheModelOnlyInCase_IsTheSameTable()
    {
        using SqliteFile main = new();
        using (RenamedTableContext setup = new(Options(main, [])))
        {
            setup.Database.EnsureCreated();
        }

        main.Execute("ALTER TABLE Host_Audit RENAME TO moved");
        main.Execute("ALTER TABLE moved RENAME TO host_audit");

        await AssertReceipts(AuditReceiptStatus.Committed, new EfAuditWriter<RenamedTableContext>(new RenamedFactory(Options(main, [])), new EfAuditWriterOptions()));
    }

    // The lookup is answered from the schema that the connection has cached. A long-lived connection must still see a table that
    // another connection created since.
    [TestMethod]
    [Timeout(60_000)]
    public async Task ATableCreatedAfterTheConnectionLoadedItsSchema_IsFound()
    {
        using SqliteFile main = new();
        using Microsoft.Data.Sqlite.SqliteConnection keeper = new(main.ConnectionString);
        keeper.Open();
        Execute(keeper, "PRAGMA journal_mode=WAL");
        Execute(keeper, "CREATE TABLE other (x)");
        EfAuditWriter<AuditTestContext> writer = NewWriter(new TestContextFactory(b => b.UseSqlite(keeper)));
        AuditReceipt before = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        Assert.AreEqual(AuditReceiptStatus.Unknown, before.Status, "there is no table yet");

        main.Execute(CreateIn("main"));
        AuditReceipt after = await writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (after.Status, after.Reason));
    }

    // The audit table's columns, and the same columns of the row a trigger is handed.
    private static (string Columns, string Values) InsertedRow(SqliteFile file)
    {
        using Microsoft.Data.Sqlite.SqliteConnection connection = new(file.ConnectionString);
        connection.Open();
        using Microsoft.Data.Sqlite.SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"SELECT group_concat(name, ', '), group_concat('new.' || name, ', ') FROM pragma_table_info('{Table}')";
        using Microsoft.Data.Sqlite.SqliteDataReader reader = command.ExecuteReader();
        Assert.IsTrue(reader.Read());
        return (reader.GetString(0), reader.GetString(1));
    }

    private static DbContextOptions<RenamedTableContext> Options(SqliteFile main, string[] onOpen) =>
        new DbContextOptionsBuilder<RenamedTableContext>().UseSqlite(main.ConnectionString).AddInterceptors(Opening(onOpen)).Options;

    private sealed class RenamedTableContext(DbContextOptions<RenamedTableContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.AddWeb3Auditing();
            modelBuilder.Entity<Web3AuditRecord>().ToTable("Host_Audit");
        }
    }

    private sealed class RenamedFactory(DbContextOptions<RenamedTableContext> options) : IDbContextFactory<RenamedTableContext>
    {
        public RenamedTableContext CreateDbContext() => new(options);
    }
}
