using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// When <see cref="EfAuditWriter{TContext}"/> returns COMMITTED on PostgreSQL with
/// <see cref="EfAuditWriterOptions.StrictDurabilityCheck"/>: it reads <c>synchronous_commit</c>, <c>fsync</c> and
/// <c>full_page_writes</c> in the transaction that saves, at every write. Servers and sessions that are and are not durable, a check
/// that cannot run, and what it cannot see. The option itself, and that nothing is read or added without it, are here too.
/// </summary>
[TestClass]
[TestCategory(PostgresFixture.Category)]
public sealed class EfAuditWriterPostgresDurabilityTests
{
    private const int NotVerified = 2101;

    private static readonly TimeSpan Long = TimeSpan.FromSeconds(60);

    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Token => TestContext.CancellationToken;

    private Task<PostgresScope> ScopeAsync(int maxPoolSize = 20) => PostgresFixture.Durable.ScopeAsync(GetType(), Token, maxPoolSize);

    // A database of this test's own, for one that changes the schema or the catalogue.
    private async Task<PostgresScope> OwnDatabaseAsync()
    {
        PostgresScope pg = await PostgresFixture.Durable.EmptyScopeAsync(Token);
        await AuditSqlScripts.ApplyToPostgresAsync(pg.ConnectionString, AuditSqlScripts.Read(AuditSqlScripts.PostgresPath), Token);
        return pg;
    }

    private static EfAuditWriterOptions Strict() => new() { StrictDurabilityCheck = true };

    private static string With(string connectionString, string options) => new NpgsqlConnectionStringBuilder(connectionString) { Options = options }.ConnectionString;

    private static (AuditReceiptStatus, AuditReceiptReason) Of(AuditReceipt receipt) => (receipt.Status, receipt.Reason);

    // The provider's own default would end a wait after 30 seconds. Without it, only the writer's timeouts can.
    private static TestContextFactory WithoutAProviderTimeout(PostgresScope pg, params IInterceptor[] interceptors) =>
        PostgresScope.NewFactory(new NpgsqlConnectionStringBuilder(pg.ConnectionString) { CommandTimeout = 0 }.ConnectionString, b => b.AddInterceptors(interceptors));

    // ---- the option ----

    // Off, the receipt rests on the host's assertion alone, whatever the server does. On, it rests on the server's settings alone.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow(false, false, "on", AuditReceiptStatus.Accepted)]
    [DataRow(false, true, "on", AuditReceiptStatus.Committed)]
    [DataRow(false, false, "off", AuditReceiptStatus.Accepted)]
    [DataRow(false, true, "off", AuditReceiptStatus.Committed)]
    [DataRow(true, false, "on", AuditReceiptStatus.Committed)]
    [DataRow(true, true, "on", AuditReceiptStatus.Committed)]
    [DataRow(true, false, "off", AuditReceiptStatus.Accepted)]
    [DataRow(true, true, "off", AuditReceiptStatus.Accepted)]
    public async Task TheOptionChoosesBetweenTheServersSettingsAndTheHostsAssertion(bool strict, bool asserted, string synchronousCommit, AuditReceiptStatus expected)
    {
        await using PostgresScope pg = await ScopeAsync();
        TransactionSteps steps = new();
        TestContextFactory factory = PostgresScope.NewFactory(With(pg.ConnectionString, "-c synchronous_commit=" + synchronousCommit), b => b.AddInterceptors(steps));
        EfAuditWriter<AuditTestContext> writer = new(factory, new EfAuditWriterOptions { StrictDurabilityCheck = strict, AssertDurableCommit = asserted });
        Web3AuditEvent entry = pg.Event(1);

        AuditReceipt first = await writer.WriteAsync(entry, Token);
        Assert.AreEqual((strict ? 1 : 0, strict ? 1 : 0), (steps.Begun, steps.Commits), "a transaction only with the option");
        AuditReceipt retry = await writer.WriteAsync(entry, Token);

        Assert.AreEqual((expected, AuditReceiptReason.Retained), Of(first));
        Assert.AreEqual((expected, AuditReceiptReason.DuplicateRetry), Of(retry));
    }

    // Without the option the save is EF Core's alone. The role may not call current_setting, so a settings read would fail.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task ByDefault_AWriteIsOneInsert_WithNoTransactionAndNoSettingsRead()
    {
        await using PostgresScope pg = await OwnDatabaseAsync();
        string connectionString = await RoleAsync(pg, setting: null);
        await pg.QueryAsync("REVOKE EXECUTE ON FUNCTION pg_catalog.current_setting(text, boolean) FROM PUBLIC", Token);
        TransactionSteps steps = new();
        CommandScript script = new();
        TestContextFactory factory = PostgresScope.NewFactory(connectionString, b => b.AddInterceptors(steps, script));
        EfAuditWriter<AuditTestContext> writer = new(factory, new EfAuditWriterOptions());

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), Token);

        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), Of(receipt));
        Assert.AreEqual((0, 0, 0, 1, 0, 1), (steps.Begun, steps.Commits, steps.Savepoints, script.Inserts, script.Selects, factory.Creates));
        Assert.ContainsSingle(await pg.RecordsAsync(Token));
    }

    // ---- the claim ----

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow("on", true)]
    [DataRow("local", true)]
    [DataRow("remote_write", true)]
    [DataRow("remote_apply", true)]
    [DataRow("off", false)]
    public async Task EachValueOfSynchronousCommit_ButOff_IsCommitted_AndTheHostsAssertionCannotChangeThat(string value, bool durable)
    {
        await using PostgresScope pg = await ScopeAsync();
        string connectionString = With(pg.ConnectionString, "-c synchronous_commit=" + value);
        AuditReceiptStatus expected = durable ? AuditReceiptStatus.Committed : AuditReceiptStatus.Accepted;
        foreach (bool asserted in new[] { false, true })
        {
            CapturingLogger log = new();
            EfAuditWriter<AuditTestContext> writer = new(PostgresScope.NewFactory(connectionString), new EfAuditWriterOptions { StrictDurabilityCheck = true, AssertDurableCommit = asserted, Logger = log });
            Web3AuditEvent entry = pg.Event(asserted ? 2 : 1);

            AuditReceipt first = await writer.WriteAsync(entry, Token);
            AuditReceipt retry = await writer.WriteAsync(entry, Token);

            Assert.AreEqual((expected, AuditReceiptReason.Retained), Of(first));
            Assert.AreEqual((expected, AuditReceiptReason.DuplicateRetry), Of(retry));
            Assert.AreEqual(durable, first.IsCommittedFor(writer.WriterId, entry));
            Assert.AreEqual(durable ? 0 : 1, log.Entries.Count(e => e.Id.Id == NotVerified), "the warning is for ACCEPTED and nothing else, at once and then once a minute");
            Assert.HasCount(durable ? 0 : 1, log.Entries);
            Assert.IsTrue(log.Entries.All(e => (string?)e["ProviderName"] == "Npgsql.EntityFrameworkCore.PostgreSQL"), "the warning names the provider");
        }
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task OnAServerThatIsNotDurable_AWriteAndItsRetryAreAccepted()
    {
        await using PostgresScope pg = await PostgresFixture.Fast.ScopeAsync(GetType(), Token);
        CapturingLogger log = new();
        EfAuditWriter<AuditTestContext> writer = new(pg.NewFactory(), new EfAuditWriterOptions { StrictDurabilityCheck = true, AssertDurableCommit = true, Logger = log });
        Web3AuditEvent entry = pg.Event(1);

        AuditReceipt first = await writer.WriteAsync(entry, Token);
        AuditReceipt retry = await writer.WriteAsync(entry, Token);

        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), Of(first));
        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry), Of(retry));
        Assert.ContainsSingle(await pg.RecordsAsync(Token));
        Assert.AreEqual(NotVerified, Assert.ContainsSingle(log.Entries).Id.Id);

        // The fixture switches all three off. With synchronous_commit on for the session, the other two still refuse the claim.
        EfAuditWriter<AuditTestContext> session = new(PostgresScope.NewFactory(With(pg.ConnectionString, "-c synchronous_commit=on")), Strict());
        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), Of(await session.WriteAsync(pg.Event(2), Token)));
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task ASettingOfTheRole_IsSeen()
    {
        await using PostgresScope pg = await OwnDatabaseAsync();
        string connectionString = await RoleAsync(pg, "SET synchronous_commit = off");

        EfAuditWriter<AuditTestContext> writer = new(PostgresScope.NewFactory(connectionString), Strict());

        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), Of(await writer.WriteAsync(pg.Event(1), Token)));
    }

    // fsync and full_page_writes belong to the whole server and can be reloaded at any time, so this test has a server of its own,
    // one writer and one pooled connection: a setting kept from an earlier write would show.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task ASettingReloadedBetweenTwoWrites_ChangesTheNextReceipt_BecauseNothingIsKept()
    {
        _ = await PostgresFixture.Durable.ServerAsync(Token); // inconclusive, or a failure, without Docker
        await using PostgresServer server = await PostgresServer.StartAsync(durable: true, cpuLimit: null, cpuSet: null, Token, settableByReload: true);
        await server.ExecuteAsync("postgres", "CREATE DATABASE reload", Token);
        await AuditSqlScripts.ApplyToPostgresAsync(server.ConnectionString("reload"), AuditSqlScripts.Read(AuditSqlScripts.PostgresPath), Token);
        string connectionString = server.ConnectionString("reload", b => b.MaxPoolSize = 1);
        CountingPids pids = new();
        EfAuditWriter<AuditTestContext> writer = new(PostgresScope.NewFactory(connectionString, b => b.AddInterceptors(pids)), Strict());
        int number = 0;

        async Task<AuditReceiptStatus> WriteAsync() => (await writer.WriteAsync(TestEvents.Numbered(++number), Token)).Status;

        async Task SetAsync(string name, string value)
        {
            await server.ExecuteAsync("postgres", $"ALTER SYSTEM SET {name} = {value}", Token);
            await server.ExecuteAsync("postgres", "SELECT pg_reload_conf()", Token);
            Stopwatch clock = Stopwatch.StartNew();
            while ((await server.QueryAsync("postgres", "SHOW " + name, Token))[0] != value)
            {
                Assert.IsLessThan(TimeSpan.FromSeconds(30), clock.Elapsed, "the server never reloaded");
                await Task.Delay(20, Token);
            }
        }

        try
        {
            Assert.AreEqual(AuditReceiptStatus.Committed, await WriteAsync());
            foreach (string setting in new[] { "fsync", "full_page_writes", "synchronous_commit" })
            {
                await SetAsync(setting, "off");
                Assert.AreEqual(AuditReceiptStatus.Accepted, await WriteAsync(), setting + " is off");
                await SetAsync(setting, "on");
                Assert.AreEqual(AuditReceiptStatus.Committed, await WriteAsync(), setting + " is on again");
            }

            Assert.HasCount(1, pids.Seen.Distinct().ToList(), "every write used the one connection");
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
        }
    }

    private sealed class CountingPids : DbTransactionInterceptor
    {
        public List<int> Seen { get; } = [];

        public override ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            Seen.Add(((NpgsqlConnection)connection).ProcessID);
            return ValueTask.FromResult(result);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow("on", "on", "on", true)]
    [DataRow("local", "on", "on", true)]
    [DataRow("remote_write", "on", "on", true)]
    [DataRow("remote_apply", "on", "on", true)]
    [DataRow("off", "on", "on", false)]
    [DataRow("on", "off", "on", false)]
    [DataRow("on", "on", "off", false)]
    [DataRow("ON", "on", "on", false)]
    [DataRow("on", "ON", "on", false)]
    [DataRow("on", "on", "true", false)]
    [DataRow("remote_flush", "on", "on", false)]
    [DataRow("", "on", "on", false)]
    [DataRow(null, "on", "on", false)]
    [DataRow("on", null, "on", false)]
    [DataRow("on", "on", null, false)]
    public void OnlyTheListedValues_AreDurable(string? synchronousCommit, string? fsync, string? fullPageWrites, bool durable)
    {
        Assert.AreEqual(durable, PostgresSave.IsDurable(synchronousCommit, fsync, fullPageWrites));

        // A NULL arrives from ADO.NET as DBNull.
        Assert.AreEqual(durable, PostgresSave.IsDurable((object?)synchronousCommit ?? DBNull.Value, (object?)fsync ?? DBNull.Value, (object?)fullPageWrites ?? DBNull.Value));
    }

    // ---- a check that answers something else, or does not answer ----

    // The built-in function the writer asks is replaced, in this test's own database, by one that the test controls.
    private async Task ReplaceTheSettingsFunctionAsync(PostgresScope pg, string name, string answer)
    {
        await pg.QueryAsync(
            "CREATE OR REPLACE FUNCTION pg_catalog.current_setting(setting text, missing_ok boolean) RETURNS text LANGUAGE sql VOLATILE AS " +
            $"$$ SELECT CASE setting WHEN '{name}' THEN {answer} ELSE pg_catalog.built_in_setting(setting, missing_ok) END $$",
            Token);
    }

    private Task<List<string>> KeepTheBuiltInSettingsFunctionAsync(PostgresScope pg) =>
        pg.QueryAsync("ALTER FUNCTION pg_catalog.current_setting(text, boolean) RENAME TO built_in_setting", Token);

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task ANullOrUnrecognisedAnswer_IsAccepted()
    {
        await using PostgresScope pg = await OwnDatabaseAsync();
        await KeepTheBuiltInSettingsFunctionAsync(pg);
        EfAuditWriter<AuditTestContext> writer = new(pg.NewFactory(), Strict());
        int number = 0;
        foreach (string setting in new[] { "synchronous_commit", "fsync", "full_page_writes" })
        {
            foreach (string answer in new[] { "NULL::text", "'remote_flush'" })
            {
                await ReplaceTheSettingsFunctionAsync(pg, setting, answer);

                AuditReceipt receipt = await writer.WriteAsync(pg.Event(++number), Token);

                Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), Of(receipt), $"{setting} {answer}");
            }
        }

        // The same function answering as the server does, so the receipts above come from the answers.
        await ReplaceTheSettingsFunctionAsync(pg, "nothing", "NULL::text");
        Assert.AreEqual(AuditReceiptStatus.Committed, (await writer.WriteAsync(pg.Event(++number), Token)).Status);
        Assert.HasCount(number, await pg.RecordsAsync(Token));
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task ASettingsReadTheServerRefuses_IsFailed_AndNothingIsInserted()
    {
        await using PostgresScope pg = await OwnDatabaseAsync();
        string connectionString = await RoleAsync(pg, setting: null);
        await pg.QueryAsync("REVOKE EXECUTE ON FUNCTION pg_catalog.current_setting(text, boolean) FROM PUBLIC", Token);
        CommandScript script = new();
        CapturingLogger log = new();
        TestContextFactory factory = PostgresScope.NewFactory(connectionString, b => b.AddInterceptors(script));
        EfAuditWriter<AuditTestContext> writer = new(factory, new EfAuditWriterOptions { StrictDurabilityCheck = true, AssertDurableCommit = true, Logger = log });

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), Token);

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable), Of(receipt));
        Assert.AreEqual((0, 0, 1), (script.Inserts, script.Selects, factory.Creates), "no INSERT and no resolution read");
        Assert.IsEmpty(await pg.RecordsAsync(Token));
        CapturedEntry entry = Assert.ContainsSingle(log.Entries);
        Assert.AreEqual((2103, "PostgresException", "42501"), (entry.Id.Id, entry["ExceptionType"], entry["SqlState"]));
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow(false, AuditReceiptReason.StorageUnavailable)]
    [DataRow(true, AuditReceiptReason.Cancelled)]
    public async Task ASettingsReadThatDoesNotAnswer_EndsAtTheCommandTimeoutOrTheCallersToken_AndNothingIsInserted(bool cancel, AuditReceiptReason reason)
    {
        await using PostgresScope pg = await OwnDatabaseAsync();
        await KeepTheBuiltInSettingsFunctionAsync(pg);
        await ReplaceTheSettingsFunctionAsync(pg, "fsync", "(SELECT 'on' FROM pg_catalog.pg_sleep(600))");
        CommandScript script = new();
        using CancellationTokenSource caller = new();
        EfAuditWriter<AuditTestContext> writer = new(WithoutAProviderTimeout(pg, script), new EfAuditWriterOptions { StrictDurabilityCheck = true, CommandTimeout = cancel ? Long : TimeSpan.FromSeconds(1) });
        if (cancel)
        {
            caller.CancelAfter(TimeSpan.FromSeconds(1));
        }

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), caller.Token).AsTask().WaitAsync(Long, Token);

        Assert.AreEqual((AuditReceiptStatus.Failed, reason), Of(receipt));
        Assert.AreEqual(0, script.Inserts);
        Assert.IsEmpty(await pg.RecordsAsync(Token));
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task AFunctionOfTheSameNameOnTheSearchPath_DoesNotAnswerForTheServer()
    {
        await using PostgresScope pg = await OwnDatabaseAsync();
        await pg.QueryAsync("CREATE FUNCTION public.current_setting(setting text, missing_ok boolean) RETURNS text LANGUAGE sql AS $$ SELECT 'on'::text $$", Token);
        string connectionString = With(pg.ConnectionString, "-c search_path=public,pg_catalog -c synchronous_commit=off");
        EfAuditWriter<AuditTestContext> writer = new(PostgresScope.NewFactory(connectionString), Strict());

        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), Of(await writer.WriteAsync(pg.Event(1), Token)));
    }

    // ---- what the check sees of the transaction, and what it cannot ----

    private sealed class TransactionSteps : DbTransactionInterceptor
    {
        public Func<DbTransaction?, Task>? Starting { get; init; }

        public Func<DbTransaction?, Task>? Started { get; init; }

        public Func<DbTransaction?, Task>? Committing { get; init; }

        public Func<DbTransaction?, Task>? Committed { get; init; }

        public int Begun { get; private set; }

        public int Commits { get; private set; }

        public int Savepoints { get; private set; }

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
        {
            await (Starting?.Invoke(null) ?? Task.CompletedTask);
            return result;
        }

        public override async ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            Begun++;
            await (Started?.Invoke(result) ?? Task.CompletedTask);
            return result;
        }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            await (Committing?.Invoke(transaction) ?? Task.CompletedTask);
            return result;
        }

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            Commits++;
            await (Committed?.Invoke(transaction) ?? Task.CompletedTask);
        }

        public override ValueTask<InterceptionResult> CreatingSavepointAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Savepoints++;
            return ValueTask.FromResult(result);
        }
    }

    // Runs the action the first time only.
    private static Func<DbTransaction?, Task> Once(Func<DbTransaction?, Task> action)
    {
        int calls = 0;
        return transaction => ++calls == 1 ? action(transaction) : Task.CompletedTask;
    }

    private static Task Throw(Exception error) => Task.FromException(error);

    private static async Task SwitchSynchronousCommitOff(DbTransaction? transaction)
    {
        using DbCommand command = transaction!.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SET LOCAL synchronous_commit TO OFF";
        await command.ExecuteNonQueryAsync();
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task ASaveIsOneTransaction_OfOneSettingsReadAndOneInsert_WithNoSavepoint()
    {
        await using PostgresScope pg = await ScopeAsync();
        TransactionSteps steps = new();
        CommandScript script = new();
        TestContextFactory factory = pg.NewFactory(b => b.AddInterceptors(steps, script));
        EfAuditWriter<AuditTestContext> writer = new(factory, Strict());

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), Token);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), Of(receipt));
        Assert.AreEqual((1, 1, 0, 1, 0, 1), (steps.Begun, steps.Commits, steps.Savepoints, script.Inserts, script.Selects, factory.Creates));
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task SetLocalInTheTransactionBeforeTheCheck_IsSeen()
    {
        await using PostgresScope pg = await ScopeAsync();
        EfAuditWriter<AuditTestContext> writer = new(pg.NewFactory(b => b.AddInterceptors(new TransactionSteps { Started = SwitchSynchronousCommitOff })), Strict());

        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), Of(await writer.WriteAsync(pg.Event(1), Token)));
    }

    // The documented blind spot: the settings are read before the save, and a trigger of the host's can change one during it.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task SetLocalAfterTheCheck_IsNotSeen()
    {
        await using PostgresScope pg = await OwnDatabaseAsync();
        await pg.QueryAsync("CREATE FUNCTION weaken() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN SET LOCAL synchronous_commit TO OFF; RETURN NEW; END $$", Token);
        await pg.QueryAsync("CREATE TRIGGER weaken BEFORE INSERT ON web3_audit_events FOR EACH ROW EXECUTE FUNCTION weaken()", Token);
        string? atCommit = null;
        TransactionSteps steps = new()
        {
            Committing = async transaction =>
            {
                using DbCommand command = transaction!.Connection!.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "SHOW synchronous_commit";
                atCommit = (string?)await command.ExecuteScalarAsync();
            },
        };
        EfAuditWriter<AuditTestContext> writer = new(pg.NewFactory(b => b.AddInterceptors(steps)), Strict());

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), Token);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), Of(receipt));
        Assert.AreEqual("off", atCommit, "the transaction committed without waiting for the disk");
    }

    // PostgreSQL answers the COMMIT of a transaction in which a statement failed, or that has already ended, without an error. Code of
    // the host's that runs in the writer's transaction and keeps its own failure to itself must not turn that into a stored row.
    private sealed class RunsAfterTheSave(string statement) : SaveChangesInterceptor
    {
        public int Ran { get; private set; }

        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            Ran++;
            await RunQuietlyAsync(eventData.Context!.Database.GetDbConnection(), statement, cancellationToken);
            return result;
        }
    }

    private static async Task RunQuietlyAsync(DbConnection connection, string statement, CancellationToken cancellationToken)
    {
        try
        {
            using DbCommand command = connection.CreateCommand();
            command.CommandText = statement;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException)
        {
        }
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow("SELECT 1 / 0", DisplayName = "a statement that fails")]
    [DataRow("ROLLBACK", DisplayName = "a rollback")]
    public async Task HostCodeThatEndsOrAbortsTheTransactionAfterTheSave_IsNeverCommitted(string statement)
    {
        await using PostgresScope pg = await ScopeAsync(maxPoolSize: 1);
        RunsAfterTheSave host = new(statement);
        TestContextFactory factory = pg.NewFactory(b => b.AddInterceptors(host));
        EfAuditWriter<AuditTestContext> writer = new(factory, Strict());

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), Token).AsTask().WaitAsync(Long, Token);

        Assert.AreEqual(1, host.Ran);
        Assert.IsEmpty(await pg.RecordsAsync(Token), "the server rolled the row back");
        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), Of(receipt));
        Assert.AreEqual(2, factory.Creates, "one resolution read");
    }

    // The documented blind spot: a commit interceptor of the host's runs after the writer's last word to the server.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task ACommitInterceptorOfTheHosts_ThatAbortsTheTransactionQuietly_IsNotSeen()
    {
        await using PostgresScope pg = await ScopeAsync();
        TransactionSteps steps = new() { Committing = transaction => RunQuietlyAsync(transaction!.Connection!, "SELECT 1 / 0", CancellationToken.None) };
        EfAuditWriter<AuditTestContext> writer = new(pg.NewFactory(b => b.AddInterceptors(steps)), Strict());

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), Token);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), Of(receipt));
        Assert.IsEmpty(await pg.RecordsAsync(Token), "nothing was stored: the page says so");
    }

    // Code of the host's that runs beside the INSERT and undoes it without aborting the transaction it is in.
    private sealed class UndoesTheInsert(string? before, string after) : SaveChangesInterceptor
    {
        public int Ran { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (before is not null)
            {
                await RunAsync(eventData.Context!, before, cancellationToken);
            }

            return result;
        }

        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            Ran++;
            await RunAsync(eventData.Context!, after, cancellationToken);
            return result;
        }

        private static async Task RunAsync(DbContext context, string statement, CancellationToken cancellationToken)
        {
            using DbCommand command = context.Database.GetDbConnection().CreateCommand();
            command.CommandText = statement;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    // The documented blind spot: nothing has failed, so neither the savepoint nor the COMMIT has anything to refuse, and the writer
    // reads no row back. Without the option the INSERT has committed by itself, and only the delete can undo it.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow(true, null, "ROLLBACK; BEGIN", DisplayName = "the transaction ended and another begun")]
    [DataRow(true, "SAVEPOINT host", "ROLLBACK TO SAVEPOINT host", DisplayName = "a rollback to a savepoint of the host's")]
    [DataRow(true, null, "DELETE FROM web3_audit_events WHERE scope = '{0}'", DisplayName = "the row deleted before the COMMIT")]
    [DataRow(false, null, "DELETE FROM web3_audit_events WHERE scope = '{0}'", DisplayName = "the row deleted, without the option")]
    public async Task HostCodeThatUndoesTheInsertWithoutAbortingTheTransaction_IsNotSeen(bool strict, string? before, string after)
    {
        await using PostgresScope pg = await ScopeAsync();
        UndoesTheInsert host = new(before, string.Format(CultureInfo.InvariantCulture, after, pg.Scope));
        TestContextFactory factory = pg.NewFactory(b => b.AddInterceptors(host));
        EfAuditWriter<AuditTestContext> writer = new(factory, new EfAuditWriterOptions { StrictDurabilityCheck = strict, AssertDurableCommit = true });
        Web3AuditEvent entry = pg.Event(1);

        AuditReceipt receipt = await writer.WriteAsync(entry, Token);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), Of(receipt));
        Assert.IsTrue(receipt.IsCommittedFor(writer.WriterId, entry));
        Assert.AreEqual((1, 1), (host.Ran, factory.Creates), "the host's code ran and no read followed");
        Assert.IsEmpty(await pg.RecordsAsync(Token), "nothing was stored: the page says so");
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task AnInsertThatFailedAfterItRan_IsUnknown_BecauseItsTransactionWasNeverCommitted()
    {
        await using PostgresScope pg = await ScopeAsync();
        CommandScript script = new()
        {
            OnExecuted = (text, _) => text.StartsWith("INSERT", StringComparison.Ordinal) ? throw new TimeoutException("the connection dropped") : Task.CompletedTask,
        };
        EfAuditWriter<AuditTestContext> writer = new(pg.NewFactory(b => b.AddInterceptors(script)), Strict());

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), Token);

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), Of(receipt));
        Assert.AreEqual(1, script.Selects);
        Assert.IsEmpty(await pg.RecordsAsync(Token));
    }

    // ---- the COMMIT ----

    // A constraint trigger that is deferred runs inside the COMMIT.
    private async Task AtCommitAsync(PostgresScope pg, string statement)
    {
        await pg.QueryAsync($"CREATE FUNCTION at_commit() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN {statement}; RETURN NULL; END $$", Token);
        await pg.QueryAsync("CREATE CONSTRAINT TRIGGER at_commit_trigger AFTER INSERT ON web3_audit_events DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION at_commit()", Token);
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task ACommitTheServerRefuses_IsUnknown_AndTheConnectionAndPooledContextAreUsableAfterIt()
    {
        await using PostgresScope pg = await OwnDatabaseAsync();
        await AtCommitAsync(pg, $"IF NEW.event_id = '{pg.Event(1).EventId}' THEN RAISE EXCEPTION 'injected'; END IF");
        CommandScript script = new();
        string connectionString = new NpgsqlConnectionStringBuilder(pg.ConnectionString) { MaxPoolSize = 1 }.ConnectionString;
        // A pool of one context, so that the one looked at below is the one that wrote.
        PooledDbContextFactory<AuditTestContext> factory = new(new DbContextOptionsBuilder<AuditTestContext>().UseNpgsql(connectionString).AddInterceptors(script).Options, poolSize: 1);
        CapturingLogger log = new();
        EfAuditWriter<AuditTestContext> writer = new(factory, new EfAuditWriterOptions { StrictDurabilityCheck = true, Logger = log });

        AuditReceipt refused = await writer.WriteAsync(pg.Event(1), Token).AsTask().WaitAsync(Long, Token);
        AuditReceipt next = await writer.WriteAsync(pg.Event(2), Token).AsTask().WaitAsync(Long, Token);
        AuditReceipt retry = await writer.WriteAsync(pg.Event(2), Token).AsTask().WaitAsync(Long, Token);

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), Of(refused), "a COMMIT that failed is never FAILED");
        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), Of(next));
        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry), Of(retry));
        Assert.AreEqual(2, script.Selects, "one resolution read for the refused COMMIT and one for the duplicate");
        Assert.HasCount(1, await pg.RecordsAsync(Token));
        Assert.AreEqual(2100, Assert.ContainsSingle(log.Entries).Id.Id);
        await using AuditTestContext pooled = await factory.CreateDbContextAsync(Token);
        Assert.IsTrue(pooled.Database.AutoSavepointsEnabled, "a pooled context goes back with the host's own setting");
        Assert.IsNull(pooled.Database.CurrentTransaction);
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task ACommitWhoseAcknowledgementIsLost_IsResolvedByTheRead_AfterTheSavesConnectionIsReleased()
    {
        await using PostgresScope pg = await ScopeAsync(maxPoolSize: 1);
        TransactionSteps steps = new() { Committed = Once(_ => Throw(new TimeoutException("lost"))) };
        CommandScript script = new();
        EfAuditWriter<AuditTestContext> writer = new(pg.NewFactory(b => b.AddInterceptors(steps, script)), Strict());

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), Token).AsTask().WaitAsync(Long, Token);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry), Of(receipt));
        Assert.AreEqual((1, 1), (script.Inserts, script.Selects));
        Assert.ContainsSingle(await pg.RecordsAsync(Token));
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow(false, DisplayName = "the command timeout")]
    [DataRow(true, DisplayName = "the caller's token")]
    public async Task ACommitThatDoesNotEnd_IsEndedByTheCommandTimeoutOrTheCallersToken_AndIsUnknown(bool cancel)
    {
        await using PostgresScope pg = await OwnDatabaseAsync();
        await AtCommitAsync(pg, "PERFORM pg_catalog.pg_sleep(600)");
        using CancellationTokenSource caller = new();
        TransactionSteps steps = new()
        {
            Committing = _ =>
            {
                if (cancel)
                {
                    caller.CancelAfter(TimeSpan.FromSeconds(1));
                }

                return Task.CompletedTask;
            },
        };
        EfAuditWriter<AuditTestContext> writer = new(WithoutAProviderTimeout(pg, steps), new EfAuditWriterOptions { StrictDurabilityCheck = true, CommandTimeout = cancel ? Long : TimeSpan.FromSeconds(1) });

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), caller.Token).AsTask().WaitAsync(Long, Token);

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), Of(receipt));
        Assert.IsEmpty(await pg.RecordsAsync(Token));
    }

    // Without the strict check the writer sends one INSERT, which commits itself, so CommandTimeout covers the COMMIT. It does so also
    // for a host context that asks for a transaction always.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task ACommitThatDoesNotEnd_WithoutTheStrictCheck_IsEndedByTheCommandTimeout_AlsoWhenTheContextAlwaysWantsATransaction()
    {
        await using PostgresScope pg = await OwnDatabaseAsync();
        await AtCommitAsync(pg, "PERFORM pg_catalog.pg_sleep(600)");
        TestContextFactory factory = WithoutAProviderTimeout(pg);
        factory.OnCreated = context => context.Database.AutoTransactionBehavior = AutoTransactionBehavior.Always;
        EfAuditWriter<AuditTestContext> writer = new(factory, new EfAuditWriterOptions { CommandTimeout = TimeSpan.FromSeconds(1) });

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), Token).AsTask().WaitAsync(Long, Token);

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), Of(receipt));
        Assert.IsEmpty(await pg.RecordsAsync(Token));
    }

    // A host's interceptor that adds a row makes EF Core put the save in a transaction. Without the strict check nothing of the
    // writer's reaches its COMMIT, so the connection string's "Command Timeout" ends it: a documented limit and its remedy. With the
    // strict check the writer times the COMMIT itself.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ACommitOfASaveAHostsInterceptorAddsARowTo_IsEndedByTheCommandTimeout_OnlyWithTheStrictCheck(bool strict)
    {
        await using PostgresScope pg = await OwnDatabaseAsync();
        await pg.QueryAsync("CREATE TABLE business_rows (\"Id\" integer PRIMARY KEY, \"Name\" text NOT NULL)", Token);
        await AtCommitAsync(pg, "PERFORM pg_catalog.pg_sleep(600)");
        TransactionCounter transactions = new();
        TestContextFactory factory = strict
            ? WithoutAProviderTimeout(pg, transactions, new AddsABusinessRow())
            : PostgresScope.NewFactory(
                new NpgsqlConnectionStringBuilder(pg.ConnectionString) { CommandTimeout = 5 }.ConnectionString,
                b => b.AddInterceptors(transactions, new AddsABusinessRow()));
        EfAuditWriter<AuditTestContext> writer = new(factory, new EfAuditWriterOptions { StrictDurabilityCheck = strict, CommandTimeout = TimeSpan.FromSeconds(1) });
        Stopwatch clock = Stopwatch.StartNew();

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), Token).AsTask().WaitAsync(Long, Token);

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), Of(receipt));
        Assert.AreEqual(1, transactions.Started);
        if (!strict)
        {
            Assert.IsGreaterThanOrEqualTo(4_500, clock.ElapsedMilliseconds, "CommandTimeout, one second, did not end the COMMIT");
        }

        Assert.IsLessThan(20_000, clock.ElapsedMilliseconds, "the connection string's timeout, or with the strict check the writer's, ended the COMMIT, not the provider's default of 30 seconds");
        Assert.IsEmpty(await pg.RecordsAsync(Token));
    }

    // The timeout also feeds the settings read and the timer around the COMMIT, so the largest one the options accept is tried.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task TheLargestCommandTimeoutTheOptionsAccept_StillCommits()
    {
        await using PostgresScope pg = await ScopeAsync();
        EfAuditWriter<AuditTestContext> writer = new(pg.NewFactory(), new EfAuditWriterOptions { StrictDurabilityCheck = true, CommandTimeout = TimeSpan.FromMilliseconds(int.MaxValue) });

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), Of(await writer.WriteAsync(pg.Event(1), Token)));
    }

    // ---- cancellation around the steps ----

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow("before the settings read", AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled, 0)]
    [DataRow("before the COMMIT", AuditReceiptStatus.Unknown, AuditReceiptReason.None, 0)]
    [DataRow("after the COMMIT", AuditReceiptStatus.Committed, AuditReceiptReason.Retained, 1)]
    public async Task ACancellation_IsFailedOnlyBeforeAnythingWasSent(string moment, AuditReceiptStatus status, AuditReceiptReason reason, int rows)
    {
        await using PostgresScope pg = await ScopeAsync();
        using CancellationTokenSource caller = new();
        Func<DbTransaction?, Task> cancel = _ => caller.CancelAsync();
        TransactionSteps steps = moment switch
        {
            "before the settings read" => new() { Started = cancel },
            "before the COMMIT" => new() { Committing = cancel },
            _ => new() { Committed = cancel },
        };
        EfAuditWriter<AuditTestContext> writer = new(pg.NewFactory(b => b.AddInterceptors(steps)), Strict());

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), caller.Token);

        Assert.AreEqual((status, reason), Of(receipt), moment);
        Assert.HasCount(rows, await pg.RecordsAsync(Token));
    }

    // ---- the openings of the connection ----

    // A pool of one context, so that the one looked at afterwards is the one that wrote.
    private static PooledDbContextFactory<AuditTestContext> OnePooledContext(PostgresScope pg, bool retrying, params IInterceptor[] interceptors) => new(
        new DbContextOptionsBuilder<AuditTestContext>()
            .UseNpgsql(pg.ConnectionString, npgsql =>
            {
                if (retrying)
                {
                    npgsql.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(100), errorCodesToAdd: null);
                }
            })
            .AddInterceptors(interceptors)
            .Options,
        poolSize: 1);

    // EF Core counts openings, and a pooled context keeps its count when it is returned. One left over keeps the connection open after
    // every later query of that context.
    private async Task<ConnectionState> StateAfterTheNextQueryAsync(PooledDbContextFactory<AuditTestContext> factory)
    {
        await using AuditTestContext context = await factory.CreateDbContextAsync(Token);
        _ = await context.Set<Web3AuditRecord>().AsNoTracking().AnyAsync(Token);
        return context.Database.GetDbConnection().State;
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow("an interceptor throws before BEGIN", AuditReceiptReason.StorageUnavailable)]
    [DataRow("an interceptor throws after BEGIN", AuditReceiptReason.StorageUnavailable)]
    [DataRow("the caller cancels before BEGIN", AuditReceiptReason.Cancelled)]
    public async Task ATransactionThatCannotStart_LeavesNoOpeningCounted(string failure, AuditReceiptReason reason)
    {
        await using PostgresScope pg = await ScopeAsync();
        using CancellationTokenSource caller = new();
        Func<DbTransaction?, Task> refuse = _ => Throw(new InvalidOperationException("injected: no transaction"));
        TransactionSteps steps = failure switch
        {
            "an interceptor throws before BEGIN" => new() { Starting = refuse },
            "an interceptor throws after BEGIN" => new() { Started = refuse },
            _ => new() { Starting = _ => caller.CancelAsync() },
        };
        PooledDbContextFactory<AuditTestContext> factory = OnePooledContext(pg, retrying: false, steps);
        EfAuditWriter<AuditTestContext> writer = new(factory, Strict());

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), caller.Token);

        Assert.AreEqual((AuditReceiptStatus.Failed, reason), Of(receipt));
        Assert.IsEmpty(await pg.RecordsAsync(Token));
        Assert.AreEqual(ConnectionState.Closed, await StateAfterTheNextQueryAsync(factory), "an opening is still counted");
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task ATransactionThatCannotStart_LeavesAConnectionTheHostOpenedOpen()
    {
        await using PostgresScope pg = await ScopeAsync();
        await using NpgsqlConnection host = new(pg.ConnectionString);
        await host.OpenAsync(Token);
        TransactionSteps steps = new() { Starting = _ => Throw(new InvalidOperationException("injected: no transaction")) };
        TestContextFactory factory = new(b => b.UseNpgsql(host).AddInterceptors(steps));
        EfAuditWriter<AuditTestContext> writer = new(factory, Strict());

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), Token);

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable), Of(receipt));
        Assert.AreEqual(ConnectionState.Open, host.State);
    }

    // The connection is closed while the INSERT of the first attempt starts, and that failure is transient, so the block runs again
    // and finds no open connection.
    private static (TransactionSteps, CommandScript) LosingTheConnectionAtTheFirstInsert()
    {
        DbConnection? connection = null;
        int inserts = 0;
        TransactionSteps steps = new()
        {
            Started = transaction =>
            {
                connection = transaction!.Connection;
                return Task.CompletedTask;
            },
        };
        CommandScript script = new()
        {
            OnExecuting = async (text, _) =>
            {
                if (text.StartsWith("INSERT", StringComparison.Ordinal) && ++inserts == 1)
                {
                    await connection!.CloseAsync();
                    throw new TimeoutException("injected: the connection is lost");
                }
            },
        };
        return (steps, script);
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task ARetriedAttemptThatOpensTheConnectionAgain_LeavesNoOpeningCounted()
    {
        await using PostgresScope pg = await ScopeAsync();
        (TransactionSteps steps, CommandScript script) = LosingTheConnectionAtTheFirstInsert();
        PooledDbContextFactory<AuditTestContext> factory = OnePooledContext(pg, retrying: true, steps, script);
        EfAuditWriter<AuditTestContext> writer = new(factory, Strict());

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), Token);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), Of(receipt));
        Assert.AreEqual(2, steps.Begun, "two attempts");
        Assert.AreEqual(ConnectionState.Closed, await StateAfterTheNextQueryAsync(factory), "an opening is still counted");
    }

    // A factory that hands over a context it has opened through EF Core: that opening is the host's, and stays counted.
    private sealed class OpenedContexts(PooledDbContextFactory<AuditTestContext> pool) : IDbContextFactory<AuditTestContext>
    {
        public AuditTestContext CreateDbContext()
        {
            AuditTestContext context = pool.CreateDbContext();
            context.Database.OpenConnection();
            return context;
        }
    }

    private sealed class RefusesLaterOpenings : DbConnectionInterceptor
    {
        private int _openings;

        public int Openings => _openings;

        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result) => Count(result);

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Count(result));

        // Only the second is refused: the first is the host's, and the query that looks at the count afterwards opens again.
        private InterceptionResult Count(InterceptionResult result) =>
            ++_openings == 2 ? throw new InvalidOperationException("injected: no second opening") : result;
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task ARetriedAttemptThatCannotOpenTheConnection_GivesBackNothingOfTheHosts()
    {
        await using PostgresScope pg = await ScopeAsync();
        (TransactionSteps steps, CommandScript script) = LosingTheConnectionAtTheFirstInsert();
        RefusesLaterOpenings openings = new();
        PooledDbContextFactory<AuditTestContext> pool = OnePooledContext(pg, retrying: true, steps, script, openings);
        EfAuditWriter<AuditTestContext> writer = new(new OpenedContexts(pool), Strict());

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), Token);

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable), Of(receipt));
        Assert.AreEqual(2, openings.Openings, "the host's opening and the refused one");
        Assert.IsEmpty(await pg.RecordsAsync(Token));
        Assert.AreEqual(ConnectionState.Open, await StateAfterTheNextQueryAsync(pool), "the host's opening is still counted");
    }

    // ---- a transaction that fails while it is thrown away ----

    private sealed class DisposalFailed : Exception;

    // A logger of the host's that throws on EF Core's event for a disposed transaction makes the disposal fail.
    private static TestContextFactory FailingToDispose(PostgresScope pg, Action disposed, params IInterceptor[] interceptors) => pg.NewFactory(b => b
        .LogTo(
            (id, _) => id == RelationalEventId.TransactionDisposed,
            _ =>
            {
                disposed();
                throw new DisposalFailed();
            })
        .AddInterceptors(interceptors));

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task ADisposalThatFailsAfterTheCommit_DoesNotChangeTheReceipt()
    {
        await using PostgresScope pg = await ScopeAsync();
        int disposals = 0;
        TestContextFactory factory = FailingToDispose(pg, () => disposals++);
        EfAuditWriter<AuditTestContext> writer = new(factory, Strict());

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), Token);

        Assert.AreEqual(1, disposals, "the disposal did fail");
        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), Of(receipt));
        Assert.AreEqual(1, factory.Creates, "no resolution read");
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task ADisposalThatFailsAfterAFailedSave_DoesNotHideTheSavesFailure()
    {
        await using PostgresScope pg = await ScopeAsync();
        int disposals = 0;
        CommandScript script = new()
        {
            OnExecuting = (text, _) => text.StartsWith("INSERT", StringComparison.Ordinal) ? throw new FormatException("injected") : Task.CompletedTask,
        };
        CapturingLogger log = new();
        EfAuditWriter<AuditTestContext> writer = new(FailingToDispose(pg, () => disposals++, script), new EfAuditWriterOptions { StrictDurabilityCheck = true, Logger = log });

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), Token);

        Assert.AreEqual(1, disposals, "the disposal did fail");
        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), Of(receipt));
        Assert.AreNotEqual(nameof(DisposalFailed), Assert.ContainsSingle(log.Entries)["ExceptionType"]);
    }

    // ---- a save that reports no row written ----

    // Suppresses the save whose number, counted from one, the test picks, and every save when it picks none.
    private sealed class SuppressesTheSave(int? only = null) : SaveChangesInterceptor
    {
        private int _saves;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(only is null || ++_saves == only ? InterceptionResult<int>.SuppressWithResult(0) : result);
    }

    // With and without the option: the save says it wrote nothing, and the read finds nothing.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ASaveInterceptorOfTheHosts_ThatSuppressesTheSave_IsUnknown(bool strict)
    {
        await using PostgresScope pg = await ScopeAsync();
        EfAuditWriter<AuditTestContext> writer = new(pg.NewFactory(b => b.AddInterceptors(new SuppressesTheSave())), new EfAuditWriterOptions { StrictDurabilityCheck = strict });

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), Token);

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), Of(receipt));
        Assert.IsEmpty(await pg.RecordsAsync(Token));
    }

    // The strict check still commits its transaction, so a row that the context stored while reporting none is there to be read.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task WithTheStrictCheck_ARowStoredByASaveThatReportsNone_IsCommittedAndFound()
    {
        await using PostgresScope pg = await ScopeAsync();
        ReportsNoRowFactory factory = new(new DbContextOptionsBuilder<ReportsNoRowContext>().UseNpgsql(pg.ConnectionString).Options, stores: true);
        EfAuditWriter<ReportsNoRowContext> writer = new(factory, Strict());

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), Token);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry), Of(receipt));
        Assert.ContainsSingle(await pg.RecordsAsync(Token));
    }

    // The attempt that ends the block says what was written, and no earlier one does.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow(1, AuditReceiptStatus.Committed, AuditReceiptReason.Retained, 1)]
    [DataRow(2, AuditReceiptStatus.Unknown, AuditReceiptReason.None, 0)]
    public async Task WithARetryingStrategy_TheLastAttemptSaysWhetherARowWasWritten(int suppressed, AuditReceiptStatus status, AuditReceiptReason reason, int rows)
    {
        await using PostgresScope pg = await ScopeAsync();
        TransactionSteps steps = new() { Committing = Once(_ => Throw(new TimeoutException("injected"))) };
        EfAuditWriter<AuditTestContext> writer = new(Retrying(pg, new SuppressesTheSave(suppressed), steps), Strict());

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), Token);

        Assert.AreEqual((status, reason), Of(receipt));
        Assert.AreEqual(2, steps.Begun, "the strategy did run the block again");
        Assert.HasCount(rows, await pg.RecordsAsync(Token));
    }

    private sealed class SwallowsTheConcurrencyError : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult> ThrowingConcurrencyExceptionAsync(ConcurrencyExceptionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(InterceptionResult.Suppress());
    }

    // EF Core sees that PostgreSQL inserted no row and raises a concurrency error, so the write is resolved by the read. An
    // interceptor of the host's that suppresses the error leaves a save that reports the row written: the blind spot on the EF page.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow("a trigger", false, AuditReceiptStatus.Unknown, AuditReceiptReason.None)]
    [DataRow("a trigger", true, AuditReceiptStatus.Committed, AuditReceiptReason.Retained)]
    [DataRow("a rule", false, AuditReceiptStatus.Unknown, AuditReceiptReason.None)]
    [DataRow("a rule", true, AuditReceiptStatus.Committed, AuditReceiptReason.Retained)]
    public async Task ADroppedInsert_IsUnknown_UnlessAnInterceptorSuppressesTheConcurrencyError(string what, bool suppressed, AuditReceiptStatus status, AuditReceiptReason reason)
    {
        await using PostgresScope pg = await OwnDatabaseAsync();
        if (what == "a rule")
        {
            await pg.QueryAsync("CREATE RULE drop_row AS ON INSERT TO web3_audit_events DO INSTEAD NOTHING", Token);
        }
        else
        {
            await pg.QueryAsync("CREATE FUNCTION drop_row() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NULL; END $$", Token);
            await pg.QueryAsync("CREATE TRIGGER drop_row BEFORE INSERT ON web3_audit_events FOR EACH ROW EXECUTE FUNCTION drop_row()", Token);
        }

        IInterceptor[] host = suppressed ? [new SwallowsTheConcurrencyError()] : [];
        EfAuditWriter<AuditTestContext> writer = new(pg.NewFactory(b => b.AddInterceptors(host)), Strict());

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), Token);

        Assert.AreEqual((status, reason), Of(receipt));
        Assert.IsEmpty(await pg.RecordsAsync(Token));
    }

    // The provider reads its own reader type to see what an INSERT did, so a suppressed command is not taken for a stored row here.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ACommandInterceptorOfTheHosts_ThatSuppressesTheInsert_IsUnknown(bool strict)
    {
        await using PostgresScope pg = await ScopeAsync();
        EfAuditWriter<AuditTestContext> writer = new(pg.NewFactory(b => b.AddInterceptors(new SuppressesTheInsert())), new EfAuditWriterOptions { StrictDurabilityCheck = strict });

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), Token);

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), Of(receipt));
        Assert.IsEmpty(await pg.RecordsAsync(Token));
    }

    // ---- a host whose execution strategy retries ----

    private static TestContextFactory Retrying(PostgresScope pg, params IInterceptor[] interceptors) => new(b => b
        .UseNpgsql(pg.ConnectionString, npgsql => npgsql.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(100), errorCodesToAdd: null))
        .AddInterceptors(interceptors));

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task WithARetryingStrategy_AWriteAndItsRetryAreCommitted()
    {
        await using PostgresScope pg = await ScopeAsync();
        EfAuditWriter<AuditTestContext> writer = new(Retrying(pg), Strict());
        Web3AuditEvent entry = pg.Event(1);

        AuditReceipt first = await writer.WriteAsync(entry, Token);
        AuditReceipt retry = await writer.WriteAsync(entry, Token);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), Of(first));
        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry), Of(retry));
        Assert.ContainsSingle(await pg.RecordsAsync(Token));
    }

    // The attempt that failed stored nothing, so the block that runs again must send the INSERT again.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow("the INSERT")]
    [DataRow("the COMMIT, before it was sent")]
    public async Task ATransientFailureThatStoredNothing_IsRetried_AndTheRowIsReallyStored(string failing)
    {
        await using PostgresScope pg = await ScopeAsync();
        int inserts = 0;
        CommandScript script = new()
        {
            OnExecuting = (text, _) => text.StartsWith("INSERT", StringComparison.Ordinal) && ++inserts == 1 && failing == "the INSERT"
                ? throw new TimeoutException("injected")
                : Task.CompletedTask,
        };
        TransactionSteps steps = new() { Committing = failing == "the INSERT" ? null : Once(_ => Throw(new TimeoutException("injected"))) };
        TestContextFactory factory = Retrying(pg, script, steps);
        EfAuditWriter<AuditTestContext> writer = new(factory, Strict());
        Web3AuditEvent entry = pg.Event(1);

        AuditReceipt receipt = await writer.WriteAsync(entry, Token);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), Of(receipt));
        Assert.AreEqual((2, 2, 0, 1), (script.Inserts, steps.Begun, script.Selects, factory.Creates), "two attempts and no resolution read");
        Assert.AreEqual(ReferenceEncoder.Encode(entry), Assert.ContainsSingle(await pg.RecordsAsync(Token)).Value);
    }

    // The COMMIT succeeded and the error came after it. The retried INSERT meets the key, which no strategy retries, and the read
    // finds the row. The receipt rests on the settings of the attempt that committed, also when the later attempt's are better.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow(false, false, AuditReceiptStatus.Committed)]
    [DataRow(true, false, AuditReceiptStatus.Accepted)]
    [DataRow(false, true, AuditReceiptStatus.Accepted)]
    public async Task ACommitThatSucceededBeforeATransientError_IsADuplicateRetry_NeverOverclaimed(bool firstNotDurable, bool secondNotDurable, AuditReceiptStatus status)
    {
        await using PostgresScope pg = await ScopeAsync();
        int attempts = 0;
        CommandScript script = new();
        TransactionSteps steps = new()
        {
            Started = transaction => (++attempts == 1 ? firstNotDurable : secondNotDurable) ? SwitchSynchronousCommitOff(transaction) : Task.CompletedTask,
            Committed = Once(_ => Throw(new TimeoutException("the connection dropped after the commit"))),
        };
        EfAuditWriter<AuditTestContext> writer = new(Retrying(pg, script, steps), Strict());

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), Token);

        Assert.AreEqual((status, AuditReceiptReason.DuplicateRetry), Of(receipt));
        Assert.AreEqual((2, 2, 1), (attempts, script.Inserts, script.Selects));
        Assert.ContainsSingle(await pg.RecordsAsync(Token));
    }

    // What a later attempt fails at cannot un-send an earlier COMMIT: never FAILED once one was sent. An attempt that only reached
    // the INSERT sent none.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow("its COMMIT succeeded", AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry, 1)]
    [DataRow("its COMMIT was never sent", AuditReceiptStatus.Unknown, AuditReceiptReason.None, 0)]
    [DataRow("it failed at the INSERT", AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable, 0)]
    public async Task ARetryThatCannotStart_IsFailedOnlyIfNoCommitWasSent(string first, AuditReceiptStatus status, AuditReceiptReason reason, int rows)
    {
        await using PostgresScope pg = await ScopeAsync();
        int starts = 0;
        CommandScript script = new()
        {
            OnExecuting = (text, _) => text.StartsWith("INSERT", StringComparison.Ordinal) && first == "it failed at the INSERT"
                ? throw new TimeoutException("injected")
                : Task.CompletedTask,
        };
        Func<DbTransaction?, Task> transient = Once(_ => Throw(new TimeoutException("injected")));
        TransactionSteps steps = new()
        {
            Starting = _ => ++starts == 2 ? Throw(new InvalidOperationException("injected: no second attempt")) : Task.CompletedTask,
            Committing = first == "its COMMIT was never sent" ? transient : null,
            Committed = first == "its COMMIT succeeded" ? transient : null,
        };
        EfAuditWriter<AuditTestContext> writer = new(Retrying(pg, script, steps), Strict());

        AuditReceipt receipt = await writer.WriteAsync(pg.Event(1), Token);

        Assert.AreEqual((status, reason), Of(receipt), first);
        Assert.AreEqual(2, starts, "the strategy did run the block again");
        Assert.HasCount(rows, await pg.RecordsAsync(Token));
    }

    // ---- the outcome battery ----

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task TheBattery_CommitsEveryStoredOutcomeOnADurableSession_AndNoneOnOneThatIsNot()
    {
        await using PostgresScope durable = await OwnDatabaseAsync();
        await using PostgresScope weak = await OwnDatabaseAsync();
        EfAuditWriter<AuditTestContext> committing = new(durable.NewFactory(), new EfAuditWriterOptions { StrictDurabilityCheck = true, MaxEventBytes = OutcomeBattery.RecommendedMaxEventBytes });
        EfAuditWriter<AuditTestContext> accepting = new(
            PostgresScope.NewFactory(With(weak.ConnectionString, "-c synchronous_commit=off")),
            new EfAuditWriterOptions { StrictDurabilityCheck = true, MaxEventBytes = OutcomeBattery.RecommendedMaxEventBytes, AssertDurableCommit = true });

        IReadOnlyList<BatteryStep> steps = await OutcomeBattery.RunAsync(committing);
        await OutcomeBattery.AssertNeverCommittedAsync(accepting);

        Assert.IsFalse(steps.Any(s => s.Receipt.Status is AuditReceiptStatus.Accepted or AuditReceiptStatus.Unknown));
        Assert.AreEqual(6, steps.Count(s => s.Receipt.Status == AuditReceiptStatus.Committed), "as on a durable SQLite file");
    }

    // A role that is not a superuser, with only what a writer needs. Its password is random and appears in no message.
    private async Task<string> RoleAsync(PostgresScope pg, string? setting)
    {
        string role = "writer_" + Guid.NewGuid().ToString("N")[..16];
        string password = Guid.NewGuid().ToString("N");
        await pg.QueryAsync($"CREATE ROLE {role} LOGIN PASSWORD '{password}'", Token);
        await pg.QueryAsync($"GRANT SELECT, INSERT ON web3_audit_events TO {role}", Token);
        if (setting is not null)
        {
            await pg.QueryAsync($"ALTER ROLE {role} {setting}", Token);
        }

        return new NpgsqlConnectionStringBuilder(pg.ConnectionString) { Username = role, Password = password }.ConnectionString;
    }
}
