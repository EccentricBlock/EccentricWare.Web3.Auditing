using System.Data.Common;
using System.Globalization;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// What happens to a PostgreSQL save that does not end normally, on the durable fixture: cancelled, timed out or its backend terminated
/// while the statement is in the server, and a connection that cannot be opened. A lock held by another connection keeps the statement
/// in the server, so no test depends on what happens to finish first. Each test uses a pool of one connection and writes again
/// afterwards, so a connection that was not returned, or was returned broken, fails it.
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
    [DataRow(false, AuditReceiptStatus.Unknown, AuditReceiptReason.None)]
    [DataRow(true, AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry)]
    public async Task ACancellationWhileTheInsertIsInTheServer_IsResolvedByARead_AndIsNeverFailed(bool alreadyStored, AuditReceiptStatus status, AuditReceiptReason reason)
    {
        CancellationToken ct = TestContext!.CancellationToken;
        await using PostgresScope pg = await ScopeAsync();
        CommandScript script = new();
        EfAuditWriter<AuditTestContext> writer = new(pg.NewFactory(b => b.AddInterceptors(script)), new EfAuditWriterOptions { CommandTimeout = Long });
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
    [DataRow(false, true, AuditReceiptStatus.Unknown, AuditReceiptReason.None)]
    [DataRow(true, false, AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry)]
    public async Task ABackendTerminatedDuringTheSave_GivesUnknownOrTheResolvedResult_NeverAFalseCommitted(bool alreadyStored, bool assertDurableCommit, AuditReceiptStatus status, AuditReceiptReason reason)
    {
        CancellationToken ct = TestContext!.CancellationToken;
        await using PostgresScope pg = await ScopeAsync();
        CommandScript script = new();

        // With durability asserted, a save wrongly taken as successful would be COMMITTED, not merely ACCEPTED.
        EfAuditWriter<AuditTestContext> writer = new(pg.NewFactory(b => b.AddInterceptors(script)), new EfAuditWriterOptions { AssertDurableCommit = assertDurableCommit, CommandTimeout = Long });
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

    // As after a server restart: the pool still holds the connection, and only using it shows that it is gone.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task AnIdlePooledConnectionTheServerClosed_MakesTheNextWriteUnknown_AndTheOneAfterSucceeds()
    {
        CancellationToken ct = TestContext!.CancellationToken;
        await using PostgresScope pg = await ScopeAsync();
        EfAuditWriter<AuditTestContext> writer = new(pg.NewFactory(), new EfAuditWriterOptions());
        await writer.WriteAsync(pg.Event(1), CancellationToken.None);
        string pid = Assert.ContainsSingle(await pg.QueryAsync($"SELECT pid FROM pg_stat_activity WHERE application_name = '{pg.Scope}'", ct));
        await pg.TerminateBackendAsync(int.Parse(pid, CultureInfo.InvariantCulture), ct);

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(2), CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), (receipt.Status, receipt.Reason));
        Assert.ContainsSingle(await pg.RecordsAsync(ct));
        await AssertTheWriterStillWorks(writer, pg);
    }

    // For this provider the save itself opens the connection, so a connection that cannot be had is a failure after the save began: the
    // receipt is UNKNOWN, not FAILED, although nothing was sent. On SQLite the writer opens the connection before the save.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow("the pool has no free connection")]
    [DataRow("the server does not answer")]
    [DataRow("the database does not exist")]
    [DataRow("the caller cancels while the connection opens")]
    public async Task AConnectionThatCannotBeOpened_IsUnknownAndStoresNothing_AndTheSameEventSucceedsLater(string cause)
    {
        CancellationToken ct = TestContext!.CancellationToken;
        await using PostgresScope pg = await ScopeAsync();

        // Timeout is how long Npgsql waits for a connection. It is part of the pool's identity, so a holder uses the same string.
        NpgsqlConnectionStringBuilder settings = new(pg.ConnectionString) { Timeout = 1 };
        if (cause == "the server does not answer")
        {
            settings.Port = 1;
        }
        else if (cause == "the database does not exist")
        {
            settings.Database = "no_such_database";
        }

        using CancellationTokenSource caller = new();
        TestContextFactory factory = PostgresScope.NewFactory(settings.ConnectionString, b =>
        {
            if (cause == "the caller cancels while the connection opens")
            {
                b.AddInterceptors(new CancelOnOpening(caller));
            }
        });
        EfAuditWriter<AuditTestContext> writer = new(factory, new EfAuditWriterOptions { AssertDurableCommit = true, ResolutionTimeout = TimeSpan.FromSeconds(1) });
        Web3AuditEvent entry = pg.Event(1);
        AuditReceipt receipt;
        await using (NpgsqlConnection held = new(pg.ConnectionString))
        {
            if (cause == "the pool has no free connection")
            {
                held.ConnectionString = settings.ConnectionString;
                await held.OpenAsync(ct);
            }

            receipt = await writer.WriteAsync(entry, caller.Token);
        }

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), (receipt.Status, receipt.Reason), cause);
        Assert.AreEqual(2, factory.Creates, "the save and one resolution read");
        Assert.IsEmpty(await pg.RecordsAsync(ct));
        await using (NpgsqlConnection used = new(settings.ConnectionString))
        {
            NpgsqlConnection.ClearPool(used);
        }

        EfAuditWriter<AuditTestContext> later = new(pg.NewFactory(), new EfAuditWriterOptions());
        Assert.AreEqual(AuditReceiptReason.Retained, (await later.WriteAsync(entry, CancellationToken.None)).Reason);
        Assert.AreEqual(0, writer.InFlightWrites);
    }

    private sealed class CancelOnOpening(CancellationTokenSource caller) : DbConnectionInterceptor
    {
        public override async ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            await caller.CancelAsync();
            return result;
        }
    }

    public TestContext? TestContext { get; set; }
}
