// Spike code (see Harness.cs): the proposed read shape for the three queries on both providers. Each call checks admission, creates the
// linked timeout sources, takes a context from the factory, opens the connection, binds a command, reads one row more than the page and
// keeps identifiers as UTF-8 in one pooled buffer. PostgreSQL copies the bytes with GetBytes; SQLite reads strings and encodes them,
// because its byte accessors allocate far more (the accessor scenario below).
using System.Buffers;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EccentricWare.Web3.Auditing.Benchmarks.Spikes;

internal enum Query
{
    Point,
    ByOperation,
    TimePage,
}

internal static class ProposedShape
{
    private const string Columns =
        "SELECT scope, event_id, producer, operation_id, item_ordinal, attempt_id, kind, observed_at_ms, parent_event_id, disposition, "
        + "outcome, action_withheld, content_fingerprint FROM web3_audit_events WHERE scope = @s AND ";

    private const string PointSql = Columns + "event_id = @e";
    private const string ByOperationSql = Columns + "operation_id = @o AND (item_ordinal, event_id) > (@c, @i) ORDER BY item_ordinal, event_id LIMIT @n";
    private const string TimeSql = Columns + "observed_at_ms >= @f AND observed_at_ms < @t AND (observed_at_ms, event_id) > (@c, @i) ORDER BY observed_at_ms, event_id LIMIT @n";

    private static int _inFlight;

    public static async Task<int> ReadAsync(IDbContextFactory<SpikeContext> factory, Query query, string scope, int take, bool postgres, CancellationToken caller)
    {
        if (Interlocked.Increment(ref _inFlight) > 1_000)
        {
            throw new InvalidOperationException("saturated");
        }

        try
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(caller, timeout.Token);
            CancellationToken ct = linked.Token;
            await using SpikeContext db = await factory.CreateDbContextAsync(ct);
            await db.Database.OpenConnectionAsync(ct);
            await using DbCommand command = db.Database.GetDbConnection().CreateCommand();
            command.CommandTimeout = 5;
            Shapes.Bind(command, "@s", scope);
            string? filter = null;
            int filterOrdinal = 0;
            long from = SpikeData.Base.ToUnixTimeMilliseconds();
            switch (query)
            {
                case Query.Point:
                    command.CommandText = PointSql;
                    filter = "evt-00000123";
                    filterOrdinal = 1;
                    Shapes.Bind(command, "@e", filter);
                    break;
                case Query.ByOperation:
                    command.CommandText = ByOperationSql;
                    filter = "op-big";
                    filterOrdinal = 3;
                    Shapes.Bind(command, "@o", filter);
                    Shapes.Bind(command, "@c", 0);
                    Shapes.Bind(command, "@i", string.Empty);
                    Shapes.Bind(command, "@n", take + 1);
                    break;
                default:
                    command.CommandText = TimeSql;
                    Shapes.Bind(command, "@f", from);
                    Shapes.Bind(command, "@t", from + 1_000_000_000);
                    Shapes.Bind(command, "@c", from);
                    Shapes.Bind(command, "@i", string.Empty);
                    Shapes.Bind(command, "@n", take + 1);
                    break;
            }

            await using DbDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
            return await FillAsync(reader, scope, filter, filterOrdinal, take, postgres, ct);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    private static async Task<int> FillAsync(DbDataReader reader, string scope, string? filter, int filterOrdinal, int take, bool postgres, CancellationToken ct)
    {
        byte[] wanted = ArrayPool<byte>.Shared.Rent(256);
        int scopeLength = Encoding.UTF8.GetBytes(scope, wanted);
        int filterLength = filter is null ? 0 : Encoding.UTF8.GetBytes(filter, wanted.AsSpan(128));
        byte[] name = ArrayPool<byte>.Shared.Rent(64);
        byte[] bytes = ArrayPool<byte>.Shared.Rent(take * 512);
        BufferRow[] rows = ArrayPool<BufferRow>.Shared.Rent(take);
        int count = 0, at = 0;
        bool more = false;

        int Text(int ordinal)
        {
            int start = at;
            at += postgres ? (int)reader.GetBytes(ordinal, 0, bytes, at, 256) : Encoding.UTF8.GetBytes(reader.GetString(ordinal), bytes.AsSpan(at));
            return start;
        }

        ReadOnlySpan<byte> Name(int ordinal) => name.AsSpan(0, postgres ? (int)reader.GetBytes(ordinal, 0, name, 0, name.Length) : Encoding.UTF8.GetBytes(reader.GetString(ordinal), name));

        while (await reader.ReadAsync(ct))
        {
            if (count == take)
            {
                more = true;
                break;
            }

            // Every filter column is compared ordinally; the requested value is what the page hands out.
            int scopeAt = at;
            Text(0);
            if (!bytes.AsSpan(scopeAt, at - scopeAt).SequenceEqual(wanted.AsSpan(0, scopeLength)))
            {
                throw new InvalidOperationException("isolation");
            }

            int eventId = Text(1);
            int producer = Text(2);
            int operationAt = Text(3);
            int item = reader.GetInt32(4);
            int attempt = Text(5);
            if (filter is not null)
            {
                int start = filterOrdinal == 1 ? eventId : operationAt;
                int end = filterOrdinal == 1 ? producer : attempt;
                if (!bytes.AsSpan(start, end - start).SequenceEqual(wanted.AsSpan(128, filterLength)))
                {
                    throw new InvalidOperationException("isolation");
                }
            }

            Web3AuditEventKind kind = Shapes.KindOf(Name(6));
            long observed = reader.GetInt64(7);
            int parent = await reader.IsDBNullAsync(8, ct) ? -1 : Text(8);
            AuditDisposition disposition = await reader.IsDBNullAsync(9, ct) ? AuditDisposition.None : Shapes.DispositionOf(Name(9));
            AuditObservedOutcome outcome = await reader.IsDBNullAsync(10, ct) ? AuditObservedOutcome.None : Shapes.OutcomeOf(Name(10));
            bool withheld = reader.GetBoolean(11);
            int fingerprint = Text(12);
            rows[count++] = new BufferRow(scopeAt, eventId, producer, operationAt, item, attempt, kind, observed, parent, disposition, outcome, withheld, fingerprint, at);
        }

        GC.KeepAlive(more);
        ArrayPool<BufferRow>.Shared.Return(rows, clearArray: true);
        ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
        ArrayPool<byte>.Shared.Return(name, clearArray: true);
        ArrayPool<byte>.Shared.Return(wanted, clearArray: true);
        return count;
    }

    // 5,000 events in the scope (ten per operation) and one operation of 2,000 events whose item ordinals tie in thirds.
    private static async Task SeedAsync(IDbContextFactory<SpikeContext> factory)
    {
        await SpikeData.SeedAsync(factory, 5000);
        for (int start = 0; start < 2000; start += 500)
        {
            await using SpikeContext db = factory.CreateDbContext();
            for (int i = start; i < start + 500; i++)
            {
                db.StageWeb3Audit(new Web3AuditEvent(Web3AuditEventKind.Decision, "tenant-a", "security.engine", $"big-{i:D8}", "op-big", i % 3, "attempt-1",
                    SpikeData.Base.AddMilliseconds(5000 + i), disposition: AuditDisposition.Deny, actionWithheld: true));
            }

            await db.SaveChangesAsync();
        }
    }

    public static async Task<SpikeContext> PrepareAsync(IDbContextFactory<SpikeContext> factory)
    {
        SpikeContext db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        await SpikeData.RestoreSpikeIndexesAsync(db);
        await db.Database.ExecuteSqlRawAsync("DROP INDEX ix_web3_audit_events_scope_operation_item");
        await db.Database.ExecuteSqlRawAsync("CREATE INDEX ix_op ON web3_audit_events (scope, operation_id, item_ordinal, event_id)");
        await db.Database.ExecuteSqlRawAsync("CREATE INDEX ix_time ON web3_audit_events (scope, observed_at_ms, event_id)");
        await SeedAsync(factory);
        return db;
    }

    private static readonly (Query Query, int Rows)[] Cases =
    [
        (Query.Point, 1), (Query.ByOperation, 1), (Query.ByOperation, 50), (Query.ByOperation, 1000), (Query.TimePage, 1), (Query.TimePage, 50), (Query.TimePage, 1000),
    ];

    public static async Task RunAsync(Output output, string provider, IDbContextFactory<SpikeContext> fresh, IDbContextFactory<SpikeContext> pooled, int rounds, bool concurrent)
    {
        bool postgres = provider == "postgres";
        using CancellationTokenSource caller = new();
        foreach ((string factoryName, IDbContextFactory<SpikeContext> factory) in new[] { ("pooled", pooled), ("fresh", fresh) })
        {
            foreach ((Query query, int size) in Cases)
            {
                async Task Call(int _)
                {
                    int expected = query == Query.Point ? 1 : size;
                    int read = await ReadAsync(factory, query, "tenant-a", size, postgres, caller.Token);
                    if (read != expected)
                    {
                        throw new InvalidOperationException($"{query} expected {expected}, read {read}");
                    }
                }

                for (int round = 0; round < rounds; round++)
                {
                    Sample sample = await Harness.MeasureAsync(Call, 100, 5, size == 1000 ? 30 : 150);
                    output.Line($"proposed provider={provider} factory={factoryName} query={query} rows={size} round={round} {sample}");
                    foreach (int callers in concurrent ? new[] { 1, 8 } : [1])
                    {
                        await LoadAsync(output, $"provider={provider} factory={factoryName} query={query} rows={size} round={round}", callers, Call);
                    }
                }
            }
        }
    }

    // Reads only, closed loop: process CPU per call, rate and service times with a fixed number of callers.
    private static async Task LoadAsync(Output output, string label, int callers, Func<int, Task> call)
    {
        List<double>[] times = [.. Enumerable.Range(0, callers).Select(_ => new List<double>(100_000))];
        GC.Collect();
        TimeSpan cpu = Process.GetCurrentProcess().TotalProcessorTime;
        Stopwatch wall = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, callers).Select(c => Task.Run(async () =>
        {
            while (wall.Elapsed < TimeSpan.FromSeconds(1.5))
            {
                long start = Stopwatch.GetTimestamp();
                await call(c);
                times[c].Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
            }
        })));
        double seconds = wall.Elapsed.TotalSeconds;
        double microseconds = (Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalMicroseconds;
        double[] all = [.. times.SelectMany(t => t)];
        Array.Sort(all);
        output.Line(string.Create(CultureInfo.InvariantCulture,
            $"cpu {label} callers={callers} calls={all.Length} reads_per_s={all.Length / seconds:F0} client_cpu_us_per_call={microseconds / all.Length:F0} us_p50={all[all.Length / 2]:F0} us_p99={all[(int)(all.Length * 0.99)]:F0}"));
    }

    // One EF writer write, with the factory building a context each time and with a pooled one.
    public static async Task WriterAsync(Output output, string provider, IDbContextFactory<SpikeContext> fresh, IDbContextFactory<SpikeContext> pooled)
    {
        foreach ((string name, IDbContextFactory<SpikeContext> factory) in new[] { ("fresh", fresh), ("pooled", pooled), ("pooled", pooled), ("fresh", fresh) })
        {
            EfAuditWriter<SpikeContext> writer = new(factory, new EfAuditWriterOptions { WriterId = "ef:spike" });
            string prefix = "w" + Guid.NewGuid().ToString("N")[..6].Replace('e', 'z');
            Sample sample = await Harness.MeasureAsync(async i =>
            {
                AuditReceipt receipt = await writer.WriteAsync(SpikeData.Event(i, "tenant-w", prefix), CancellationToken.None);
                if (receipt.Reason != AuditReceiptReason.Retained)
                {
                    throw new InvalidOperationException("unexpected " + receipt.Reason);
                }
            }, 100, 5, 100);
            output.Line($"writer provider={provider} factory={name} includes_event_construction=true {sample}");
        }
    }

    // What one SQLite reader accessor allocates per value, over 1,000 rows of a 12-character text column.
    public static async Task SqliteAccessorsAsync(Output output)
    {
        await using SqliteConnection connection = new("Data Source=:memory:");
        await connection.OpenAsync();
        const string Sql = "WITH RECURSIVE s(g) AS (SELECT 1 UNION ALL SELECT g + 1 FROM s WHERE g < 1000) SELECT printf('evt-%08d', g) FROM s";
        char[] chars = new char[128];
        byte[] bytes = new byte[128];
        (string Name, Action<SqliteDataReader>? Read)[] cases =
        [
            ("read_only", null),
            ("GetString", r => GC.KeepAlive(r.GetString(0))),
            ("GetBytes", r => r.GetBytes(0, 0, bytes, 0, bytes.Length)),
            ("GetChars", r => r.GetChars(0, 0, chars, 0, chars.Length)),
        ];
        foreach ((string name, Action<SqliteDataReader>? read) in cases)
        {
            Sample sample = await Harness.MeasureAsync(_ =>
            {
                using SqliteCommand command = connection.CreateCommand();
                command.CommandText = Sql;
                using SqliteDataReader reader = command.ExecuteReader();
                while (reader.Read())
                {
                    read?.Invoke(reader);
                }

                return Task.CompletedTask;
            }, 10, 5, 10);
            output.Line($"accessor provider=sqlite accessor={name} rows=1000 {sample}");
        }
    }
}
