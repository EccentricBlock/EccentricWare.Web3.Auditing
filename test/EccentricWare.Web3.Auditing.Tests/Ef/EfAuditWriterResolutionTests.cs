using System.Data;
using System.Data.Common;
using System.Diagnostics;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// What happens after the save began and something went wrong: the one portable resolution rule. A <see cref="CommandScript"/> or
/// <see cref="AfterCommit"/> interceptor injects the failure into a real SQLite save. The rule: one read on a fresh context, bounded
/// by its own timeout and never by the caller's token; the same stored record is a duplicate retry, a different one a conflict, and
/// an absent row or a failed read stays unknown, never failed.
/// </summary>
[TestClass]
public sealed class EfAuditWriterResolutionTests
{
    // The INSERT has run and its row is committed; the error that reaches the writer says nothing about that.
    private static Task LoseTheAcknowledgement(string text, CancellationToken token) =>
        text.StartsWith("INSERT", StringComparison.Ordinal) ? throw new TimeoutException("the connection dropped after the commit") : Task.CompletedTask;

    private static EfAuditWriter<AuditTestContext> NewWriter(TestContextFactory factory, EfAuditWriterOptions? options = null) => EfAuditWriterReceiptTests.NewWriter(factory, options);

    // A host's execution strategy that retries one failure of one kind, without delay.
    private sealed class RetryTransientFaults(ExecutionStrategyDependencies dependencies) : ExecutionStrategy(dependencies, maxRetryCount: 1, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TransientFault;
    }

    private sealed class TransientFault : Exception;

    // Counts the opening attempts and the connections open at once, and fails the first attempts when asked. The open connections are
    // asked for their state: disposing a context closes its connection without telling an interceptor.
    private sealed class ConnectionWatch : DbConnectionInterceptor
    {
        private readonly List<DbConnection> _connections = [];

        public int Attempts { get; private set; }

        public int MostOpenAtOnce { get; private set; }

        public int FailOpens { get; set; }

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            ++Attempts <= FailOpens ? throw new TransientFault() : ValueTask.FromResult(result);

        public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            _connections.Add(connection);
            MostOpenAtOnce = Math.Max(MostOpenAtOnce, _connections.Distinct().Count(c => c.State == ConnectionState.Open));
            return Task.CompletedTask;
        }
    }

    private static TestContextFactory WatchedFactory(SqliteFile file, ConnectionWatch watch, bool anotherProvider, CommandScript? script = null) =>
        new(builder => Watch(builder, file, watch, anotherProvider, script));

    private static void Watch(DbContextOptionsBuilder<AuditTestContext> builder, SqliteFile file, ConnectionWatch watch, bool anotherProvider, CommandScript? script = null)
    {
        builder.UseSqlite(file.ConnectionString, sqlite => sqlite.ExecutionStrategy(dependencies => new RetryTransientFaults(dependencies)));
        if (anotherProvider)
        {
            builder.ReplaceService<IDatabaseProvider, RenamedProvider>();
        }

        builder.AddInterceptors(watch);
        if (script is not null)
        {
            builder.AddInterceptors(script);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow(false, 1, AuditReceiptReason.Retained)]
    [DataRow(true, 1, AuditReceiptReason.Retained)]
    [DataRow(false, 2, AuditReceiptReason.StorageUnavailable)]
    [DataRow(true, 2, AuditReceiptReason.StorageUnavailable)]
    public async Task TheHostsExecutionStrategy_RetriesTheOpeningOfTheConnection(bool anotherProvider, int failures, AuditReceiptReason expected)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        ConnectionWatch watch = new() { FailOpens = failures };
        CommandScript script = new();
        TestContextFactory factory = WatchedFactory(file, watch, anotherProvider, script);
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory);

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        // One retry: it gets past one failure, and two leave nothing sent and nothing to read back.
        Assert.AreEqual(expected, receipt.Reason);
        Assert.AreEqual(expected == AuditReceiptReason.Retained ? 1 : 0, script.Inserts);
        Assert.AreEqual(2, watch.Attempts);
        Assert.AreEqual(1, factory.Creates);
    }

    // A pooled context is reset and used again, so the writer is given one of each kind of factory.
    [TestMethod]
    [Timeout(60_000)]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task TheSavesConnection_IsReleasedBeforeTheResolutionRead(bool anotherProvider, bool pooled)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        ConnectionWatch watch = new();
        DbContextOptionsBuilder<AuditTestContext> options = new();
        Watch(options, file, watch, anotherProvider);
        IDbContextFactory<AuditTestContext> factory = pooled ? new PooledDbContextFactory<AuditTestContext>(options.Options) : WatchedFactory(file, watch, anotherProvider);
        EfAuditWriter<AuditTestContext> writer = new(factory, new EfAuditWriterOptions());
        Web3AuditEvent entry = TestEvents.Numbered(1);
        await writer.WriteAsync(entry, CancellationToken.None);

        AuditReceipt retry = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual(AuditReceiptReason.DuplicateRetry, retry.Reason);
        Assert.AreEqual(1, watch.MostOpenAtOnce, "a pool with no second connection must still be able to serve the read");
    }

    // A host may lease from the same pool as the writer. A context must come back as if the writer had never opened its connection:
    // EF Core counts explicit openings, and a count left behind keeps the connection open after every later query.
    [TestMethod]
    [Timeout(60_000)]
    [DataRow(false, 1)]
    [DataRow(true, 1)]
    [DataRow(false, 2)]
    [DataRow(true, 2)]
    public async Task APooledContextTheWriterUsed_ClosesItsConnectionAfterTheHostsNextQuery(bool anotherProvider, int writes)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        DbContextOptionsBuilder<AuditTestContext> options = new();
        Watch(options, file, new ConnectionWatch(), anotherProvider);
        PooledDbContextFactory<AuditTestContext> factory = new(options.Options);
        EfAuditWriter<AuditTestContext> writer = new(factory, new EfAuditWriterOptions());
        Web3AuditEvent entry = TestEvents.Numbered(1);
        for (int write = 0; write < writes; write++)
        {
            // The second write of one event fails its save, which takes the other path out of the context.
            await writer.WriteAsync(entry, CancellationToken.None);
        }

        await using AuditTestContext host = await factory.CreateDbContextAsync();
        Assert.IsGreaterThan(1, host.ContextId.Lease, "the host was given a context the writer had used");
        await host.Set<Web3AuditRecord>().CountAsync();

        Assert.AreEqual(ConnectionState.Closed, host.Database.GetDbConnection().State);
    }

    // A host may rewrite what it saves, here the record itself.
    private sealed class RewritesTheRecord : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            foreach (var row in eventData.Context!.ChangeTracker.Entries<Web3AuditRecord>())
            {
                var record = row.Property(r => r.Record);
                record.CurrentValue = "host:" + record.CurrentValue;
            }

            return ValueTask.FromResult(result);
        }
    }

    // The stored record is compared with the row as it was saved, not with what the writer built. A logger changes which of the two
    // ways the writer keeps the row, so both are run.
    [TestMethod]
    [Timeout(60_000)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ARecordTheHostsInterceptorRewrites_IsStillADuplicateRetryTheSecondTime(bool logged)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        TestContextFactory factory = file.NewFactory(b => b.AddInterceptors(new RewritesTheRecord()));
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory, new EfAuditWriterOptions { Logger = logged ? new CapturingLogger() : null });
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt first = await writer.WriteAsync(entry, CancellationToken.None);
        AuditReceipt second = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (first.Status, first.Reason));
        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry), (second.Status, second.Reason));
        Assert.StartsWith("host:", Assert.ContainsSingle(file.Records(entry.Scope, entry.EventId)), "the interceptor did not rewrite the record, so this test proves nothing");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ARowThatLandedWithALostAcknowledgement_IsCommittedAsDuplicateRetry_AfterExactlyOneRead()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        CommandScript script = new();
        script.OnExecuted = LoseTheAcknowledgement;
        TestContextFactory factory = file.NewFactory(b => b.AddInterceptors(script));
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory);
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry), (receipt.Status, receipt.Reason));
        Assert.IsTrue(receipt.IsCommittedFor(writer.WriterId, entry));
        Assert.AreEqual(1, script.Selects, "one resolution read, no more");
        Assert.AreEqual(2, factory.Creates, "the read used a fresh context");
        Assert.AreEqual(1, file.RowCount());
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheResolutionReadContext_IsDisposedAfterTheRead()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        CommandScript script = new();
        script.OnExecuted = LoseTheAcknowledgement;
        List<AuditTestContext> created = [];
        TestContextFactory factory = file.NewFactory(b => b.AddInterceptors(script));
        factory.OnCreated = created.Add;
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory);

        await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.HasCount(2, created, "the save context and the resolution context");
        Assert.ThrowsExactly<ObjectDisposedException>(() => created[1].ChangeTracker.Entries().ToList(), "the writer disposed the resolution context");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ARowThatLandedWithALostAcknowledgement_OnAnUnverifiedSetting_IsAcceptedNotCommitted()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        CommandScript script = new() { OnExecuted = LoseTheAcknowledgement };
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory(b => b.AddInterceptors(script, new PragmaInterceptor("synchronous=NORMAL"))));

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry), (receipt.Status, receipt.Reason));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AConflictingRowThatAppearsBeforeTheSaveRuns_IsFailedAsConflict()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        Web3AuditEvent entry = TestEvents.Numbered(1);
        Web3AuditEvent other = (EventSpec.Decision() with { EventId = entry.EventId, FindingCodes = ["X"] }).Build();
        CommandScript script = new();

        // Another producer stores a different event under the key, and this save then fails with an error that does not say why.
        script.OnExecuting = (text, _) =>
        {
            if (text.StartsWith("INSERT", StringComparison.Ordinal))
            {
                using AuditTestContext writerContext = file.NewFactory().CreateDbContext();
                writerContext.StageWeb3Audit(other);
                writerContext.SaveChanges();
                throw new TimeoutException("this save timed out");
            }

            return Task.CompletedTask;
        };
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory(b => b.AddInterceptors(script)));

        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Conflict), (receipt.Status, receipt.Reason));
        Assert.AreEqual(ReferenceEncoder.Encode(other), Assert.ContainsSingle(file.Records(entry.Scope, entry.EventId)));
    }

    // A host's filter for its own queries, such as a tenant convention: here one that hides every row these tests write.
    private sealed class HidesTheScope(ModelCustomizerDependencies dependencies) : RelationalModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            modelBuilder.Entity<Web3AuditRecord>().HasQueryFilter(row => row.Scope == "another-tenant");
        }
    }

    // The INSERT and the primary key take no notice of a query filter, so the resolution read must take none either.
    [TestMethod]
    [Timeout(60_000)]
    public async Task AHostsQueryFilter_DoesNotHideTheStoredRowFromTheResolutionRead()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        TestContextFactory factory = file.NewFactory(b => b.ReplaceService<IModelCustomizer, HidesTheScope>());
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory);
        Web3AuditEvent entry = TestEvents.Numbered(1);
        Web3AuditEvent other = (EventSpec.Decision() with { EventId = entry.EventId, FindingCodes = ["X"] }).Build();

        AuditReceipt first = await writer.WriteAsync(entry, CancellationToken.None);
        AuditReceipt retry = await writer.WriteAsync(entry, CancellationToken.None);
        AuditReceipt conflict = await writer.WriteAsync(other, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (first.Status, first.Reason));
        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry), (retry.Status, retry.Reason));
        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Conflict), (conflict.Status, conflict.Reason));
        Assert.AreEqual(1, file.RowCount());
        using AuditTestContext context = factory.CreateDbContext();
        Assert.AreEqual(0, context.Set<Web3AuditRecord>().Count(), "the filter does not hide the row, so this test proves nothing");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ASaveThatFailedWithNoRowStored_IsUnknownNeverFailed_BecauseTheRowIsAbsent()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        CommandScript script = new() { OnExecuting = (text, _) => text.StartsWith("INSERT", StringComparison.Ordinal) ? throw new TimeoutException("timeout") : Task.CompletedTask };
        TestContextFactory factory = file.NewFactory(b => b.AddInterceptors(script));
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory);
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), (receipt.Status, receipt.Reason));
        Assert.IsTrue(receipt.IsBoundTo(writer.WriterId, entry));
        Assert.IsFalse(receipt.IsCommittedFor(writer.WriterId, entry));
        Assert.AreEqual(1, script.Selects, "the absent row was looked for once");
        Assert.AreEqual(0, file.RowCount());
        Assert.AreEqual(0, writer.InFlightWrites);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ASaveThatFailedAndAResolutionReadThatFailsToo_IsUnknown()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        Web3AuditEvent entry = TestEvents.Numbered(1);
        await NewWriter(file.NewFactory()).WriteAsync(entry, CancellationToken.None); // the row is stored, so the retry's INSERT fails on the key
        CommandScript script = new() { OnExecuting = (text, _) => text.StartsWith("SELECT", StringComparison.Ordinal) ? throw new IOException("the read failed") : Task.CompletedTask };
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory(b => b.AddInterceptors(script)));

        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), (receipt.Status, receipt.Reason));
        Assert.AreEqual(1, script.Selects, "the writer does not retry the read");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AFactoryThatCannotCreateTheResolutionContext_LeavesTheReceiptUnknown()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        Web3AuditEvent entry = TestEvents.Numbered(1);
        await NewWriter(file.NewFactory()).WriteAsync(entry, CancellationToken.None);
        TestContextFactory factory = file.NewFactory();
        factory.FailCreate = number => number == 2 ? new InvalidOperationException("no second context") : null;
        EfAuditWriter<AuditTestContext> writer = NewWriter(factory);

        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), (receipt.Status, receipt.Reason));
        Assert.AreEqual(2, factory.Creates);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AResolutionReadThatHangs_IsBoundedByItsOwnTimeout_AndTheReceiptIsUnknown()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        CommandScript script = new()
        {
            OnExecuting = (text, token) =>
                text.StartsWith("INSERT", StringComparison.Ordinal) ? throw new TimeoutException("save timed out")
                : text.StartsWith("SELECT", StringComparison.Ordinal) ? Task.Delay(Timeout.Infinite, token)
                : Task.CompletedTask,
        };
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory(b => b.AddInterceptors(script)), new EfAuditWriterOptions { ResolutionTimeout = TimeSpan.FromMilliseconds(300) });
        Stopwatch clock = Stopwatch.StartNew();

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Unknown, receipt.Status);
        Assert.IsGreaterThanOrEqualTo(250, clock.ElapsedMilliseconds, "the read waited for its timeout");
        Assert.IsLessThan(10_000, clock.ElapsedMilliseconds, "and no longer");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ACancellationAfterTheSaveBegan_IsResolvedWithACallerIndependentRead_AndAnAbsentRowIsUnknown()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        using CancellationTokenSource cts = new();
        CommandScript script = new()
        {
            OnExecuting = (text, _) =>
            {
                if (text.StartsWith("INSERT", StringComparison.Ordinal))
                {
                    cts.Cancel();
                    cts.Token.ThrowIfCancellationRequested();
                }

                return Task.CompletedTask;
            },
        };
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory(b => b.AddInterceptors(script)));

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), cts.Token);

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), (receipt.Status, receipt.Reason), "cancellation after dispatch cannot say the row is absent, so it is not FAILED");
        Assert.AreEqual(1, script.Selects, "the resolution read ran although the caller's token was cancelled");
        Assert.AreEqual(0, file.RowCount());
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ACancellationAfterTheRowLanded_IsCommittedAsDuplicateRetry_ThroughTheCallerIndependentRead()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        using CancellationTokenSource cts = new();
        CommandScript landed = new()
        {
            OnExecuted = (text, _) =>
            {
                if (text.StartsWith("INSERT", StringComparison.Ordinal))
                {
                    cts.Cancel();
                    cts.Token.ThrowIfCancellationRequested();
                }

                return Task.CompletedTask;
            },
        };
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory(b => b.AddInterceptors(landed)));
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt receipt = await writer.WriteAsync(entry, cts.Token);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry), (receipt.Status, receipt.Reason));
        Assert.IsTrue(receipt.IsCommittedFor(writer.WriterId, entry));
        Assert.AreEqual(1, file.RowCount());
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheResolutionRead_ProjectsOnlyTheRecordForTheKey_WithoutTracking()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        Web3AuditEvent entry = TestEvents.Numbered(1);
        await NewWriter(file.NewFactory()).WriteAsync(entry, CancellationToken.None);
        CommandScript script = new();
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory(b => b.AddInterceptors(script)));

        await writer.WriteAsync(entry, CancellationToken.None); // the INSERT fails on the key, which triggers the read

        string select = script.SelectText!;
        Assert.StartsWith("SELECT \"w\".\"record\"", select, "only the record column is read");
        Assert.DoesNotContain("\"producer\"", select);
        Assert.Contains("\"scope\" = @", select, "scoped by the key");
        Assert.Contains("\"event_id\" = @", select);
        Assert.Contains("LIMIT 1", select);
    }

    // ---- timeouts ----

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheCommandTimeout_IsAppliedToTheSave_AndTheResolutionTimeoutToTheResolutionRead()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        Web3AuditEvent entry = TestEvents.Numbered(1);
        await NewWriter(file.NewFactory()).WriteAsync(entry, CancellationToken.None);
        CommandScript script = new();
        EfAuditWriter<AuditTestContext> writer = NewWriter(
            file.NewFactory(b => b.AddInterceptors(script)),
            new EfAuditWriterOptions { CommandTimeout = TimeSpan.FromSeconds(7), ResolutionTimeout = TimeSpan.FromSeconds(11) });

        await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual(7, script.InsertTimeoutSeconds);
        Assert.AreEqual(11, script.SelectTimeoutSeconds);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ASubSecondCommandTimeout_IsRoundedUpToAWholeSecond_NeverToZeroWhichMeansNoTimeout()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        CommandScript script = new();
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory(b => b.AddInterceptors(script)), new EfAuditWriterOptions { CommandTimeout = TimeSpan.FromMilliseconds(200) });

        await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual(1, script.InsertTimeoutSeconds);
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow(AutoTransactionBehavior.WhenNeeded)]
    [DataRow(AutoTransactionBehavior.Always)]
    public async Task AWriteBlockedByAnotherConnectionsLock_WaitsOnlyAsLongAsTheCommandTimeout_ThenIsUnknown_AndTheWriterRecovers(AutoTransactionBehavior hostSetting)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        TestContextFactory factory = file.NewFactory();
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
            using SqliteCommand begin = holder.CreateCommand();
            begin.CommandText = "BEGIN EXCLUSIVE";
            begin.ExecuteNonQuery();
            Stopwatch clock = Stopwatch.StartNew();

            blocked = await writer.WriteAsync(entry, CancellationToken.None);
            waited = clock.Elapsed;

            using SqliteCommand rollback = holder.CreateCommand();
            rollback.CommandText = "ROLLBACK";
            rollback.ExecuteNonQuery();
        }

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), (blocked.Status, blocked.Reason), "the lock wait timed out, and the resolution read could not see the row either");
        Assert.IsGreaterThanOrEqualTo(900, (long)waited.TotalMilliseconds, "the write waited for the lock");
        Assert.IsLessThan(15_000, (long)waited.TotalMilliseconds, "the wait is bounded by the command timeout, not by SQLite's default of 30 seconds or by the caller");
        Assert.AreEqual(0, file.RowCount());

        AuditReceipt retry = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (retry.Status, retry.Reason), "once the lock is gone the same event is stored");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ADurabilityCheckBlockedByAnotherConnectionsLock_WaitsOnlyAsLongAsTheCommandTimeout_ThenIsFailedAsStorageUnavailable_BecauseNothingWasStored()
    {
        // In a rollback-journal database (not WAL) an EXCLUSIVE lock also blocks the PRAGMA journal_mode read, which the writer runs
        // before the save. Those PRAGMAs are raw ADO.NET commands, so Database.SetCommandTimeout does not reach them unless the writer
        // sets CommandTimeout on each one: without that, SQLite's own 30 second default applies.
        using SqliteFile file = new SqliteFile().CreateSchema();
        file.Execute("PRAGMA journal_mode=DELETE");
        EfAuditWriter<AuditTestContext> writer = NewWriter(
            file.NewFactory(),
            new EfAuditWriterOptions { CommandTimeout = TimeSpan.FromSeconds(1), ResolutionTimeout = TimeSpan.FromSeconds(12) }); // above the test's 10 s upper bound, so using it for the PRAGMAs would fail the test
        Web3AuditEvent entry = TestEvents.Numbered(1);
        AuditReceipt blocked;
        TimeSpan waited;

        using (SqliteConnection holder = new(file.ConnectionString))
        {
            holder.Open();
            using SqliteCommand begin = holder.CreateCommand();
            begin.CommandText = "BEGIN EXCLUSIVE";
            begin.ExecuteNonQuery();

            // Microsoft.Data.Sqlite runs async calls synchronously, so the blocked write must run on another thread.
            Task<(AuditReceipt Receipt, TimeSpan Waited)> write = Task.Run(async () =>
            {
                Stopwatch clock = Stopwatch.StartNew();
                AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);
                return (receipt, clock.Elapsed);
            });
            try
            {
                (blocked, waited) = await write;
            }
            finally
            {
                using SqliteCommand rollback = holder.CreateCommand();
                rollback.CommandText = "ROLLBACK";
                rollback.ExecuteNonQuery();
            }
        }

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable), (blocked.Status, blocked.Reason), "the durability check failed before the save began, so nothing was stored");
        Assert.IsGreaterThanOrEqualTo(900, (long)waited.TotalMilliseconds, "the check waited for the lock");
        Assert.IsLessThan(10_000, (long)waited.TotalMilliseconds, "the wait is bounded by CommandTimeout, not by SQLite's own default of 30 seconds");
        Assert.AreEqual(0, file.RowCount());

        AuditReceipt retry = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), (retry.Status, retry.Reason), "once the lock is gone the same event is stored: ACCEPTED, as a delete journal with synchronous FULL is");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AShortLockHeldByAnotherConnection_IsWaitedOutWithinTheCommandTimeout()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = NewWriter(file.NewFactory(), new EfAuditWriterOptions { CommandTimeout = TimeSpan.FromSeconds(20) });
        AuditReceipt receipt;

        using (SqliteConnection holder = new(file.ConnectionString))
        {
            holder.Open();
            using SqliteCommand begin = holder.CreateCommand();
            begin.CommandText = "BEGIN EXCLUSIVE";
            begin.ExecuteNonQuery();
            // Microsoft.Data.Sqlite runs async calls synchronously, so a write that waits for a lock blocks its calling thread: run it on
            // another thread, or the lock holder (this one) could never release.
            Task<AuditReceipt> write = Task.Run(() => writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None).AsTask());
            try
            {
                await Task.Delay(300);
                Assert.IsFalse(write.IsCompleted, "the write is waiting for the lock");
            }
            finally
            {
                using SqliteCommand rollback = holder.CreateCommand();
                rollback.CommandText = "ROLLBACK";
                rollback.ExecuteNonQuery();
            }

            receipt = await write;
        }

        Assert.AreEqual(AuditReceiptStatus.Committed, receipt.Status);
        Assert.AreEqual(1, file.RowCount());
    }
}
