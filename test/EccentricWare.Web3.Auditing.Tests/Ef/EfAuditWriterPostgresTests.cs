using System.Globalization;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// The table and the receipt rules of <see cref="EfAuditWriter{TContext}"/> on PostgreSQL, on the durable fixture. The writer cannot
/// verify this provider's durability, so a successful save is ACCEPTED unless the host asserts it.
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

    private static readonly (string, string?) KeyViolation = (PostgresErrorCodes.UniqueViolation, "pk_web3_audit_events");

    private static EfAuditWriter<AuditTestContext> NewWriter(TestContextFactory factory, EfAuditWriterOptions? options = null) => EfAuditWriterReceiptTests.NewWriter(factory, options);

    private Task<PostgresScope> ScopeAsync() => PostgresFixture.Durable.ScopeAsync(GetType(), TestContext!.CancellationToken);

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task TheModel_CreatesTheTableWithItsColumnsKeyAndIndex_InAUtf8Database()
    {
        await using PostgresScope pg = await ScopeAsync();
        CancellationToken ct = TestContext!.CancellationToken;

        List<string> columns = await pg.QueryAsync(
            "SELECT column_name, data_type, character_maximum_length, is_nullable FROM information_schema.columns WHERE table_name = 'web3_audit_events'",
            ct);
        List<string> keyAndIndexes = await pg.QueryAsync("SELECT indexdef FROM pg_indexes WHERE tablename = 'web3_audit_events' ORDER BY indexname", ct);

        CollectionAssert.AreEquivalent(
            EfModelTests.ExpectedColumns.Select(c => string.Join(
                " | ",
                c.Name,
                c.ClrType == typeof(int) ? "integer" : c.ClrType == typeof(long) ? "bigint" : c.ClrType == typeof(bool) ? "boolean"
                    : c.Fixed ? "character" : c.MaxLength is null ? "text" : "character varying",
                c.MaxLength?.ToString(CultureInfo.InvariantCulture) ?? "NULL",
                c.Nullable ? "YES" : "NO")).ToList(),
            columns);
        CollectionAssert.AreEqual(
            new[]
            {
                "CREATE INDEX ix_web3_audit_events_scope_operation_item ON public.web3_audit_events USING btree (scope, operation_id, item_ordinal)",
                "CREATE UNIQUE INDEX pk_web3_audit_events ON public.web3_audit_events USING btree (scope, event_id)",
            },
            keyAndIndexes);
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

        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason), "the server is durable, and the writer cannot know it");
        Assert.IsFalse(receipt.IsCommittedFor(writer.WriterId, entry));
        Assert.IsTrue(receipt.IsBoundTo(writer.WriterId, entry));
        Assert.AreEqual((1, 0, 0), (script.Inserts, script.Selects, transactions.Started));
        Assert.AreEqual(1, factory.Creates);
        Assert.AreEqual(ReferenceEncoder.Encode(entry), Assert.ContainsSingle(await pg.RecordsAsync(TestContext!.CancellationToken)).Value);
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
