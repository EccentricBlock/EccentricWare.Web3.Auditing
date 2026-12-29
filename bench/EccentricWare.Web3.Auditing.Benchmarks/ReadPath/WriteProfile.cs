using System.Data.Common;
using System.Diagnostics.Tracing;
using System.Globalization;
using EccentricWare.Web3.Auditing.Benchmarks.Spikes;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using EccentricWare.Web3.Auditing.Tests.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace EccentricWare.Web3.Auditing.Benchmarks.ReadPath;

/// <summary>
/// Where the allocation of one EF write goes: the writer whole, then its parts alone on the same database, and the types the
/// runtime's allocation sampling sees during writes. Events are built, and their size and fingerprint computed, before the
/// measured calls.
/// </summary>
internal static class WriteProfile
{
    private const int Warmup = 300;
    private const int Batches = 5;
    private const int PerBatch = 200;
    private const int Calls = Warmup + (Batches * PerBatch);

    // The writer's three reads before a save on SQLite. The third is its EfAuditWriter.SqliteMainFileSql, which is internal.
    private static readonly string[] Pragmas =
    [
        "PRAGMA synchronous",
        "PRAGMA journal_mode",
        "SELECT file FROM pragma_database_list WHERE name = 'main' AND EXISTS (SELECT 1 FROM pragma_table_info($table, 'main')) AND NOT EXISTS (SELECT 1 FROM pragma_table_info($table, 'temp'))",
    ];

    private static int _next;

    public static async Task RunAsync(Output output, PostgresServer server, CancellationToken ct)
    {
        await ReadPathDatabase.CreateAsync(server, "writes", ct);
        DbContextOptions<BenchContext> postgres = ReadPathDatabase.Options(server.ConnectionString("writes"));
        await ProviderAsync(output, "postgres", postgres, ct);

        using BenchDirectory directory = new("auditing-write-profile-");
        DbContextOptions<BenchContext> sqlite = new DbContextOptionsBuilder<BenchContext>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = directory.Combine("audit.db") }.ToString()).Options;
        await using (BenchContext context = new(sqlite))
        {
            await context.Database.EnsureCreatedAsync(ct); // measurement setup only, as in the EF writer benchmark
        }

        await ProviderAsync(output, "sqlite", sqlite, ct);
        SqliteConnection.ClearAllPools();

        foreach (bool pooled in new[] { true, false })
        {
            await TypesAsync(output, pooled, postgres, ct);
        }

        await server.ExecuteAsync("postgres", "DROP DATABASE writes WITH (FORCE)", ct);
    }

    private static async Task ProviderAsync(Output output, string provider, DbContextOptions<BenchContext> options, CancellationToken ct)
    {
        UnpooledFactory fresh = new(options);
        PooledDbContextFactory<BenchContext> pooled = new(options);

        foreach ((string name, IDbContextFactory<BenchContext> factory) in new (string, IDbContextFactory<BenchContext>)[] { ("unpooled", fresh), ("pooled", pooled) })
        {
            async Task PartAsync(string part, Func<int, Task> call)
            {
                Sample sample = await Harness.MeasureAsync(call, Warmup, Batches, PerBatch);
                output.Line($"part provider={provider} factory={name} part={part} {sample} load={Output.Load()}");
            }

            EfAuditWriter<BenchContext> writer = new(factory, new EfAuditWriterOptions());
            Web3AuditEvent[] events = Events();
            await PartAsync("writer", async i =>
            {
                AuditReceipt receipt = await writer.WriteAsync(events[i], ct);
                if (receipt.Reason != AuditReceiptReason.Retained)
                {
                    throw new InvalidOperationException($"The write was {receipt.Status}/{receipt.Reason}.");
                }
            });

            await PartAsync("context", async _ => await (await factory.CreateDbContextAsync(ct)).DisposeAsync());

            await PartAsync("context_open_close", async _ =>
            {
                await using BenchContext context = await factory.CreateDbContextAsync(ct);
                await context.Database.OpenConnectionAsync(ct);
                await context.Database.CloseConnectionAsync();
            });

            events = Events();
            await PartAsync("context_stage_row", async i =>
            {
                await using BenchContext context = await factory.CreateDbContextAsync(ct);
                context.StageWeb3Audit(events[i]);
            });

            events = Events();
            await PartAsync("context_stage_save", async i =>
            {
                await using BenchContext context = await factory.CreateDbContextAsync(ct);
                context.StageWeb3Audit(events[i]);
                await context.SaveChangesAsync(ct);
            });

            // The same insert without the change tracker: the rows are built before the measured calls.
            Web3AuditRecord[] rows = await RowsAsync(factory, Events(), ct);
            await PartAsync("context_raw_insert_of_built_row", async i =>
            {
                await using BenchContext context = await factory.CreateDbContextAsync(ct);
                await context.Database.OpenConnectionAsync(ct);
                await InsertAsync(context.Database.GetDbConnection(), rows[i], ct);
                await context.Database.CloseConnectionAsync();
            });

            if (provider == "sqlite")
            {
                await PartAsync("context_open_three_pragmas", async _ =>
                {
                    await using BenchContext context = await factory.CreateDbContextAsync(ct);
                    await context.Database.OpenConnectionAsync(ct);
                    using DbCommand command = context.Database.GetDbConnection().CreateCommand();
                    foreach (string pragma in Pragmas)
                    {
                        if (pragma.Contains("$table", StringComparison.Ordinal))
                        {
                            DbParameter table = command.CreateParameter();
                            table.ParameterName = "$table";
                            table.Value = "web3_audit_events";
                            command.Parameters.Add(table);
                        }

                        command.CommandText = pragma;
                        using DbDataReader reader = await command.ExecuteReaderAsync(ct);
                        while (await reader.ReadAsync(ct))
                        {
                        }
                    }

                    await context.Database.CloseConnectionAsync();
                });
            }
        }
    }

    private static Web3AuditEvent[] Events()
    {
        Web3AuditEvent[] events = new Web3AuditEvent[Calls];
        for (int i = 0; i < events.Length; i++)
        {
            events[i] = BenchEvents.Create(_next++);
            events[i].GetCanonicalEncodedSize();
            _ = events[i].ContentFingerprint;
        }

        return events;
    }

    private static async Task<Web3AuditRecord[]> RowsAsync(IDbContextFactory<BenchContext> factory, Web3AuditEvent[] events, CancellationToken ct)
    {
        await using BenchContext context = await factory.CreateDbContextAsync(ct);
        Web3AuditRecord[] rows = new Web3AuditRecord[events.Length];
        for (int i = 0; i < events.Length; i++)
        {
            context.StageWeb3Audit(events[i]);
            rows[i] = context.ChangeTracker.Entries<Web3AuditRecord>().Single().Entity;
            context.ChangeTracker.Clear();
        }

        return rows;
    }

    private static async Task InsertAsync(DbConnection connection, Web3AuditRecord row, CancellationToken ct)
    {
        using DbCommand command = connection.CreateCommand();
        command.CommandText = "INSERT INTO web3_audit_events (scope, event_id, producer, operation_id, item_ordinal, attempt_id, kind, observed_at_ms, parent_event_id, disposition, outcome, action_withheld, content_fingerprint, schema_version, record) "
            + "VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7, @p8, @p9, @p10, @p11, @p12, @p13, @p14)";
        object?[] values =
        [
            row.Scope, row.EventId, row.Producer, row.OperationId, row.ItemOrdinal, row.AttemptId, row.Kind, row.ObservedAtUnixMilliseconds,
            row.ParentEventId, row.Disposition, row.Outcome, row.ActionWithheld, row.ContentFingerprint, row.SchemaVersion, row.Record,
        ];
        for (int i = 0; i < values.Length; i++)
        {
            DbParameter parameter = command.CreateParameter();
            parameter.ParameterName = string.Create(CultureInfo.InvariantCulture, $"@p{i}");
            parameter.Value = values[i] ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }

        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task TypesAsync(Output output, bool pooled, DbContextOptions<BenchContext> options, CancellationToken ct)
    {
        const int Writes = 40_000;
        IDbContextFactory<BenchContext> factory = pooled ? new PooledDbContextFactory<BenchContext>(options) : new UnpooledFactory(options);
        EfAuditWriter<BenchContext> writer = new(factory, new EfAuditWriterOptions());
        Web3AuditEvent[] events = new Web3AuditEvent[Writes + Warmup];
        for (int i = 0; i < events.Length; i++)
        {
            events[i] = BenchEvents.Create(_next++);
            events[i].GetCanonicalEncodedSize();
        }

        for (int i = 0; i < Warmup; i++)
        {
            await writer.WriteAsync(events[i], ct);
        }

        using AllocationSamples samples = new();
        for (int i = Warmup; i < events.Length; i++)
        {
            await writer.WriteAsync(events[i], ct);
        }

        (int count, double total, List<(string Type, double Bytes)> types) = samples.Stop();
        string name = pooled ? "pooled" : "unpooled";
        output.Line(string.Create(CultureInfo.InvariantCulture, $"sampled provider=postgres factory={name} writes={Writes} samples={count} estimated_bytes_per_write={total / Writes:F0}"));
        foreach ((string type, double bytes) in types.Take(25))
        {
            output.Line(string.Create(CultureInfo.InvariantCulture, $"type factory={name} bytes_per_write={bytes / Writes:F0} share_percent={100 * bytes / total:F1} name={type}"));
        }
    }

    /// <summary>
    /// The runtime's <c>AllocationSampled</c> events, on average one for each 100 KiB allocated. A sample of an object of
    /// <c>s</c> bytes stands for <c>s / (1 - exp(-s / 102400))</c> bytes.
    /// </summary>
    private sealed class AllocationSamples : EventListener
    {
        private const EventKeywords Keyword = (EventKeywords)0x80000000000;
        private const double MeanDistance = 102_400;

        private readonly Lock _gate = new();
        private readonly Dictionary<string, double> _bytes = new(StringComparer.Ordinal);
        private int _count;
        private volatile bool _stopped;

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "Microsoft-Windows-DotNETRuntime")
            {
                EnableEvents(eventSource, EventLevel.Informational, Keyword);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (_stopped || eventData.EventName != "AllocationSampled" || eventData.PayloadNames is not { } names || eventData.Payload is not { } payload)
            {
                return;
            }

            string type = (string)payload[names.IndexOf("TypeName")]!;
            double size = Convert.ToDouble(payload[names.IndexOf("ObjectSize")], CultureInfo.InvariantCulture);
            lock (_gate)
            {
                _count++;
                _bytes[type] = _bytes.GetValueOrDefault(type) + (size / (1 - Math.Exp(-size / MeanDistance)));
            }
        }

        public (int Count, double Total, List<(string Type, double Bytes)> Types) Stop()
        {
            // The events arrive on the runtime's own thread, after the allocations.
            Thread.Sleep(2_000);
            _stopped = true;
            lock (_gate)
            {
                return (_count, _bytes.Values.Sum(), [.. _bytes.Select(p => (p.Key, p.Value)).OrderByDescending(p => p.Value)]);
            }
        }
    }
}
