using System.Data.Common;
using System.Globalization;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// What happens to a PostgreSQL save that does not end normally, on the durable fixture: cancelled, timed out or its backend terminated
/// while the statement is in the server, and a connection that cannot be opened. A lock held by another connection keeps the statement
/// in the server, so no test depends on what happens to finish first. The tests of a save that does not end normally use a pool of one
/// connection and write again through the same writer, so a connection that was not returned, or was returned broken, fails them.
/// </summary>
[TestClass]
[TestCategory(PostgresFixture.Category)]
public sealed class EfAuditWriterPostgresFailureTests
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(60);

    private Task<PostgresScope> ScopeAsync() => PostgresFixture.Durable.ScopeAsync(GetType(), TestContext!.CancellationToken, maxPoolSize: 1);

    private static async Task AssertTheWriterStillWorks(EfAuditWriter<AuditTestContext> writer, PostgresScope pg)
    {
        // Bounded, so that an admission slot, a running slot or a connection that was never returned fails here and does not hang.
        AuditReceipt next = await writer.WriteAsync(pg.Event(99), CancellationToken.None).AsTask().WaitAsync(Long);
        Assert.AreEqual(AuditReceiptReason.Retained, next.Reason, "the pool's one connection is usable");
        Assert.AreEqual(0, writer.InFlightWrites);
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow(false, false, AuditReceiptStatus.Unknown, AuditReceiptReason.None)]
    [DataRow(false, true, AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry)]
    [DataRow(true, false, AuditReceiptStatus.Unknown, AuditReceiptReason.None)]
    [DataRow(true, true, AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry)]
    public async Task ACancellationWhileTheInsertIsInTheServer_IsResolvedByARead_AndIsNeverFailed(bool strict, bool alreadyStored, AuditReceiptStatus status, AuditReceiptReason reason)
    {
        CancellationToken ct = TestContext!.CancellationToken;
        await using PostgresScope pg = await ScopeAsync();
        CommandScript script = new();
        EfAuditWriter<AuditTestContext> writer = new(pg.NewFactory(b => b.AddInterceptors(script)), new EfAuditWriterOptions { CommandTimeout = Long, StrictDurabilityCheck = strict });
        if (alreadyStored)
        {
            await writer.WriteAsync(pg.Event(1), CancellationToken.None);
        }

        AuditReceipt receipt;
        await using (await pg.LockTableAsync("EXCLUSIVE", ct))
        {
            using CancellationTokenSource cancel = new();
            Task<AuditReceipt> write = writer.WriteAsync(pg.Event(1), cancel.Token).AsTask();
            await pg.WaitForABlockedBackendAsync(write, ct);
            await cancel.CancelAsync();

            // The lock is still held: the server cancelled the statement, and the read ran without the caller's cancelled token.
            receipt = await write.WaitAsync(Long, ct);
        }

        Assert.AreEqual((status, reason), (receipt.Status, receipt.Reason));
        Assert.AreEqual(1, script.Selects, "one resolution read");
        Assert.HasCount(alreadyStored ? 1 : 0, await pg.RecordsAsync(ct));
        await AssertTheWriterStillWorks(writer, pg);
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow(false, false, true, AuditReceiptStatus.Unknown, AuditReceiptReason.None)]
    [DataRow(false, true, false, AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry)]
    [DataRow(true, false, false, AuditReceiptStatus.Unknown, AuditReceiptReason.None)]
    [DataRow(true, true, false, AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry)]
    public async Task ABackendTerminatedDuringTheSave_GivesUnknownOrTheResolvedResult_NeverAFalseCommitted(bool strict, bool alreadyStored, bool assertDurableCommit, AuditReceiptStatus status, AuditReceiptReason reason)
    {
        CancellationToken ct = TestContext!.CancellationToken;
        await using PostgresScope pg = await ScopeAsync();
        CommandScript script = new();

        // With durability asserted, a save wrongly taken as successful would be COMMITTED, not merely ACCEPTED.
        EfAuditWriter<AuditTestContext> writer = new(pg.NewFactory(b => b.AddInterceptors(script)), new EfAuditWriterOptions { AssertDurableCommit = assertDurableCommit, CommandTimeout = Long, StrictDurabilityCheck = strict });
        if (alreadyStored)
        {
            await writer.WriteAsync(pg.Event(1), CancellationToken.None);
        }

        AuditReceipt receipt;
        await using (await pg.LockTableAsync("EXCLUSIVE", ct))
        {
            Task<AuditReceipt> write = writer.WriteAsync(pg.Event(1), CancellationToken.None).AsTask();
            await pg.TerminateBackendAsync(await pg.WaitForABlockedBackendAsync(write, ct), ct);
            receipt = await write.WaitAsync(Long, ct);
        }

        Assert.AreEqual((status, reason), (receipt.Status, receipt.Reason));
        Assert.AreEqual(1, script.Selects, "one resolution read, on a new connection");
        Assert.HasCount(alreadyStored ? 1 : 0, await pg.RecordsAsync(ct));
        await AssertTheWriterStillWorks(writer, pg);
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow("EXCLUSIVE")]
    [DataRow("ACCESS EXCLUSIVE")]
    public async Task ASaveThatOutlivesTheCommandTimeout_IsUnknown_EvenWhenTheReadCannotFinishEither(string lockMode)
    {
        // EXCLUSIVE lets the resolution read through, and it finds no row. ACCESS EXCLUSIVE holds the read too, until its own timeout.
        CancellationToken ct = TestContext!.CancellationToken;
        await using PostgresScope pg = await ScopeAsync();
        CommandScript script = new();
        EfAuditWriter<AuditTestContext> writer = new(pg.NewFactory(b => b.AddInterceptors(script)), new EfAuditWriterOptions { CommandTimeout = TimeSpan.FromSeconds(1), ResolutionTimeout = TimeSpan.FromSeconds(2) });
        AuditReceipt receipt;
        await using (await pg.LockTableAsync(lockMode, ct))
        {
            receipt = await writer.WriteAsync(pg.Event(1), CancellationToken.None).AsTask().WaitAsync(Long, ct);
        }

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), (receipt.Status, receipt.Reason));
        Assert.AreEqual((1, 2), (script.InsertTimeoutSeconds, script.SelectTimeoutSeconds), "the writer's timeouts reached the provider's commands");
        Assert.IsEmpty(await pg.RecordsAsync(ct));
        await AssertTheWriterStillWorks(writer, pg);
    }

    // A pooled context is reset and reused, not thrown away: the connection the writer opened must still go back to the pool.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow(false, AuditReceiptStatus.Accepted)]
    [DataRow(true, AuditReceiptStatus.Committed)]
    public async Task WithAPooledContextFactory_EachWriteReturnsItsConnection(bool strict, AuditReceiptStatus stored)
    {
        CancellationToken ct = TestContext!.CancellationToken;
        await using PostgresScope pg = await ScopeAsync();
        PooledDbContextFactory<AuditTestContext> factory = new(new DbContextOptionsBuilder<AuditTestContext>().UseNpgsql(pg.ConnectionString).Options);
        EfAuditWriter<AuditTestContext> writer = new(factory, new EfAuditWriterOptions { StrictDurabilityCheck = strict });

        AuditReceipt first = await writer.WriteAsync(pg.Event(1), CancellationToken.None).AsTask().WaitAsync(Long, ct);
        AuditReceipt retry = await writer.WriteAsync(pg.Event(1), CancellationToken.None).AsTask().WaitAsync(Long, ct);
        AuditReceipt next = await writer.WriteAsync(pg.Event(2), CancellationToken.None).AsTask().WaitAsync(Long, ct);

        Assert.AreEqual(
            (AuditReceiptReason.Retained, AuditReceiptReason.DuplicateRetry, AuditReceiptReason.Retained),
            (first.Reason, retry.Reason, next.Reason));
        Assert.IsTrue(new[] { first, retry, next }.All(r => r.Status == stored), "a reused context behaves like a new one");
        Assert.HasCount(2, await pg.RecordsAsync(ct));
    }

    // Npgsql's retrying strategy, as a host turns it on. The connection opens through it, and the save still retries: on a new
    // connection, when the one the writer opened turns out to be dead.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WithARetryingExecutionStrategy_AFailedOpeningIsRetried_AndSoIsASaveOnADeadConnection(bool strict)
    {
        CancellationToken ct = TestContext!.CancellationToken;
        await using PostgresScope pg = await ScopeAsync();
        FailFirstOpening opening = new();
        TestContextFactory factory = new(b => b.UseNpgsql(pg.ConnectionString, npgsql => npgsql.EnableRetryOnFailure()).AddInterceptors(opening));
        EfAuditWriter<AuditTestContext> writer = new(factory, new EfAuditWriterOptions { StrictDurabilityCheck = strict });

        AuditReceipt first = await writer.WriteAsync(pg.Event(1), CancellationToken.None);
        Assert.AreEqual((AuditReceiptReason.Retained, 2), (first.Reason, opening.Attempts), "one failed opening, then one that succeeded");
        string pid = Assert.ContainsSingle(await pg.QueryAsync($"SELECT pid FROM pg_stat_activity WHERE application_name = '{pg.Scope}'", ct));
        await pg.TerminateBackendAsync(int.Parse(pid, CultureInfo.InvariantCulture), ct);
        AuditReceipt second = await writer.WriteAsync(pg.Event(2), CancellationToken.None);

        Assert.AreEqual(AuditReceiptReason.Retained, second.Reason);
        Assert.AreEqual(2, factory.Creates, "no resolution read");
        Assert.HasCount(2, await pg.RecordsAsync(ct));
    }

    private sealed class FailFirstOpening : DbConnectionInterceptor
    {
        public int Attempts { get; private set; }

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            ++Attempts == 1 ? throw new TimeoutException("the first opening fails") : ValueTask.FromResult(result);
    }

    // As after a server restart: the pool still holds the connection, and only using it shows that it is gone. With the strict check
    // the settings read uses it first, so the write stops there with nothing inserted.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow(false, AuditReceiptStatus.Unknown, AuditReceiptReason.None, 3)]
    [DataRow(true, AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable, 2)]
    public async Task AnIdlePooledConnectionTheServerClosed_FailsTheNextWrite_AndTheOneAfterSucceeds(bool strict, AuditReceiptStatus status, AuditReceiptReason reason, int contexts)
    {
        CancellationToken ct = TestContext!.CancellationToken;
        await using PostgresScope pg = await ScopeAsync();
        TestContextFactory factory = pg.NewFactory();
        EfAuditWriter<AuditTestContext> writer = new(factory, new EfAuditWriterOptions { StrictDurabilityCheck = strict });
        await writer.WriteAsync(pg.Event(1), CancellationToken.None);
        string pid = Assert.ContainsSingle(await pg.QueryAsync($"SELECT pid FROM pg_stat_activity WHERE application_name = '{pg.Scope}'", ct));
        await pg.TerminateBackendAsync(int.Parse(pid, CultureInfo.InvariantCulture), ct);

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(2), CancellationToken.None);

        Assert.AreEqual((status, reason), (receipt.Status, receipt.Reason));
        Assert.AreEqual(contexts, factory.Creates, "a resolution read only when an INSERT was tried");
        Assert.ContainsSingle(await pg.RecordsAsync(ct));
        await AssertTheWriterStillWorks(writer, pg);
    }

    // The writer opens the connection before the save begins, so one that cannot be had stored nothing and needs no resolution read.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow("the pool has no free connection")]
    [DataRow("the server refuses the connection")]
    [DataRow("the database does not exist")]
    [DataRow("the caller cancels while waiting for a free connection")]
    public async Task AConnectionThatCannotBeOpened_IsFailedAndStoresNothing_AndTheSameEventSucceedsLater(string cause)
    {
        CancellationToken ct = TestContext!.CancellationToken;
        await using PostgresScope pg = await ScopeAsync();

        // Timeout is how long Npgsql waits for a connection. It is part of the pool's identity, so a holder uses the same string. Where
        // the caller cancels, it is far longer than the test waits, so only the caller's token can end the wait.
        bool cancelled = cause == "the caller cancels while waiting for a free connection";
        NpgsqlConnectionStringBuilder settings = new(pg.ConnectionString) { Timeout = cancelled ? 600 : 1 };
        if (cause == "the server refuses the connection")
        {
            settings.Port = 1;
        }
        else if (cause == "the database does not exist")
        {
            settings.Database = "no_such_database";
        }

        using CancellationTokenSource caller = new();
        TestContextFactory factory = PostgresScope.NewFactory(settings.ConnectionString);
        EfAuditWriter<AuditTestContext> writer = new(factory, new EfAuditWriterOptions { AssertDurableCommit = true, ResolutionTimeout = TimeSpan.FromSeconds(1) });
        Web3AuditEvent entry = pg.Event(1);
        AuditReceipt receipt;
        await using (NpgsqlConnection held = new(pg.ConnectionString))
        {
            if (cancelled || cause == "the pool has no free connection")
            {
                held.ConnectionString = settings.ConnectionString;
                await held.OpenAsync(ct);
            }

            if (cancelled)
            {
                // Long enough that the writer is usually waiting for the connection by then; an earlier cancellation gives the same receipt.
                caller.CancelAfter(TimeSpan.FromMilliseconds(500));
            }

            receipt = await writer.WriteAsync(entry, caller.Token).AsTask().WaitAsync(Long, ct);
        }

        AuditReceiptReason reason = cancelled ? AuditReceiptReason.Cancelled : AuditReceiptReason.StorageUnavailable;
        Assert.AreEqual((AuditReceiptStatus.Failed, reason), (receipt.Status, receipt.Reason), cause);
        Assert.AreEqual(1, factory.Creates, "nothing was sent, so there is nothing to read back");
        Assert.IsEmpty(await pg.RecordsAsync(ct));
        await using (NpgsqlConnection used = new(settings.ConnectionString))
        {
            NpgsqlConnection.ClearPool(used);
        }

        EfAuditWriter<AuditTestContext> later = new(pg.NewFactory(), new EfAuditWriterOptions());
        Assert.AreEqual(AuditReceiptReason.Retained, (await later.WriteAsync(entry, CancellationToken.None)).Reason);
        Assert.AreEqual(0, writer.InFlightWrites);
    }

    public TestContext? TestContext { get; set; }
}
