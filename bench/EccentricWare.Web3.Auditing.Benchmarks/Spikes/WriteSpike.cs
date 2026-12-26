// Spike code (see Harness.cs): write and read baselines, the PostgreSQL durability check shapes, column types and techniques.
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using EccentricWare.Web3.Auditing.Tests.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace EccentricWare.Web3.Auditing.Benchmarks.Spikes;

internal sealed class TextRecordRow
{
    public required string Scope { get; init; }
    public required string EventId { get; init; }
    public required string Record { get; init; }
}

internal sealed class BytesRecordRow
{
    public required string Scope { get; init; }
    public required string EventId { get; init; }
    public required byte[] Record { get; init; }
}

internal sealed class RecordTypeContext(DbContextOptions<RecordTypeContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TextRecordRow>(b =>
        {
            b.ToTable("spike_text");
            b.HasKey(r => new { r.Scope, r.EventId });
            b.Property(r => r.Scope).HasMaxLength(64);
            b.Property(r => r.EventId).HasMaxLength(64);
        });
        modelBuilder.Entity<BytesRecordRow>(b =>
        {
            b.ToTable("spike_bytes");
            b.HasKey(r => new { r.Scope, r.EventId });
            b.Property(r => r.Scope).HasMaxLength(64);
            b.Property(r => r.EventId).HasMaxLength(64);
        });
    }
}

internal static class WriteSpike
{
    private static SpikeFactory Fresh(DbContextOptions<SpikeContext> options) => new(options);

    // The writer as it is, on a factory that builds its options once, over one database.
    public static async Task BaselineAsync(Output output, string label, IDbContextFactory<SpikeContext> factory, bool sqlite)
    {
        EfAuditWriter<SpikeContext> writer = new(factory, new EfAuditWriterOptions { WriterId = "ef:spike" });
        AuditReceiptStatus expected = sqlite ? AuditReceiptStatus.Committed : AuditReceiptStatus.Accepted;
        Web3AuditEvent[] events = Events(1, 2000, label + "-w");
        Sample write = await Harness.MeasureAsync(async i =>
        {
            AuditReceipt receipt = await writer.WriteAsync(events[i], CancellationToken.None);
            if (receipt.Status != expected || receipt.Reason != AuditReceiptReason.Retained)
            {
                throw new InvalidOperationException("unexpected receipt " + receipt.Status);
            }
        }, 100, 5, 100);
        output.Line($"baseline provider={label} op=ef_write_{expected} {write}");

        // The same event again: the insert fails on the key and the one resolution read finds the row.
        Sample retry = await Harness.MeasureAsync(async i =>
        {
            AuditReceipt receipt = await writer.WriteAsync(events[i % 50], CancellationToken.None);
            if (receipt.Reason != AuditReceiptReason.DuplicateRetry)
            {
                throw new InvalidOperationException("unexpected reason " + receipt.Reason);
            }
        }, 20, 3, 50);
        output.Line($"baseline provider={label} op=ef_duplicate_retry {retry}");

        string scope = "tenant-a";
        Sample resolution = await Harness.MeasureAsync(async i =>
        {
            await using SpikeContext read = factory.CreateDbContext();
            string eventId = events[i % 500].EventId;
            string? stored = await read.Set<Web3AuditRecord>().AsNoTracking().Where(r => r.Scope == scope && r.EventId == eventId).Select(r => r.Record).FirstOrDefaultAsync();
            ArgumentNullException.ThrowIfNull(stored);
        }, 100, 5, 100);
        output.Line($"baseline provider={label} op=resolution_read {resolution}");

        Sample point = await Harness.MeasureAsync(async i =>
        {
            await using SpikeContext read = factory.CreateDbContext();
            string eventId = events[i % 500].EventId;
            Web3AuditRecord? row = await read.Set<Web3AuditRecord>().AsNoTracking().FirstOrDefaultAsync(r => r.Scope == scope && r.EventId == eventId);
            ArgumentNullException.ThrowIfNull(row);
        }, 100, 5, 100);
        output.Line($"baseline provider={label} op=naive_point_entity {point}");

        // Enough rows for the largest page.
        await SpikeData.SeedAsync(factory, 1000);
        foreach (int size in new[] { 50, 1000 })
        {
            long from = events[0].ObservedAt.ToUnixTimeMilliseconds();
            Sample page = await Harness.MeasureAsync(async _ =>
            {
                await using SpikeContext read = factory.CreateDbContext();
                List<Web3AuditRecord> rows = await read.Set<Web3AuditRecord>().AsNoTracking()
                    .Where(r => r.Scope == scope && r.ObservedAtUnixMilliseconds >= from)
                    .OrderBy(r => r.ObservedAtUnixMilliseconds).ThenBy(r => r.EventId).Take(size).ToListAsync();
                if (rows.Count != size)
                {
                    throw new InvalidOperationException("short page " + rows.Count);
                }
            }, 30, 5, size == 1000 ? 20 : 100);
            output.Line($"baseline provider={label} op=naive_page_entity rows={size} {page}");
        }
    }

    private static Web3AuditEvent[] Events(int start, int count, string prefix)
    {
        Web3AuditEvent[] events = new Web3AuditEvent[count];
        for (int i = 0; i < count; i++)
        {
            events[i] = SpikeData.Event(start + i, "tenant-a", prefix);
            _ = events[i].ContentFingerprint; // the size and fingerprint pass is not part of the write
        }

        return events;
    }

    private const string SettingsSql = "SELECT current_setting('synchronous_commit', true), current_setting('fsync', true), current_setting('full_page_writes', true)";

    private const string InsertSql =
        "INSERT INTO web3_audit_events (scope, event_id, producer, operation_id, item_ordinal, attempt_id, kind, observed_at_ms, parent_event_id, "
        + "disposition, outcome, action_withheld, content_fingerprint, schema_version, record) "
        + "VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7, @p8, @p9, @p10, @p11, @p12, @p13, @p14)";

    private static async Task<bool> SettingsAreDurableAsync(DbConnection connection, DbTransaction? transaction)
    {
        await using DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = SettingsSql;
        command.CommandTimeout = 5;
        await using DbDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow);
        await reader.ReadAsync();
        return reader.GetString(0) != "off" && reader.GetString(1) == "on" && reader.GetString(2) == "on";
    }

    private static async Task RawInsertAsync(SpikeContext db, Web3AuditRecord row, bool returning)
    {
        await db.Database.OpenConnectionAsync();
        await using DbCommand command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = returning ? InsertSql + " RETURNING current_setting('synchronous_commit', true), current_setting('fsync', true), current_setting('full_page_writes', true)" : InsertSql;
        command.CommandTimeout = 5;
        object?[] values = [row.Scope, row.EventId, row.Producer, row.OperationId, row.ItemOrdinal, row.AttemptId, row.Kind, row.ObservedAtUnixMilliseconds, row.ParentEventId, row.Disposition, row.Outcome, row.ActionWithheld, row.ContentFingerprint, row.SchemaVersion, row.Record];
        for (int i = 0; i < values.Length; i++)
        {
            Shapes.Bind(command, "@p" + i.ToString(CultureInfo.InvariantCulture), values[i] ?? DBNull.Value);
        }

        if (returning)
        {
            await using DbDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow);
            await reader.ReadAsync();
            _ = reader.GetString(0) != "off" && reader.GetString(1) == "on" && reader.GetString(2) == "on";
        }
        else
        {
            await command.ExecuteNonQueryAsync();
        }
    }

    // Each shape writes one new event through a clean context on a warm pool. The shapes are interleaved in rounds so that drift on a
    // shared machine falls on all of them.
    public static async Task DurabilityShapesAsync(Output output, IDbContextFactory<SpikeContext> factory)
    {
        string[] shapes = ["no_check", "check_before_save", "check_in_transaction", "raw_insert", "raw_insert_returning"];
        const int Rounds = 6, PerRound = 100;
        Dictionary<string, List<double>> times = shapes.ToDictionary(s => s, _ => new List<double>());
        Dictionary<string, List<long>> bytes = shapes.ToDictionary(s => s, _ => new List<long>());
        int n = 0;
        for (int round = -1; round < Rounds; round++)
        {
            foreach (string shape in round % 2 == 0 ? shapes : shapes.Reverse())
            {
                Web3AuditEvent[] events = Events(n += PerRound, PerRound, "dur-" + shape);
                double[] elapsed = new double[PerRound];
                GC.Collect();
                long before = GC.GetTotalAllocatedBytes(precise: true);
                for (int i = 0; i < PerRound; i++)
                {
                    long start = Stopwatch.GetTimestamp();
                    await using SpikeContext db = factory.CreateDbContext();
                    db.StageWeb3Audit(events[i]);
                    switch (shape)
                    {
                        case "no_check":
                            await db.SaveChangesAsync();
                            break;
                        case "check_before_save":
                            await db.Database.OpenConnectionAsync();
                            await SettingsAreDurableAsync(db.Database.GetDbConnection(), null);
                            await db.SaveChangesAsync();
                            break;
                        case "check_in_transaction":
                            await using (IDbContextTransaction transaction = await db.Database.BeginTransactionAsync())
                            {
                                await SettingsAreDurableAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction());
                                await db.SaveChangesAsync();
                                await transaction.CommitAsync();
                            }

                            break;
                        default:
                            Web3AuditRecord row = db.ChangeTracker.Entries<Web3AuditRecord>().Single().Entity;
                            await RawInsertAsync(db, row, shape == "raw_insert_returning");
                            break;
                    }

                    elapsed[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                }

                if (round >= 0) // the first round warms up
                {
                    bytes[shape].Add((GC.GetTotalAllocatedBytes(precise: true) - before) / PerRound);
                    times[shape].AddRange(elapsed);
                }
            }
        }

        foreach (string shape in shapes)
        {
            Sample sample = Harness.Summarise([.. bytes[shape]], [.. times[shape]]);
            output.Line($"durability provider=postgres shape={shape} {sample}");
        }
    }

    // text against bytea for the record column: a write as the writer would build it (the bytes, then the string for text), a read of
    // the record by key and the comparison the resolution read makes.
    public static async Task RecordTypeAsync(Output output, string label, DbContextOptions<RecordTypeContext> options)
    {
        await using (RecordTypeContext db = new(options))
        {
            IRelationalDatabaseCreator creator = db.GetService<IRelationalDatabaseCreator>();
            await creator.CreateTablesAsync();
        }

        byte[] canonical;
        {
            using SpikeContext db = new(new DbContextOptionsBuilder<SpikeContext>().UseSqlite("Data Source=:memory:").Options);
            db.StageWeb3Audit(SpikeData.Event(1));
            canonical = Encoding.UTF8.GetBytes(db.ChangeTracker.Entries<Web3AuditRecord>().Single().Entity.Record);
        }

        output.Line($"record_type provider={label} record_bytes={canonical.Length}");
        for (int round = 0; round < 3; round++)
        {
            foreach (bool asBytes in round % 2 == 0 ? new[] { false, true } : new[] { true, false })
            {
                string type = asBytes ? "bytea" : "text";
                string prefix = $"r{round}-";
                Sample write = await Harness.MeasureAsync(async i =>
                {
                    await using RecordTypeContext db = new(options);
                    byte[] bytes = canonical.AsSpan().ToArray();
                    if (asBytes)
                    {
                        db.Add(new BytesRecordRow { Scope = "tenant-a", EventId = prefix + i.ToString(CultureInfo.InvariantCulture), Record = bytes });
                    }
                    else
                    {
                        db.Add(new TextRecordRow { Scope = "tenant-a", EventId = prefix + i.ToString(CultureInfo.InvariantCulture), Record = Encoding.UTF8.GetString(bytes) });
                    }

                    await db.SaveChangesAsync();
                }, 50, 5, 60);
                output.Line($"record_type provider={label} round={round} type={type} op=write {write}");

                string expectedText = Encoding.UTF8.GetString(canonical);
                Sample read = await Harness.MeasureAsync(async i =>
                {
                    await using RecordTypeContext db = new(options);
                    string id = prefix + (i % 300).ToString(CultureInfo.InvariantCulture);
                    bool equal = asBytes
                        ? (await db.Set<BytesRecordRow>().AsNoTracking().Where(r => r.Scope == "tenant-a" && r.EventId == id).Select(r => r.Record).FirstOrDefaultAsync()).AsSpan().SequenceEqual(canonical)
                        : string.Equals(await db.Set<TextRecordRow>().AsNoTracking().Where(r => r.Scope == "tenant-a" && r.EventId == id).Select(r => r.Record).FirstOrDefaultAsync(), expectedText, StringComparison.Ordinal);
                    if (!equal)
                    {
                        throw new InvalidOperationException("record differs");
                    }
                }, 100, 5, 100);
                output.Line($"record_type provider={label} round={round} type={type} op=read_compare {read}");
            }
        }
    }

    // Compiled against uncompiled queries, context pooling, a raw command and automatic preparation, for a point lookup and a page.
    public static async Task TechniquesAsync(Output output, string label, IDbContextFactory<SpikeContext> fresh, IDbContextFactory<SpikeContext> pooled, IDbContextFactory<SpikeContext>? prepared)
    {
        long from = SpikeData.Base.ToUnixTimeMilliseconds();
        long to = from + 1_000_000;
        string scope = "tenant-a";

        List<(string Name, Func<int, Task> Op)> cases =
        [
            ("point_ef_linq", i => PointLinqAsync(fresh, scope, Id(i))),
            ("point_ef_compiled", i => PointCompiledAsync(fresh, scope, Id(i))),
            ("point_ef_compiled_pooled", i => PointCompiledAsync(pooled, scope, Id(i))),
            ("point_raw", i => PointRawAsync(fresh, scope, Id(i))),
            ("point_raw_pooled", i => PointRawAsync(pooled, scope, Id(i))),
            ("context_only_and_open", async _ => { await using SpikeContext db = fresh.CreateDbContext(); await db.Database.OpenConnectionAsync(); }),
            ("context_only_and_open_pooled", async _ => { await using SpikeContext db = pooled.CreateDbContext(); await db.Database.OpenConnectionAsync(); }),
        ];
        if (prepared is not null)
        {
            cases.Add(("point_raw_prepared", i => PointRawAsync(prepared, scope, Id(i))));
            cases.Add(("point_ef_compiled_prepared", i => PointCompiledAsync(prepared, scope, Id(i))));
            cases.Add(("page50_raw_prepared", _ => Shapes.RawStringsAsync(prepared, scope, from, to, 50, charInterning: true, reuseScope: true)));
            cases.Add(("page50_ef_compiled_prepared", _ => Shapes.EfCompiledAsync(prepared, scope, from, to, 50)));
        }

        for (int round = 0; round < 2; round++)
        {
            foreach ((string name, Func<int, Task> op) in round % 2 == 0 ? cases : Enumerable.Reverse(cases))
            {
                Sample sample = await Harness.MeasureAsync(op, 200, 5, 200);
                output.Line($"technique provider={label} round={round} case={name} {sample}");
            }
        }

        static string Id(int i) => "evt-" + (i % 1000).ToString("D8", CultureInfo.InvariantCulture);
    }

    private static readonly Func<SpikeContext, string, string, Task<EfRow>> CompiledPoint =
        EF.CompileAsyncQuery((SpikeContext db, string scope, string eventId) => db.Set<Web3AuditRecord>().AsNoTracking()
            .Where(r => r.Scope == scope && r.EventId == eventId)
            .Select(r => new EfRow(r.Scope, r.EventId, r.Producer, r.OperationId, r.ItemOrdinal, r.AttemptId, r.Kind, r.ObservedAtUnixMilliseconds,
                r.ParentEventId, r.Disposition, r.Outcome, r.ActionWithheld, r.ContentFingerprint))
            .FirstOrDefault());

    private static async Task PointCompiledAsync(IDbContextFactory<SpikeContext> factory, string scope, string id)
    {
        await using SpikeContext db = factory.CreateDbContext();
        EfRow row = await CompiledPoint(db, scope, id);
        ArgumentNullException.ThrowIfNull(row.EventId);
    }

    private static async Task PointLinqAsync(IDbContextFactory<SpikeContext> factory, string scope, string id)
    {
        await using SpikeContext db = factory.CreateDbContext();
        EfRow row = await db.Set<Web3AuditRecord>().AsNoTracking().Where(r => r.Scope == scope && r.EventId == id)
            .Select(r => new EfRow(r.Scope, r.EventId, r.Producer, r.OperationId, r.ItemOrdinal, r.AttemptId, r.Kind, r.ObservedAtUnixMilliseconds,
                r.ParentEventId, r.Disposition, r.Outcome, r.ActionWithheld, r.ContentFingerprint))
            .FirstOrDefaultAsync();
        ArgumentNullException.ThrowIfNull(row.EventId);
    }

    private static async Task PointRawAsync(IDbContextFactory<SpikeContext> factory, string scope, string id)
    {
        await using SpikeContext db = factory.CreateDbContext();
        await db.Database.OpenConnectionAsync();
        await using DbCommand command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT scope, event_id, producer, operation_id, item_ordinal, attempt_id, kind, observed_at_ms, parent_event_id, disposition, outcome, action_withheld, content_fingerprint FROM web3_audit_events WHERE scope = @s AND event_id = @e";
        command.CommandTimeout = 5;
        Shapes.Bind(command, "@s", scope);
        Shapes.Bind(command, "@e", id);
        await using DbDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        if (!await reader.ReadAsync())
        {
            throw new InvalidOperationException("no row");
        }

        _ = (reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4), reader.GetString(5), reader.GetString(6), reader.GetInt64(7),
            reader.IsDBNull(8) ? null : reader.GetString(8), reader.IsDBNull(9) ? null : reader.GetString(9), reader.IsDBNull(10) ? null : reader.GetString(10), reader.GetBoolean(11), reader.GetString(12));
    }

    // In-process costs: the timeout token sources, a receipt and its completed task, building an event from its parts and the ordinal
    // scope check.
    public static async Task InProcessAsync(Output output)
    {
        using CancellationTokenSource caller = new();
        await Micro(output, "timeout_source", _ => { using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5)); GC.KeepAlive(timeout); });
        await Micro(output, "timeout_source_linked", _ =>
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(caller.Token, timeout.Token);
            GC.KeepAlive(linked);
        });
        Web3AuditEvent entry = SpikeData.Event(1);
        _ = entry.ContentFingerprint;
        await Micro(output, "receipt_only", _ => GC.KeepAlive(new AuditReceipt(AuditReceiptStatus.Accepted, AuditReceiptReason.Retained, "ef:spike", entry)));
        await Micro(output, "receipt_and_completed_task", _ => GC.KeepAlive(Task.FromResult(new AuditReceipt(AuditReceiptStatus.Accepted, AuditReceiptReason.Retained, "ef:spike", entry))));
        string[] parts = ["tenant-a", "security.engine", "evt-00000001", "op-00000000", "attempt-1"];
        await Micro(output, "event_from_strings_without_the_strings", _ => GC.KeepAlive(new Web3AuditEvent(Web3AuditEventKind.Decision, parts[0], parts[1], parts[2], parts[3], 1, parts[4],
            SpikeData.Base, disposition: AuditDisposition.Deny, findingCodes: ["AMOUNT_MISMATCH", "TX-01"], gapCodes: ["PRIOR_ALLOWANCE_MISSING"], evidenceReferences: ["evidence:capture-17", "evidence:facts-12"])));
        // The floor of rebuilding a validated event from a stored record: every string is new, then the constructor validates and copies.
        await Micro(output, "event_from_fresh_strings", _ => GC.KeepAlive(new Web3AuditEvent(Web3AuditEventKind.Decision, Copy("tenant-a"), Copy("security.engine"), Copy("evt-00000001"), Copy("op-00000000"), 1, Copy("attempt-1"),
            SpikeData.Base, disposition: AuditDisposition.Deny, comparison: AuditComparison.Mismatch, actionWithheld: true, expectationLink: AuditExpectationLink.Linked,
            requestReference: Copy("req:00000001"), expectationReference: Copy("order:77"), policyReference: Copy("policy:pilot-1"), factsReference: Copy("facts:rev-12"),
            engineReference: Copy("engine:0.1"), packReference: Copy("pack:erc20"), findingCodes: [Copy("AMOUNT_MISMATCH"), Copy("TX-01")],
            gapCodes: [Copy("PRIOR_ALLOWANCE_MISSING")], evidenceReferences: [Copy("evidence:capture-17"), Copy("evidence:facts-12")])));
        static string Copy(string value) => new(value.AsSpan());

        foreach (int length in new[] { 8, 64 })
        {
            string a = new('s', length);
            string b = new(a.AsSpan());
            await Micro(output, $"ordinal_scope_check_{length}_chars", _ =>
            {
                if (!string.Equals(a, b, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException();
                }
            });
        }
    }

    private static Task Micro(Output output, string name, Action<int> op)
    {
        const int Warmup = 20_000, PerBatch = 200_000;
        for (int i = 0; i < Warmup; i++)
        {
            op(i);
        }

        long best = long.MaxValue;
        double nanoseconds = double.MaxValue;
        for (int batch = 0; batch < 7; batch++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < PerBatch; i++)
            {
                op(i);
            }

            nanoseconds = Math.Min(nanoseconds, Stopwatch.GetElapsedTime(start).TotalNanoseconds / PerBatch);
            best = Math.Min(best, (GC.GetAllocatedBytesForCurrentThread() - before) / PerBatch);
        }

        output.Line(string.Create(CultureInfo.InvariantCulture, $"in_process case={name} bytes_min={best} ns_min={nanoseconds:F1}"));
        return Task.CompletedTask;
    }

    private static readonly (string Name, string A, string B)[] Pairs =
    [
        ("ascii_case", "Acme", "acme"), ("fullwidth", "ａｃｍｅ", "acme"), ("dotted_capital_i", "İ", "i"), ("prefix", "acme", "acme2"),
    ];

    public static async Task CollationAsync(Output output, PostgresServer server, CancellationToken ct)
    {
        await server.ExecuteAsync("postgres", "CREATE DATABASE coll", ct);
        foreach (string row in await server.QueryAsync("coll", "SELECT count(*) FROM pg_collation WHERE collprovider = 'i'", ct))
        {
            output.Line("collation provider=postgres icu_collations=" + row);
        }

        output.Line("collation provider=postgres default_collation=" + (await server.QueryAsync("coll", "SELECT datcollate || ' ' || datlocprovider::text FROM pg_database WHERE datname = current_database()", ct))[0]);
        foreach ((string label, string locale) in new[] { ("nd_level1", "und-u-ks-level1"), ("nd_level2", "und-u-ks-level2"), ("nd_default", "und") })
        {
            await server.ExecuteAsync("coll", $"CREATE COLLATION {label} (provider = icu, locale = '{locale}', deterministic = false)", ct);
            foreach ((string name, string a, string b) in Pairs)
            {
                string equal = (await server.QueryAsync("coll", $"SELECT '{a}'::text = '{b}'::text COLLATE {label}", ct))[0];
                output.Line($"collation provider=postgres collation={label} locale={locale} pair={name} equated={equal}");
            }
        }

        foreach (string collation in new[] { "\"default\"", "\"C\"" })
        {
            string order = (await server.QueryAsync("coll", $"SELECT string_agg(v, ',' ORDER BY v COLLATE {collation}) FROM (VALUES ('B1'), ('a1'), ('_x'), ('10'), ('9')) t(v)", ct))[0];
            output.Line($"collation provider=postgres order collation={collation} result={order}");
            foreach ((string name, string a, string b) in Pairs)
            {
                output.Line($"collation provider=postgres collation={collation} pair={name} equated={(await server.QueryAsync("coll", $"SELECT '{a}'::text = '{b}'::text COLLATE {collation}", ct))[0]}");
            }
        }

        await server.ExecuteAsync("postgres", "DROP DATABASE coll WITH (FORCE)", ct);

        await using SqliteConnection sqlite = new("Data Source=:memory:");
        await sqlite.OpenAsync(ct);
        foreach ((string name, string a, string b) in Pairs)
        {
            await using SqliteCommand command = sqlite.CreateCommand();
            command.CommandText = "SELECT $a = $b COLLATE NOCASE";
            command.Parameters.AddWithValue("$a", a);
            command.Parameters.AddWithValue("$b", b);
            output.Line($"collation provider=sqlite collation=NOCASE pair={name} equated={await command.ExecuteScalarAsync(ct)}");
        }
    }
}
