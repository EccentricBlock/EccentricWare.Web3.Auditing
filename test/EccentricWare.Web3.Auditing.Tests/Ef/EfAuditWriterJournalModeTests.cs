using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// The SQLite durability check also reads <c>PRAGMA journal_mode</c> on the connection the save uses. <c>synchronous=FULL</c> with the
/// rollback journal in memory or switched off can corrupt the database in a crash, so it cannot support COMMITTED. In <c>delete</c>
/// mode the commit is the removal of the journal, and only <c>synchronous=EXTRA</c> syncs the directory after it, so
/// <c>FULL</c> cannot support COMMITTED there either.
/// </summary>
[TestClass]
public sealed class EfAuditWriterJournalModeTests
{
    private static EfAuditWriter<AuditTestContext> NewWriter(TestContextFactory factory) => EfAuditWriterReceiptTests.NewWriter(factory);

    [TestMethod]
    [Timeout(60_000)]
    [DataRow("journal_mode=MEMORY")]
    [DataRow("journal_mode=OFF")]
    public async Task AnUnsafeJournalMode_WithSynchronousFull_IsAcceptedNotCommitted_AndTheRowIsStored(string journal)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory(b => b.AddInterceptors(new PragmaInterceptor("synchronous=FULL", journal))));
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);
        AuditReceipt retry = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason), journal);
        Assert.IsFalse(receipt.IsCommittedFor(writer.WriterId, entry));
        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry), (retry.Status, retry.Reason), "a retry does not claim what the first write could not");
        Assert.AreEqual(ReferenceEncoder.Encode(entry), Assert.ContainsSingle(file.Records(entry.Scope, entry.EventId)), "the row is stored either way: only the claim differs");
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow("journal_mode=TRUNCATE", "synchronous=FULL")]
    [DataRow("journal_mode=TRUNCATE", "synchronous=EXTRA")]
    [DataRow("journal_mode=PERSIST", "synchronous=FULL")]
    [DataRow("journal_mode=PERSIST", "synchronous=EXTRA")]
    [DataRow("journal_mode=WAL", "synchronous=FULL")]
    [DataRow("journal_mode=WAL", "synchronous=EXTRA")]
    public async Task TruncatePersistAndWal_WithSynchronousFullOrExtra_AreCommitted(string journal, string level)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory(b => b.AddInterceptors(new PragmaInterceptor(level, journal))));
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason), journal);
        Assert.IsTrue(receipt.IsCommittedFor(writer.WriterId, entry));
        Assert.AreEqual(1, file.RowCount());
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow("synchronous=FULL", AuditReceiptStatus.Accepted)]
    [DataRow("synchronous=EXTRA", AuditReceiptStatus.Committed)]
    public async Task ADeleteJournal_IsCommittedOnlyWithSynchronousExtra_AndSoIsARetry(string level, AuditReceiptStatus expected)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory(b => b.AddInterceptors(new PragmaInterceptor(level, "journal_mode=DELETE"))));
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);
        AuditReceipt retry = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((expected, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason), level);
        Assert.AreEqual((expected, AuditReceiptReason.DuplicateRetry), (retry.Status, retry.Reason), level);
        Assert.AreEqual(expected == AuditReceiptStatus.Committed, receipt.IsCommittedFor(writer.WriterId, entry), level);
        Assert.AreEqual(expected == AuditReceiptStatus.Committed, retry.IsCommittedFor(writer.WriterId, entry), level);
        Assert.AreEqual(1, file.RowCount());
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow("journal_mode=DELETE")]
    [DataRow("journal_mode=WAL")]
    public async Task ASafeJournalMode_WithSynchronousBelowFull_IsStillAccepted(string journal)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory(b => b.AddInterceptors(new PragmaInterceptor("synchronous=NORMAL", journal))));

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status, "the journal check adds to the synchronous check, it does not replace it");
    }

    [TestMethod]
    public void AFileCreatedByEnsureCreated_StartsInWalMode_WhichIsOneOfTheSafeModes()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        using Microsoft.Data.Sqlite.SqliteConnection connection = new(file.ConnectionString);
        connection.Open();
        using Microsoft.Data.Sqlite.SqliteCommand command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode";

        object? mode = command.ExecuteScalar();

        Assert.AreEqual("wal", mode);
        Assert.IsTrue(EfAuditWriter<AuditTestContext>.IsCrashSafeJournalMode(mode));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheJournalMode_IsReadOnTheConnectionTheWriterSavesWith()
    {
        // journal_mode=MEMORY is set only on the first connection, which is the writer's. A separate connection opened to read the
        // pragma would see the file's own mode (the database leaves WAL when that connection switches) and wrongly allow COMMITTED.
        using SqliteFile file = new SqliteFile().CreateSchema();
        PragmaInterceptor setting = new("journal_mode=MEMORY") { FirstConnectionOnly = true };
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory(b => b.AddInterceptors(setting)));

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status);
        Assert.AreEqual(1, setting.Opens, "one connection served the pragma reads and the save");
        Assert.AreEqual(1, file.RowCount());
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow("PRAGMA synchronous")]
    [DataRow("PRAGMA journal_mode")]
    [DataRow(EfAuditWriter<AuditTestContext>.SqliteMainFileSql)]
    public async Task ADurabilityPragmaThatThrows_IsFailedAsStorageUnavailable_NeverTreatedAsDurable_AndNothingIsStored(string failing)
    {
        // Only the one named PRAGMA throws, the others read the real values (synchronous FULL, a delete or wal journal, a file). A
        // writer that read a throwing check as "durable" would go on to save and return COMMITTED.
        using SqliteFile file = new SqliteFile().CreateSchema();
        List<PragmaFailingConnection> connections = [];
        TestContextFactory factory = new(builder =>
        {
            PragmaFailingConnection connection = new(file.ConnectionString, failing);
            connections.Add(connection);
            builder.UseSqlite(connection).AddInterceptors(new PragmaInterceptor("synchronous=FULL"));
        });
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory);
        Web3AuditEvent entry = TestEvents.Numbered(1);

        try
        {
            AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);

            Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable), (receipt.Status, receipt.Reason), failing);
            Assert.AreEqual(0, file.RowCount(), "the durability check failed before the save began");
            Assert.AreEqual(1, factory.Creates, "no resolution read follows a failure before the save");
            Assert.AreEqual(0, writer.InFlightWrites);
        }
        finally
        {
            foreach (PragmaFailingConnection connection in connections)
            {
                connection.Dispose();
            }
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheFailingConnectionHelper_RunsEveryOtherCommandNormally_SoTheTestAboveFailsForTheNamedPragmaOnly()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        List<PragmaFailingConnection> connections = [];
        TestContextFactory factory = new(builder =>
        {
            PragmaFailingConnection connection = new(file.ConnectionString, "PRAGMA no_such_pragma");
            connections.Add(connection);
            builder.UseSqlite(connection).AddInterceptors(new PragmaInterceptor("synchronous=FULL"));
        });
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory);
        Web3AuditEvent entry = TestEvents.Numbered(1);

        try
        {
            AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);

            Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason), "with no matching text the helper changes nothing");
            Assert.AreEqual(1, file.RowCount());
        }
        finally
        {
            foreach (PragmaFailingConnection connection in connections)
            {
                connection.Dispose();
            }
        }
    }

    [TestMethod]
    [DataRow("delete", true)]
    [DataRow("truncate", true)]
    [DataRow("persist", true)]
    [DataRow("wal", true)]
    [DataRow("WAL", true)]
    [DataRow("Delete", true)]
    [DataRow("memory", false)]
    [DataRow("off", false)]
    [DataRow("MEMORY", false)]
    [DataRow("", false)]
    [DataRow("wal2", false)]
    [DataRow("deleted", false)]
    [DataRow("something-new", false)]
    public void OnlyTheFourJournalModesThatKeepARecoverableJournalCount_CaseInsensitively_AndAnythingElseDoesNot(string mode, bool expected) =>
        Assert.AreEqual(expected, EfAuditWriter<AuditTestContext>.IsCrashSafeJournalMode(mode), mode);

    [TestMethod]
    public void AJournalModeThatIsNotText_IsNotCrashSafe()
    {
        Assert.IsFalse(EfAuditWriter<AuditTestContext>.IsCrashSafeJournalMode(null));
        Assert.IsFalse(EfAuditWriter<AuditTestContext>.IsCrashSafeJournalMode(DBNull.Value));
        Assert.IsFalse(EfAuditWriter<AuditTestContext>.IsCrashSafeJournalMode(2L));
    }
}
