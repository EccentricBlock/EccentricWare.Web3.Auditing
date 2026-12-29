using System.Data.Common;
using System.Diagnostics.Metrics;
using System.Globalization;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Migrations;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>What only a server shows: a read cancelled or timed out while it waits, the pool afterwards, reads beside the writer and a schema of the host's own.</summary>
[TestClass]
[TestCategory(PostgresFixture.Category)]
public sealed class EfAuditReaderPostgresOnlyTests
{
    private const int Limit = PostgresFixture.TestTimeout;

    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Token => TestContext.CancellationToken;

    private static DateTimeOffset From => ReadEvents.At(0);

    private static DateTimeOffset To => ReadEvents.At(1000);

    private async Task<PostgresReadHost> SeededAsync(int maxPoolSize = 20)
    {
        PostgresReadHost host = await PostgresReadHost.CreateAsync(typeof(EfAuditReaderPostgresOnlyTests), Token, maxPoolSize);
        await host.SeedAsync([ReadEvents.Decision(host.Scope, "evt-1", at: 1)], Token);
        return host;
    }

    private static async Task<AuditReadStatus> RowsAsync(EfAuditReader<AuditTestContext> reader, string scope, CancellationToken token)
    {
        using AuditRowPage page = await reader.ReadRowsByTimeAsync(scope, From, To, cancellationToken: token);
        return page.Status;
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task AReadCancelledWhileTheServerHoldsIt_IsCancelled_AndTheConnectionsStayUsable()
    {
        // A pool of two: a connection that a cancelled read did not give back would be missed at once.
        await using PostgresReadHost host = await SeededAsync(maxPoolSize: 2);
        EfAuditReader<AuditTestContext> reader = host.Reader(new EfAuditReaderOptions { ReadTimeout = TimeSpan.FromSeconds(60) });

        await using (await host.Pg.LockTableAsync("ACCESS EXCLUSIVE", Token))
        {
            for (int i = 0; i < 12; i++)
            {
                using CancellationTokenSource caller = new();
                Task<AuditReadStatus> read = (i % 3) switch
                {
                    0 => RowsAsync(reader, host.Scope, caller.Token),
                    1 => Status(reader.ReadEventAsync(host.Scope, "evt-1", caller.Token)),
                    _ => Status(reader.ReadEventsByOperationAsync(host.Scope, "op-1", cancellationToken: caller.Token)),
                };
                await host.Pg.WaitForABlockedBackendAsync(read, Token);
                await caller.CancelAsync();
                Assert.AreEqual(AuditReadStatus.Cancelled, await read, $"read {i}");
            }
        }

        for (int i = 0; i < 4; i++)
        {
            Assert.AreEqual(AuditReadStatus.Success, await RowsAsync(reader, host.Scope, Token));
        }

        List<string> busy = await host.Pg.QueryAsync($"SELECT state FROM pg_stat_activity WHERE application_name = '{host.Scope}' AND state <> 'idle'", Token);
        Assert.IsEmpty(busy, "no statement is left running and no transaction open");
        Assert.AreEqual(0, reader.InFlightReads);

        static async Task<AuditReadStatus> Status(ValueTask<AuditEventPage> read) => (await read).Status;
    }

    // Npgsql's own counts of the pool's connections, which it publishes as a metric tagged with the connection string without
    // its password. The application name in it is this test's scope.
    private static (int Idle, int Used) PoolCounts(string applicationName)
    {
        int idle = -1;
        int used = -1;
        using MeterListener listener = new();
        listener.InstrumentPublished = (instrument, self) =>
        {
            if (instrument.Meter.Name == "Npgsql" && instrument.Name == "db.client.connection.count")
            {
                self.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<int>((_, value, tags, _) =>
        {
            string pool = string.Empty;
            string state = string.Empty;
            foreach ((string key, object? tag) in tags)
            {
                pool = key == "db.client.connection.pool.name" ? (string)tag! : pool;
                state = key == "db.client.connection.state" ? (string)tag! : state;
            }

            if (pool.Contains(applicationName, StringComparison.Ordinal))
            {
                idle = state == "idle" ? value : idle;
                used = state == "used" ? value : used;
            }
        });
        listener.Start();
        listener.RecordObservableInstruments();
        return (idle, used);
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task FiveHundredCancelledReadsInARow_LeaveThePoolsIdleAndUsedCountsAsTheyWere()
    {
        await using PostgresReadHost host = await SeededAsync(maxPoolSize: 4);
        EfAuditReader<AuditTestContext> reader = host.Reader(new EfAuditReaderOptions { ReadTimeout = TimeSpan.FromSeconds(60) });
        Assert.AreEqual(AuditReadStatus.Success, await RowsAsync(reader, host.Scope, Token));
        (int Idle, int Used) before = PoolCounts(host.Scope);
        Assert.AreEqual((1, 0), before, "the counts are of this test's pool");

        await using (await host.Pg.LockTableAsync("ACCESS EXCLUSIVE", Token))
        {
            // One connection asks, again and again without a pause, whether the read's statement is waiting for the lock.
            await using DbConnection watcher = await host.OpenAsync(Token);
            await using DbCommand waiting = watcher.CreateCommand();
            waiting.CommandText = $"SELECT count(*) FROM pg_stat_activity WHERE application_name = '{host.Scope}' AND wait_event_type = 'Lock'";
            for (int i = 0; i < 500; i++)
            {
                using CancellationTokenSource caller = new();
                Task<AuditReadStatus> read = (i % 4) switch
                {
                    0 => RowsAsync(reader, host.Scope, caller.Token),
                    1 => Status(reader.ReadEventAsync(host.Scope, "evt-1", caller.Token)),
                    2 => Status(reader.ReadEventsByOperationAsync(host.Scope, "op-1", cancellationToken: caller.Token)),
                    _ => Status(reader.ReadEventsByTimeAsync(host.Scope, From, To, cancellationToken: caller.Token)),
                };
                while ((long)(await waiting.ExecuteScalarAsync(Token))! == 0)
                {
                    Assert.IsFalse(read.IsCompleted, $"read {i} ended without waiting for the lock");
                }

                await caller.CancelAsync();
                Assert.AreEqual(AuditReadStatus.Cancelled, await read, $"read {i}");
            }
        }

        Assert.AreEqual(before, PoolCounts(host.Scope));
        Assert.AreEqual(AuditReadStatus.Success, await RowsAsync(reader, host.Scope, Token));

        static async Task<AuditReadStatus> Status(ValueTask<AuditEventPage> read) => (await read).Status;
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task AReadTheServerHoldsPastItsTimeout_IsTimeout_OnEveryPath()
    {
        await using PostgresReadHost host = await SeededAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader(new EfAuditReaderOptions { ReadTimeout = TimeSpan.FromSeconds(1) });

        await using (await host.Pg.LockTableAsync("ACCESS EXCLUSIVE", Token))
        {
            Assert.AreEqual(AuditReadStatus.Timeout, await RowsAsync(reader, host.Scope, Token));
            Assert.AreEqual(AuditReadStatus.Timeout, (await reader.ReadEventAsync(host.Scope, "evt-1", Token)).Status);
            Assert.AreEqual(AuditReadStatus.Timeout, (await reader.ReadEventsByTimeAsync(host.Scope, From, To, cancellationToken: Token)).Status);
        }

        // The lock is gone. This read has time enough on a slow runner, which one second may not be.
        Assert.AreEqual(AuditReadStatus.Success, await RowsAsync(host.Reader(new EfAuditReaderOptions { ReadTimeout = TimeSpan.FromSeconds(60) }), host.Scope, Token));
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task AServerThatCannotBeReached_IsStorageUnavailable()
    {
        await using PostgresReadHost host = await SeededAsync();
        Npgsql.NpgsqlConnectionStringBuilder missing = new(host.Pg.ConnectionString) { Database = "no_such_database", Pooling = false };
        EfAuditReader<AuditTestContext> reader = ReadHost.Reader(PostgresScope.NewFactory(missing.ConnectionString));

        Assert.AreEqual(AuditReadStatus.StorageUnavailable, await RowsAsync(reader, host.Scope, Token));
        Assert.AreEqual(AuditReadStatus.StorageUnavailable, (await reader.ReadEventAsync(host.Scope, "evt-1", Token)).Status);
    }

    // Holds each connection the readers open, after it is open, so it stays taken from the pool.
    private sealed class HeldAfterOpening : DbConnectionInterceptor
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _open;

        public TaskCompletionSource AllOpen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _release.TrySetResult();

        public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _open) == 3)
            {
                AllOpen.TrySetResult();
            }

            await _release.Task.WaitAsync(cancellationToken);
        }
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task ReadsAtTheirLimit_LeaveTheWriterAConnectionInAPoolSizedForBoth()
    {
        // The sizing rule: MaxConcurrentReads plus MaxConcurrentWrites within the pool.
        await using PostgresReadHost host = await SeededAsync(maxPoolSize: 4);
        HeldAfterOpening held = new();
        EfAuditReader<AuditTestContext> reader = ReadHost.Reader(
            host.NewFactory(b => b.AddInterceptors(held)),
            new EfAuditReaderOptions { MaxConcurrentReads = 3, MaxWaitingReads = 0, ReadTimeout = TimeSpan.FromSeconds(60) });
        EfAuditWriter<AuditTestContext> writer = new(host.NewFactory(), new EfAuditWriterOptions { AssertDurableCommit = true });
        Task<AuditReadStatus>[] reads = [.. Enumerable.Range(0, 3).Select(_ => RowsAsync(reader, host.Scope, Token))];
        try
        {
            await held.AllOpen.Task.WaitAsync(Token);
            Assert.AreEqual(AuditReadStatus.Saturated, await RowsAsync(reader, host.Scope, Token), "a fourth read takes no connection");
            for (int i = 0; i < 5; i++)
            {
                AuditReceipt receipt = await writer.WriteAsync(ReadEvents.Decision(host.Scope, "written-" + i.ToString(CultureInfo.InvariantCulture)), Token);
                Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason));
            }
        }
        finally
        {
            held.Release();
        }

        CollectionAssert.AreEqual(Enumerable.Repeat(AuditReadStatus.Success, 3).ToArray(), await Task.WhenAll(reads));
    }

    // The same table name in the default schema holds another row under the same key: it must never be read.
    [TestMethod]
    [Timeout(Limit)]
    public async Task ATableInASchemaOfTheModels_IsTheOneRead_NeverOneOfTheSameNameElsewhere()
    {
        PostgresScope empty = await PostgresFixture.Durable.EmptyScopeAsync(Token);
        await using PostgresReadHost host = new(empty, empty.ConnectionString);
        await AuditSqlScripts.ApplyToPostgresAsync(empty.ConnectionString, AuditSqlScripts.Read(AuditSqlScripts.PostgresPath), Token);

        // Two tenant schemas, one with a name that must be quoted, made by the package's helper.
        string[] schemas = ["tenant_b", "user"];
        foreach (string schema in schemas)
        {
            await using SchemaContext context = SchemaContext.Create(empty.ConnectionString, schema);
            MigrationBuilder builder = new(context.Database.ProviderName);
            builder.CreateWeb3AuditTable(schema);
            await AuditSqlScripts.ApplyToPostgresAsync(empty.ConnectionString, AuditSqlScripts.Sql(context, builder.Operations), Token);
        }

        const string Scope = "tenant-a";
        await host.SeedAsync([ReadEvents.Decision(Scope, "evt-1", at: 1, operationId: "decoy")], Token);
        foreach (string schema in schemas)
        {
            await using SchemaContext context = SchemaContext.Create(empty.ConnectionString, schema);
            context.StageWeb3Audit(ReadEvents.Decision(Scope, "evt-1", at: 1, operationId: "in-" + schema));
            await context.SaveChangesAsync(Token);
        }

        // One reader over a factory that alternates: each context's own model names the table.
        int created = 0;
        EfAuditReader<SchemaContext> reader = new(
            new SchemaFactory(() => SchemaContext.Create(empty.ConnectionString, schemas[Interlocked.Increment(ref created) % 2])),
            new EfAuditReaderOptions());
        List<string> read = [];
        for (int i = 0; i < 2; i++)
        {
            using AuditRowPage rows = await reader.ReadRowsByTimeAsync(Scope, From, To, cancellationToken: Token);
            Assert.AreEqual((AuditReadStatus.Success, 1), (rows.Status, rows.Count));
            read.Add(rows[0].GetOperationId());
        }

        for (int i = 0; i < 2; i++)
        {
            AuditEventPage validated = await reader.ReadEventAsync(Scope, "evt-1", Token);
            read.Add(Assert.ContainsSingle(validated.Events).OperationId);
        }

        CollectionAssert.AreEqual(new[] { "in-user", "in-tenant_b", "in-user", "in-tenant_b" }, read);

        // And a model with no schema reads where the writer writes.
        using AuditRowPage plain = await host.Reader().ReadRowsByTimeAsync(Scope, From, To, cancellationToken: Token);
        Assert.AreEqual("decoy", plain[0].GetOperationId());
    }

    // A host may name the columns as it likes, also like the names the reader gives the columns of its select list.
    [TestMethod]
    [Timeout(Limit)]
    public async Task ColumnsNamedLikeTheSelectListsOwnNames_AreStillOrderedByTheirColumns()
    {
        PostgresScope empty = await PostgresFixture.Durable.EmptyScopeAsync(Token);
        await using PostgresReadHost host = new(empty, empty.ConnectionString);
        TestContextFactory factory = host.NewFactory(b => b.ReplaceService<IModelCustomizer, LetterColumns>());
        await using (AuditTestContext context = factory.CreateDbContext())
        {
            await context.Database.EnsureCreatedAsync(Token);

            // Event IDs run against the times, and the item ordinals follow neither, so an order by any other column shows.
            int[] items = [2, 4, 0, 3, 1];
            for (int i = 0; i < 5; i++)
            {
                context.StageWeb3Audit(ReadEvents.Decision("tenant-a", "evt-" + (4 - i), at: i, item: items[i]));
            }

            await context.SaveChangesAsync(Token);
        }

        EfAuditReader<AuditTestContext> reader = ReadHost.Reader(factory);

        List<string> byTime = await Walk.RowsAsync(cursor => reader.ReadRowsByTimeAsync("tenant-a", From, To, 2, cursor, Token), 2);
        List<string> byOperation = await Walk.RowsAsync(cursor => reader.ReadRowsByOperationAsync("tenant-a", "op-1", 2, cursor, cancellationToken: Token), 2);
        List<Web3AuditEvent> validated = await Walk.EventsAsync(cursor => reader.ReadEventsByTimeAsync("tenant-a", From, To, 2, cursor, Token), 2);

        CollectionAssert.AreEqual(new[] { "evt-4", "evt-3", "evt-2", "evt-1", "evt-0" }, byTime);
        CollectionAssert.AreEqual(new[] { "evt-2", "evt-0", "evt-4", "evt-1", "evt-3" }, byOperation);
        CollectionAssert.AreEqual(byTime, validated.Select(e => e.EventId).ToList());
    }

    // The table made from such a model holds bytes, the writer writes to it, and the reader's own commands, which bind text, could not
    // read it: the host is told that the mapping is at fault, not that the database is unavailable.
    [TestMethod]
    [Timeout(Limit)]
    public async Task AColumnConvertedByItsProviderTypeAlone_IsRefused_NotReportedAsUnavailableStorage()
    {
        PostgresScope empty = await PostgresFixture.Durable.EmptyScopeAsync(Token);
        await using PostgresReadHost host = new(empty, empty.ConnectionString);
        MappedFactory<ScopeAsBytes> factory = new(b => b.UseNpgsql(empty.ConnectionString));
        await using (MappedContext<ScopeAsBytes> context = factory.CreateDbContext())
        {
            await context.Database.EnsureCreatedAsync(Token);
        }

        EfAuditWriter<MappedContext<ScopeAsBytes>> writer = new(factory, new EfAuditWriterOptions());
        Assert.AreEqual(AuditReceiptStatus.Accepted, (await writer.WriteAsync(ReadEvents.Decision("tenant-a", "evt-1"), Token)).Status);
        EfAuditReader<MappedContext<ScopeAsBytes>> reader = new(factory, new EfAuditReaderOptions());

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await reader.ReadEventAsync("tenant-a", "evt-1", Token));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await reader.ReadRowsByTimeAsync("tenant-a", From, To, cancellationToken: Token));
    }

    // A column type for which EF Core adds a converter is refused like a converter the model names.
    [TestMethod]
    [Timeout(Limit)]
    public async Task AColumnTypeThatMakesEfConvertAColumn_IsRefused()
    {
        await using PostgresReadHost host = await SeededAsync();
        EfAuditReader<MappedContext<OrdinalAsBigint>> reader = new(new MappedFactory<OrdinalAsBigint>(b => b.UseNpgsql(host.Pg.ConnectionString)), new EfAuditReaderOptions());

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await reader.ReadEventAsync(host.Scope, "evt-1", Token));
    }

    private sealed class OrdinalAsBigint : IAuditMapping
    {
        public static void Map(EntityTypeBuilder<Web3AuditRecord> record) => record.Property(r => r.ItemOrdinal).HasColumnType("bigint");
    }

    private sealed class LetterColumns(ModelCustomizerDependencies dependencies) : RelationalModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);

            // In the reader's select list b is the event ID, c the producer and h the observation time.
            modelBuilder.Entity<Web3AuditRecord>().Property(r => r.ObservedAtUnixMilliseconds).HasColumnName("b");
            modelBuilder.Entity<Web3AuditRecord>().Property(r => r.EventId).HasColumnName("c");
            modelBuilder.Entity<Web3AuditRecord>().Property(r => r.ItemOrdinal).HasColumnName("h");
        }
    }

    private sealed class SchemaFactory(Func<SchemaContext> create) : IDbContextFactory<SchemaContext>
    {
        public SchemaContext CreateDbContext() => create();
    }
}
