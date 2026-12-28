using System.Data.Common;
using System.Globalization;
using System.Transactions;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// The table and the receipt rules of <see cref="EfAuditWriter{TContext}"/> on PostgreSQL, on the durable fixture. By default the
/// writer does not verify this provider's durability, so a successful save is ACCEPTED unless the host asserts it. With
/// <see cref="EfAuditWriterOptions.StrictDurabilityCheck"/> it is checked: see <see cref="EfAuditWriterPostgresDurabilityTests"/>.
/// </summary>
[TestClass]
[TestCategory(PostgresFixture.Category)]
public sealed class EfAuditWriterPostgresTests
{
    // Records what made a save fail, so a test can show that a retry really met the primary key.
    private sealed class SaveFailures : SaveChangesInterceptor
    {
        public List<(string SqlState, string? Constraint)> Seen { get; } = [];

        public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            PostgresException error = Assert.IsInstanceOfType<PostgresException>(eventData.Exception.InnerException);
            Seen.Add((error.SqlState, error.ConstraintName));
            return Task.CompletedTask;
        }
    }

    // Enlists the context in the transaction while the writer is opening it: after anything the writer looked at before the open.
    private sealed class EnlistOnOpen(Transaction transaction) : DbConnectionInterceptor
    {
        public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            eventData.Context!.Database.EnlistTransaction(transaction);
            return Task.CompletedTask;
        }
    }

    private static readonly (string, string?) KeyViolation = (PostgresErrorCodes.UniqueViolation, "pk_web3_audit_events");

    private static EfAuditWriter<AuditTestContext> NewWriter(TestContextFactory factory, EfAuditWriterOptions? options = null) => EfAuditWriterReceiptTests.NewWriter(factory, options);

    private Task<PostgresScope> ScopeAsync() => PostgresFixture.Durable.ScopeAsync(GetType(), TestContext!.CancellationToken);

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task TheTableTheseTestsRunOn_IsTheScripts_WithTheModelsColumnsKeyAndIndexes_InAUtf8Database()
    {
        await using PostgresScope pg = await ScopeAsync();
        CancellationToken ct = TestContext!.CancellationToken;

        List<string> columns = await pg.QueryAsync(
            "SELECT column_name, data_type, character_maximum_length, is_nullable FROM information_schema.columns WHERE table_name = 'web3_audit_events'",
            ct);
        CollectionAssert.AreEquivalent(
            EfModelTests.ExpectedColumns.Select(c => string.Join(
                " | ",
                c.Name,
                c.ClrType == typeof(int) ? "integer" : c.ClrType == typeof(long) ? "bigint" : c.ClrType == typeof(bool) ? "boolean"
                    : c.Fixed ? "character" : c.MaxLength is null ? "text" : "character varying",
                c.MaxLength?.ToString(CultureInfo.InvariantCulture) ?? "NULL",
                c.Nullable ? "YES" : "NO")).ToList(),
            columns);
        CollectionAssert.AreEqual(AuditCatalogue.ExpectedPostgres(), await AuditCatalogue.PostgresAsync(pg, ct), "the keys, indexes and collations of the helper's table");
        CollectionAssert.AreEqual(new[] { "UTF8" }, await pg.QueryAsync("SHOW server_encoding", ct));
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task ANewEvent_IsAcceptedNotCommitted_AndStoredByOneInsert_WithNoTransactionAndNoRead()
    {
        await using PostgresScope pg = await ScopeAsync();
        CommandScript script = new();
        TransactionCounter transactions = new();
        TestContextFactory factory = pg.NewFactory(b => b.AddInterceptors(script, transactions));
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory);
        Web3AuditEvent entry = pg.Event(1);

        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason), "the server is durable, and by default the writer does not check it");
        Assert.IsFalse(receipt.IsCommittedFor(writer.WriterId, entry));
        Assert.IsTrue(receipt.IsBoundTo(writer.WriterId, entry));
        Assert.AreEqual((1, 0, 0), (script.Inserts, script.Selects, transactions.Started));
        Assert.AreEqual(1, factory.Creates);
        Assert.AreEqual(ReferenceEncoder.Encode(entry), Assert.ContainsSingle(await pg.RecordsAsync(TestContext!.CancellationToken)).Value);
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task AContextEnlistedInATransaction_Throws_AndNoInsertIsSent_WhetherItWasEnlistedBeforeOrAsTheWriterOpenedIt(bool strict, bool asItOpens)
    {
        // Not ambient: Transaction.Current stays null and Database.CurrentTransaction too, yet a save would be part of this
        // transaction and go with its rollback.
        await using PostgresScope pg = await ScopeAsync();
        CommandScript script = new();
        using CommittableTransaction transaction = new();
        TestContextFactory factory = pg.NewFactory(b =>
        {
            b.AddInterceptors(script);
            if (asItOpens)
            {
                b.AddInterceptors(new EnlistOnOpen(transaction));
            }
        });
        List<AuditTestContext> created = [];
        factory.OnCreated = context =>
        {
            created.Add(context);
            if (!asItOpens)
            {
                context.Database.OpenConnection();
                context.Database.EnlistTransaction(transaction);
            }
        };
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory, new EfAuditWriterOptions { AssertDurableCommit = true, StrictDurabilityCheck = strict });

        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => writer.WriteAsync(pg.Event(1), CancellationToken.None).AsTask());

        Assert.Contains("enlisted", error.Message);
        Assert.AreEqual(0, script.Inserts);
        Assert.AreEqual(1, factory.Creates, "no resolution read follows a misconfiguration");
        Assert.ThrowsExactly<ObjectDisposedException>(() => Assert.ContainsSingle(created).ChangeTracker.Entries().ToList(), "the writer disposed the context it rejected");
        Assert.AreEqual(0, writer.InFlightWrites);
        transaction.Rollback();
        Assert.IsEmpty(await pg.RecordsAsync(TestContext!.CancellationToken));
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow(false, AuditReceiptStatus.Accepted)]
    [DataRow(true, AuditReceiptStatus.Committed)]
    public async Task ARetryOfAStoredEvent_IsADuplicateRetry_ResolvedFromARealPrimaryKeyViolationByOneRead(bool assertDurableCommit, AuditReceiptStatus expected)
    {
        await using PostgresScope pg = await ScopeAsync();
        await using PostgresScope other = await ScopeAsync();
        CommandScript script = new();
        SaveFailures failures = new();
        TestContextFactory factory = pg.NewFactory(b => b.AddInterceptors(script, failures));
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory, new EfAuditWriterOptions { AssertDurableCommit = assertDurableCommit });
        Web3AuditEvent entry = pg.Event(1);

        // The same event ID in another scope is another event, which the read for this one must not find.
        Assert.AreEqual(AuditReceiptReason.Retained, (await writer.WriteAsync(other.Event(1), CancellationToken.None)).Reason);
        AuditReceipt first = await writer.WriteAsync(entry, CancellationToken.None);
        AuditReceipt retry = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((expected, AuditReceiptReason.Retained), (first.Status, first.Reason));
        Assert.AreEqual((expected, AuditReceiptReason.DuplicateRetry), (retry.Status, retry.Reason));
        Assert.AreEqual(expected == AuditReceiptStatus.Committed, retry.IsCommittedFor(writer.WriterId, entry));
        Assert.AreEqual(KeyViolation, Assert.ContainsSingle(failures.Seen));
        Assert.AreEqual(1, script.Selects, "one resolution read");
        Assert.AreEqual(4, factory.Creates, "the read used a fresh context");
        Assert.ContainsSingle(await pg.RecordsAsync(TestContext!.CancellationToken));
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task ADifferentEventUnderAStoredKey_IsFailedAsConflict_AndTheStoredRecordIsUnchanged()
    {
        await using PostgresScope pg = await ScopeAsync();
        SaveFailures failures = new();
        EfAuditWriter<AuditTestContext> writer = NewWriter(pg.NewFactory(b => b.AddInterceptors(failures)));
        Web3AuditEvent entry = pg.Event(1);
        Web3AuditEvent other = (EventSpec.Decision() with { Scope = pg.Scope, EventId = entry.EventId, FindingCodes = ["X"] }).Build();
        await writer.WriteAsync(entry, CancellationToken.None);

        AuditReceipt receipt = await writer.WriteAsync(other, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Conflict), (receipt.Status, receipt.Reason));
        Assert.AreEqual(KeyViolation, Assert.ContainsSingle(failures.Seen));
        Assert.AreEqual(ReferenceEncoder.Encode(entry), Assert.ContainsSingle(await pg.RecordsAsync(TestContext!.CancellationToken)).Value);
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task EventIdsThatDifferOnlyInCase_AreTwoEvents()
    {
        await using PostgresScope pg = await ScopeAsync();
        EfAuditWriter<AuditTestContext> writer = NewWriter(pg.NewFactory());

        AuditReceipt lower = await writer.WriteAsync(TestEvents.Decision("evt-case", pg.Scope), CancellationToken.None);
        AuditReceipt upper = await writer.WriteAsync(TestEvents.Decision("evt-CASE", pg.Scope), CancellationToken.None);

        Assert.AreEqual((AuditReceiptReason.Retained, AuditReceiptReason.Retained), (lower.Reason, upper.Reason));
        Assert.HasCount(2, await pg.RecordsAsync(TestContext!.CancellationToken));
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task TheLargestEvent_WithFourByteLetters_IsStoredExactly_AndItsRetryIsADuplicateNotAConflict()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        await using PostgresScope pg = await ScopeAsync();
        EfAuditWriter<AuditTestContext> writer = NewWriter(pg.NewFactory());
        Web3AuditEvent entry = (MaximalEvents.Spec() with { Scope = pg.Scope }).Build();

        AuditReceipt first = await writer.WriteAsync(entry, CancellationToken.None);
        AuditReceipt retry = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), (first.Status, first.Reason));
        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry), (retry.Status, retry.Reason));
        KeyValuePair<string, string> stored = Assert.ContainsSingle(await pg.RecordsAsync(TestContext!.CancellationToken));
        Assert.AreEqual(entry.EventId, stored.Key);
        Assert.AreEqual(ReferenceEncoder.Encode(entry), stored.Value);
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task ARowThatLandedWithALostAcknowledgement_IsAcceptedAsADuplicateRetry_AfterOneRead()
    {
        await using PostgresScope pg = await ScopeAsync();
        CommandScript script = new()
        {
            // The INSERT has run with no explicit transaction, so its row is committed by now.
            OnExecuted = (text, _) => text.StartsWith("INSERT", StringComparison.Ordinal) ? throw new TimeoutException("the connection dropped after the commit") : Task.CompletedTask,
        };
        EfAuditWriter<AuditTestContext> writer = NewWriter(pg.NewFactory(b => b.AddInterceptors(script)));

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry), (receipt.Status, receipt.Reason));
        Assert.AreEqual(1, script.Selects);
        Assert.ContainsSingle(await pg.RecordsAsync(TestContext!.CancellationToken));
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task WithoutTheAuditTable_AWriteIsUnknown()
    {
        PostgresServer server = await PostgresFixture.Durable.ServerAsync(TestContext!.CancellationToken);

        // The server's own database has no audit table.
        string connection = server.ConnectionString(configure: b => b.Pooling = false);
        SaveFailures failures = new();
        EfAuditWriter<AuditTestContext> writer = NewWriter(PostgresScope.NewFactory(connection, b => b.AddInterceptors(failures)));

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), (receipt.Status, receipt.Reason));
        Assert.AreEqual(PostgresErrorCodes.UndefinedTable, Assert.ContainsSingle(failures.Seen).SqlState, "the save reached the server and found no table");
    }

    public TestContext? TestContext { get; set; }
}
