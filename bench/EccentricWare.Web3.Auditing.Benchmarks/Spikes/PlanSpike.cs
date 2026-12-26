// Spike code (see Harness.cs): keyset predicate forms, index candidates and their write cost.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using EccentricWare.Web3.Auditing.Tests.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;

#pragma warning disable CA1309 // string.Compare inside an EF query is translated to SQL; there is no in-process comparison.

namespace EccentricWare.Web3.Auditing.Benchmarks.Spikes;

internal static class PlanSpike
{
    private const long T0 = 1_700_000_000_000;
    private const int Hot = 1_000_000;
    private const int Tenants = 10_000;
    private const int PerTenant = 100;
    private const int BigOperation = 50_000;

    private const string Columns = "scope, event_id, producer, operation_id, item_ordinal, attempt_id, kind, observed_at_ms, parent_event_id, disposition, outcome, action_withheld, content_fingerprint";

    // Three rows share each millisecond, so the keyset has ties. The first BigOperation rows belong to one operation; after that ten
    // rows per operation, five of them sharing each item ordinal.
    private static string PostgresLoad =>
        $"""
        INSERT INTO web3_audit_events
        SELECT 'hot', 'evt-' || lpad(g::text, 10, '0'), 'security.engine',
               CASE WHEN g <= {BigOperation} THEN 'op-big' ELSE 'op-' || (g / 10) END, ((g % 10) / 5),
               'attempt-1', 'decision', {T0} + g / 3, CASE WHEN g % 10 = 0 THEN 'evt-' || lpad((g - 1)::text, 10, '0') END,
               'deny', NULL, true, '0123456789abcdef', 1, repeat('x', 560)
        FROM generate_series(1, {Hot}) g;
        INSERT INTO web3_audit_events
        SELECT 't-' || t, 'evt-' || lpad(g::text, 10, '0'), 'security.engine', 'op-' || (g / 10), ((g % 10) / 5),
               'attempt-1', 'decision', {T0} + g, CASE WHEN g % 10 = 0 THEN 'evt-' || lpad((g - 1)::text, 10, '0') END,
               'deny', NULL, true, '0123456789abcdef', 1, repeat('x', 560)
        FROM generate_series(1, {PerTenant}) g, generate_series(1, {Tenants}) t ORDER BY g, t;
        """;

    private const string IndexOpExtended = "CREATE INDEX ix_op ON web3_audit_events (scope, operation_id, item_ordinal, event_id)";
    private const string IndexOpToday = "CREATE INDEX ix_op ON web3_audit_events (scope, operation_id, item_ordinal)";
    private const string IndexTime = "CREATE INDEX ix_time ON web3_audit_events (scope, observed_at_ms, event_id)";
    private const string IndexParent = "CREATE INDEX ix_parent ON web3_audit_events (scope, parent_event_id, observed_at_ms, event_id) WHERE parent_event_id IS NOT NULL";
    private const string IndexCover = "CREATE INDEX ix_time ON web3_audit_events (scope, observed_at_ms, event_id) INCLUDE (producer, operation_id, item_ordinal, attempt_id, kind, parent_event_id, disposition, outcome, action_withheld, content_fingerprint)";
    private const string IndexBrin = "CREATE INDEX ix_brin ON web3_audit_events USING brin (observed_at_ms)";

    // The three forms of "rows after this position" for the time page, and the matching by-operation forms.
    private static string TimeForm(int form) => form switch
    {
        0 => "observed_at_ms >= @f AND observed_at_ms < @t",
        1 => "observed_at_ms >= @f AND observed_at_ms < @t AND (observed_at_ms > @c OR (observed_at_ms = @c AND event_id > @i))",
        2 => "observed_at_ms >= @f AND observed_at_ms < @t AND observed_at_ms >= @c AND (observed_at_ms > @c OR (observed_at_ms = @c AND event_id > @i))",
        _ => "observed_at_ms >= @f AND observed_at_ms < @t AND (observed_at_ms, event_id) > (@c, @i)",
    };

    private static string OperationForm(int form) => form switch
    {
        0 => "true",
        1 => "(item_ordinal > @c OR (item_ordinal = @c AND event_id > @i))",
        2 => "item_ordinal >= @c AND (item_ordinal > @c OR (item_ordinal = @c AND event_id > @i))",
        _ => "(item_ordinal, event_id) > (@c, @i)",
    };

    private static string TimeSql(int form, string columns = Columns) =>
        $"SELECT {columns} FROM web3_audit_events WHERE scope = @s AND {TimeForm(form)} ORDER BY observed_at_ms, event_id LIMIT 51";

    private static string OperationSql(int form) =>
        $"SELECT {Columns} FROM web3_audit_events WHERE scope = @s AND operation_id = @o AND {OperationForm(form)} ORDER BY item_ordinal, event_id LIMIT 51";

    // Positions in the hot scope: none, the middle of the range and near its end.
    private static IEnumerable<(string Position, int Row)> Positions() => [("first", 0), ("middle", Hot / 2), ("near_end", Hot - 30)];

    private static (string, object)[] TimeArgs(int row) =>
        [("s", "hot"), ("f", T0), ("t", T0 + Hot), ("c", T0 + (row / 3)), ("i", "evt-" + row.ToString("D10", CultureInfo.InvariantCulture))];

    public static async Task PostgresAsync(Output output, PostgresServer server, CancellationToken ct)
    {
        await server.ExecuteAsync("postgres", "CREATE DATABASE plans", ct);
        DbContextOptions<SpikeContext> options = SpikeData.Postgres(server.ConnectionString("plans"));
        await using (SpikeContext db = new(options))
        {
            await db.Database.EnsureCreatedAsync(ct);
            await SpikeData.RestoreSpikeIndexesAsync(db, ct);
            string id = "evt-1";
            output.Line("provider=postgres ef_sql string.Compare: " + Flat(db.Set<EntityFrameworkCore.Web3AuditRecord>().Where(r => r.Scope == "hot" && string.Compare(r.EventId, id) > 0).Select(r => r.EventId).ToQueryString()));
            output.Line("provider=postgres ef_sql CompareTo: " + Flat(db.Set<EntityFrameworkCore.Web3AuditRecord>().Where(r => r.Scope == "hot" && r.EventId.CompareTo(id) > 0).Select(r => r.EventId).ToQueryString()));
        }

        await server.ExecuteAsync("plans", "DROP INDEX ix_web3_audit_events_scope_operation_item", ct);
        Stopwatch load = Stopwatch.StartNew();
        await server.ExecuteAsync("plans", PostgresLoad, ct, 3600);
        output.Line($"provider=postgres loaded_rows={Hot + (Tenants * PerTenant)} hot_scope_rows={Hot} load_seconds={load.Elapsed.TotalSeconds:F0}");

        // By operation with the index as it is today, then extended.
        await server.ExecuteAsync("plans", IndexOpToday, ct);
        await server.ExecuteAsync("plans", "VACUUM ANALYZE web3_audit_events", ct);
        await ExplainAsync(output, server, "by_operation index=today form=0 position=first", OperationSql(0), ct, ("s", "hot"), ("o", "op-big"));
        await server.ExecuteAsync("plans", "DROP INDEX ix_op", ct);
        await server.ExecuteAsync("plans", IndexOpExtended, ct);
        await server.ExecuteAsync("plans", IndexTime, ct);
        await server.ExecuteAsync("plans", IndexParent, ct);
        await server.ExecuteAsync("plans", "VACUUM ANALYZE web3_audit_events", ct);
        await SizesAsync(output, server, "plans", ct);

        for (int form = 1; form <= 3; form++)
        {
            foreach ((string position, int row) in Positions())
            {
                await ExplainAsync(output, server, $"time index=extended form={form} position={position}", TimeSql(form), ct, TimeArgs(row));
            }

            foreach ((string position, int item) in new[] { ("middle", 25_000), ("near_end", BigOperation - 30) })
            {
                await ExplainAsync(output, server, $"by_operation index=extended form={form} position={position}", OperationSql(form), ct,
                    ("s", "hot"), ("o", "op-big"), ("c", (item % 10) / 5), ("i", "evt-" + item.ToString("D10", CultureInfo.InvariantCulture)));
            }
        }

        await ExplainAsync(output, server, "time form=0 position=first", TimeSql(0), ct, ("s", "hot"), ("f", T0), ("t", T0 + Hot));
        await ExplainAsync(output, server, "time small_tenant form=0", TimeSql(0), ct, ("s", "t-77"), ("f", T0), ("t", T0 + Hot));
        await ExplainAsync(output, server, "by_operation form=0 position=first", OperationSql(0), ct, ("s", "hot"), ("o", "op-big"));
        await ExplainAsync(output, server, "point", $"SELECT {Columns} FROM web3_audit_events WHERE scope = @s AND event_id = @i", ct, ("s", "hot"), ("i", "evt-0000500000"));
        await ExplainAsync(output, server, "by_parent", $"SELECT {Columns} FROM web3_audit_events WHERE scope = @s AND parent_event_id = @p ORDER BY observed_at_ms, event_id LIMIT 51", ct, ("s", "hot"), ("p", "evt-0000499999"));
        await GenericPlansAsync(output, server, ct);
        await LatencyAsync(output, server, "index=plain", ct);

        await server.ExecuteAsync("plans", "DROP INDEX ix_time", ct);
        await server.ExecuteAsync("plans", IndexCover, ct);
        await server.ExecuteAsync("plans", "VACUUM ANALYZE web3_audit_events", ct);
        await ExplainAsync(output, server, "time index=include form=3 position=middle", TimeSql(3), ct, TimeArgs(Hot / 2));
        await SizesAsync(output, server, "plans", ct);
        await LatencyAsync(output, server, "index=include", ct);

        await server.ExecuteAsync("plans", "DROP INDEX ix_time", ct);
        await server.ExecuteAsync("plans", IndexBrin, ct);
        await server.ExecuteAsync("plans", "VACUUM ANALYZE web3_audit_events", ct);
        await ExplainAsync(output, server, "time index=brin_only form=3 position=middle", TimeSql(3), ct, TimeArgs(Hot / 2));
        await server.ExecuteAsync("postgres", "DROP DATABASE plans WITH (FORCE)", ct);
    }

    private static async Task GenericPlansAsync(Output output, PostgresServer server, CancellationToken ct)
    {
        string sql = TimeSql(3).Replace("@s", "$1").Replace("@f", "$2").Replace("@t", "$3").Replace("@c", "$4").Replace("@i", "$5");
        await using NpgsqlConnection connection = new(server.ConnectionString("plans", b => b.Pooling = false));
        await connection.OpenAsync(ct);
        foreach (string statement in new[] { $"PREPARE page(text, bigint, bigint, bigint, text) AS {sql}", "SET plan_cache_mode = force_generic_plan" })
        {
            await using NpgsqlCommand setup = new(statement, connection);
            await setup.ExecuteNonQueryAsync(ct);
        }

        await using NpgsqlCommand explain = new($"EXPLAIN (FORMAT JSON) EXECUTE page('hot', {T0}, {T0 + Hot}, {T0 + 1000}, 'evt-0000003000')", connection);
        output.Line("provider=postgres generic_plan time form=3: " + Summarise((string)(await explain.ExecuteScalarAsync(ct))!));
    }

    // Client round trip of one page of 51 rows on a warm pooled connection, per form and position.
    private static async Task LatencyAsync(Output output, PostgresServer server, string label, CancellationToken ct)
    {
        await using NpgsqlDataSource source = NpgsqlDataSource.Create(server.ConnectionString("plans"));
        foreach (int form in new[] { 1, 2, 3 })
        {
            foreach ((string position, int row) in Positions().Skip(1))
            {
                Sample sample = await Harness.MeasureAsync(async _ =>
                {
                    await using NpgsqlCommand command = source.CreateCommand(TimeSql(form));
                    foreach ((string name, object value) in TimeArgs(row))
                    {
                        command.Parameters.AddWithValue(name, value);
                    }

                    await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct))
                    {
                    }
                }, 20, 3, 60);
                output.Line($"provider=postgres latency time {label} form={form} position={position} {sample}");
            }
        }
    }

    private static async Task SizesAsync(Output output, PostgresServer server, string database, CancellationToken ct)
    {
        foreach (string row in await server.QueryAsync(database, "SELECT indexrelname, pg_relation_size(indexrelid) FROM pg_stat_user_indexes ORDER BY indexrelname", ct))
        {
            output.Line("provider=postgres index_bytes " + row);
        }

        output.Line("provider=postgres table_bytes " + (await server.QueryAsync(database, "SELECT pg_table_size('web3_audit_events')", ct))[0]);
    }

    private static async Task ExplainAsync(Output output, PostgresServer server, string label, string sql, CancellationToken ct, params (string Name, object Value)[] args)
    {
        await using NpgsqlConnection connection = new(server.ConnectionString("plans", b => b.Pooling = false));
        await connection.OpenAsync(ct);

        // Run twice: the second plan is over warm buffers.
        string json = "";
        for (int i = 0; i < 2; i++)
        {
            await using NpgsqlCommand command = new("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + sql, connection);
            foreach ((string name, object value) in args)
            {
                command.Parameters.AddWithValue(name, value);
            }

            json = (string)(await command.ExecuteScalarAsync(ct))!;
        }

        output.Line($"provider=postgres explain {label}: {Summarise(json)}");
    }

    private static string Summarise(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement[0].GetProperty("Plan");
        StringBuilder text = new();
        Walk(root, text);
        if (root.TryGetProperty("Shared Hit Blocks", out JsonElement hit))
        {
            text.Append(CultureInfo.InvariantCulture, $" | buffers={hit.GetInt64() + root.GetProperty("Shared Read Blocks").GetInt64()}");
        }

        if (document.RootElement[0].TryGetProperty("Execution Time", out JsonElement time))
        {
            text.Append(CultureInfo.InvariantCulture, $" exec_ms={time.GetDouble():F3}");
        }

        return text.ToString();
    }

    private static void Walk(JsonElement node, StringBuilder text)
    {
        text.Append(node.GetProperty("Node Type").GetString());
        foreach (string property in new[] { "Index Name", "Index Cond", "Recheck Cond", "Filter", "Sort Key", "Presorted Key", "Rows Removed by Filter", "Actual Rows", "Heap Fetches" })
        {
            if (node.TryGetProperty(property, out JsonElement value))
            {
                text.Append(CultureInfo.InvariantCulture, $" [{property}: {value}]");
            }
        }

        if (node.TryGetProperty("Plans", out JsonElement plans))
        {
            foreach (JsonElement child in plans.EnumerateArray())
            {
                text.Append(" -> ");
                Walk(child, text);
            }
        }
    }

    public static string Flat(string sql) => string.Join(' ', sql.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));

    // Server-side insert of the same 500,000 rows, in the same order, into a table with each index set. WAL bytes and index sizes are
    // stable; the times are not.
    public static async Task PostgresWriteCostAsync(Output output, PostgresServer server, CancellationToken ct)
    {
        const int Rows = 500_000;
        await server.ExecuteAsync("postgres", "CREATE DATABASE cost", ct);
        await using (SpikeContext db = new(SpikeData.Postgres(server.ConnectionString("cost"))))
        {
            await db.Database.EnsureCreatedAsync(ct);
            await SpikeData.RestoreSpikeIndexesAsync(db, ct);
        }

        await server.ExecuteAsync("cost", "DROP INDEX ix_web3_audit_events_scope_operation_item", ct);
        await server.ExecuteAsync("cost", $"""
            CREATE UNLOGGED TABLE staging AS
            SELECT 't-' || (g % 1000) AS scope, 'evt-' || md5(g::text) AS event_id, 'security.engine'::text AS producer, 'op-' || (g / 10) AS operation_id,
                   g % 10 AS item_ordinal, 'attempt-1'::text AS attempt_id, 'decision'::text AS kind, {T0} + g AS observed_at_ms,
                   CASE WHEN g % 2 = 0 THEN 'evt-' || md5((g - 1)::text) END AS parent_event_id, 'deny'::text AS disposition, NULL::text AS outcome,
                   true AS action_withheld, '0123456789abcdef'::char(16) AS content_fingerprint, 1 AS schema_version, repeat('x', 560) AS record
            FROM generate_series(1, {Rows}) g;
            """, ct, 3600);

        (string Name, bool CollateC, string[] Indexes)[] sets =
        [
            ("pk_only", false, []),
            ("pk_op_today", false, [IndexOpToday]),
            ("pk_op_extended", false, [IndexOpExtended]),
            ("pk_op_time", false, [IndexOpExtended, IndexTime]),
            ("pk_op_time_parent", false, [IndexOpExtended, IndexTime, IndexParent]),
            ("pk_op_time_collate_c", true, [IndexOpExtended, IndexTime]),
            ("pk_op_include", false, [IndexOpExtended, IndexCover]),
            ("pk_op_brin", false, [IndexOpExtended, IndexBrin]),
        ];

        for (int round = 0; round < 3; round++)
        {
            foreach ((string name, bool collateC, string[] indexes) in round % 2 == 0 ? sets : sets.Reverse())
            {
                await server.ExecuteAsync("cost", "DROP TABLE IF EXISTS web3_audit_events_t", ct);
                await server.ExecuteAsync("cost", "CREATE TABLE web3_audit_events_t (LIKE web3_audit_events INCLUDING ALL)", ct);
                if (collateC)
                {
                    await server.ExecuteAsync("cost", "ALTER TABLE web3_audit_events_t ALTER COLUMN scope TYPE varchar(64) COLLATE \"C\", ALTER COLUMN event_id TYPE varchar(64) COLLATE \"C\", ALTER COLUMN operation_id TYPE varchar(64) COLLATE \"C\"", ct);
                }

                foreach (string index in indexes)
                {
                    await server.ExecuteAsync("cost", index.Replace("ON web3_audit_events ", "ON web3_audit_events_t ").Replace("CREATE INDEX ix_", "CREATE INDEX ixt_"), ct);
                }

                await server.ExecuteAsync("cost", "CHECKPOINT", ct);
                string before = (await server.QueryAsync("cost", "SELECT pg_current_wal_insert_lsn()", ct))[0];
                Stopwatch time = Stopwatch.StartNew();
                await server.ExecuteAsync("cost", "INSERT INTO web3_audit_events_t SELECT * FROM staging", ct, 3600);
                double seconds = time.Elapsed.TotalSeconds;
                string wal = (await server.QueryAsync("cost", $"SELECT pg_wal_lsn_diff(pg_current_wal_insert_lsn(), '{before}')::bigint", ct))[0];
                string size = (await server.QueryAsync("cost", "SELECT pg_indexes_size('web3_audit_events_t'), pg_table_size('web3_audit_events_t')", ct))[0];
                output.Line($"provider=postgres write_cost round={round} set={name} rows={Rows} seconds={seconds.ToString("F2", CultureInfo.InvariantCulture)} wal_bytes={wal} index_and_table_bytes={size}");
            }
        }

        await server.ExecuteAsync("postgres", "DROP DATABASE cost WITH (FORCE)", ct);
    }

    public static async Task SqliteAsync(Output output, string directory)
    {
        string path = Path.Combine(directory, "plans.db");
        DbContextOptions<SpikeContext> options = SpikeData.Sqlite(path);
        await using (SpikeContext db = new(options))
        {
            await db.Database.EnsureCreatedAsync();
            await SpikeData.RestoreSpikeIndexesAsync(db);
            string id = "evt-1";
            output.Line("provider=sqlite ef_sql string.Compare: " + Flat(db.Set<EntityFrameworkCore.Web3AuditRecord>().Where(r => r.Scope == "hot" && string.Compare(r.EventId, id) > 0).Select(r => r.EventId).ToQueryString()));
            output.Line("provider=sqlite ef_sql CompareTo: " + Flat(db.Set<EntityFrameworkCore.Web3AuditRecord>().Where(r => r.Scope == "hot" && r.EventId.CompareTo(id) > 0).Select(r => r.EventId).ToQueryString()));
        }

        await using SqliteConnection connection = new("Data Source=" + path);
        await connection.OpenAsync();
        void Run(string sql)
        {
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = sql;
            command.CommandTimeout = 3600;
            command.ExecuteNonQuery();
        }

        Run("PRAGMA synchronous=OFF");
        Run("DROP INDEX ix_web3_audit_events_scope_operation_item");
        Run($"""
            INSERT INTO web3_audit_events
            WITH RECURSIVE s(g) AS (SELECT 1 UNION ALL SELECT g + 1 FROM s WHERE g < {Hot})
            SELECT 'hot', printf('evt-%010d', g), 'security.engine', CASE WHEN g <= {BigOperation} THEN 'op-big' ELSE 'op-' || (g / 10) END, (g % 10) / 5,
                   'attempt-1', 'decision', {T0} + g / 3, CASE WHEN g % 10 = 0 THEN printf('evt-%010d', g - 1) END, 'deny', NULL, 1, '0123456789abcdef', 1, printf('%.560c', 'x') FROM s;
            """);
        Run($"""
            INSERT INTO web3_audit_events
            WITH RECURSIVE s(g) AS (SELECT 1 UNION ALL SELECT g + 1 FROM s WHERE g < {PerTenant}), t(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM t WHERE n < {Tenants / 5})
            SELECT 't-' || n, printf('evt-%010d', g), 'security.engine', 'op-' || (g / 10), (g % 10) / 5,
                   'attempt-1', 'decision', {T0} + g, NULL, 'deny', NULL, 1, '0123456789abcdef', 1, printf('%.560c', 'x') FROM s, t;
            """);
        output.Line($"provider=sqlite version={connection.ServerVersion} loaded_rows={Hot + (PerTenant * (Tenants / 5))} hot_scope_rows={Hot}");

        Run(IndexOpToday);
        Run("ANALYZE");
        Explain(output, connection, "by_operation index=today form=0 position=first", OperationSql(0), ("s", "hot"), ("o", "op-big"));
        Run("DROP INDEX ix_op");
        Run(IndexOpExtended);
        Run(IndexTime);
        Run("ANALYZE");

        for (int form = 1; form <= 3; form++)
        {
            foreach ((string position, int row) in Positions())
            {
                Explain(output, connection, $"time index=extended form={form} position={position}", TimeSql(form), TimeArgs(row));
            }

            foreach ((string position, int item) in new[] { ("middle", 25_000), ("near_end", BigOperation - 30) })
            {
                Explain(output, connection, $"by_operation index=extended form={form} position={position}", OperationSql(form),
                    ("s", "hot"), ("o", "op-big"), ("c", (item % 10) / 5), ("i", "evt-" + item.ToString("D10", CultureInfo.InvariantCulture)));
            }
        }

        // The row-value form with the range's lower bound raised to the cursor's time in process.
        foreach ((string position, int row) in Positions().Skip(1))
        {
            Explain(output, connection, $"time index=extended form=3_raised_lower_bound position={position}", TimeSql(3), ("s", "hot"), ("f", T0 + (row / 3)), ("t", T0 + Hot), ("c", T0 + (row / 3)), ("i", "evt-" + row.ToString("D10", CultureInfo.InvariantCulture)));
        }

        Explain(output, connection, "time form=0 position=first", TimeSql(0), ("s", "hot"), ("f", T0), ("t", T0 + Hot));
        Explain(output, connection, "by_operation form=0 position=first", OperationSql(0), ("s", "hot"), ("o", "op-big"));
        Explain(output, connection, "point", $"SELECT {Columns} FROM web3_audit_events WHERE scope = @s AND event_id = @i", ("s", "hot"), ("i", "evt-0000500000"));
    }

    private static void Explain(Output output, SqliteConnection connection, string label, string sql, params (string Name, object Value)[] args)
    {
        SqliteCommand Command(string text)
        {
            SqliteCommand command = connection.CreateCommand();
            command.CommandText = text;
            foreach ((string name, object value) in args)
            {
                command.Parameters.AddWithValue("@" + name, value);
            }

            return command;
        }

        List<string> plan = [];
        using (SqliteCommand explain = Command("EXPLAIN QUERY PLAN " + sql))
        using (SqliteDataReader reader = explain.ExecuteReader())
        {
            while (reader.Read())
            {
                plan.Add(reader.GetString(3));
            }
        }

        double[] times = new double[15];
        for (int i = 0; i < times.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            using SqliteCommand command = Command(sql);
            using SqliteDataReader reader = command.ExecuteReader();
            while (reader.Read())
            {
            }

            times[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
        }

        Array.Sort(times);
        output.Line(string.Create(CultureInfo.InvariantCulture, $"provider=sqlite explain {label}: {string.Join(" ; ", plan)} | us_p50={times[times.Length / 2]:F1}"));
    }

    public static async Task SqliteWriteCostAsync(Output output, string directory)
    {
        const int Rows = 200_000;
        (string Name, string[] Indexes)[] sets =
        [
            ("pk_only", []), ("pk_op_today", [IndexOpToday]), ("pk_op_extended", [IndexOpExtended]), ("pk_op_time", [IndexOpExtended, IndexTime]),
            ("pk_op_time_parent", [IndexOpExtended, IndexTime, IndexParent]),
        ];
        for (int round = 0; round < 3; round++)
        {
            foreach ((string name, string[] indexes) in round % 2 == 0 ? sets : sets.Reverse())
            {
                string path = Path.Combine(directory, $"cost-{name}.db");
                await using (SpikeContext db = new(SpikeData.Sqlite(path)))
                {
                    await db.Database.EnsureCreatedAsync();
                    await SpikeData.RestoreSpikeIndexesAsync(db);
                }

                await using (SqliteConnection connection = new($"Data Source={path};Pooling=False"))
                {
                    await connection.OpenAsync();
                    void Run(string sql)
                    {
                        using SqliteCommand command = connection.CreateCommand();
                        command.CommandText = sql;
                        command.CommandTimeout = 3600;
                        command.ExecuteNonQuery();
                    }

                    Run("DROP INDEX ix_web3_audit_events_scope_operation_item");
                    foreach (string index in indexes)
                    {
                        Run(index);
                    }

                    // Random-looking identifiers, so the index inserts are not appends.
                    Stopwatch time = Stopwatch.StartNew();
                    Run($"""
                        INSERT INTO web3_audit_events
                        WITH RECURSIVE s(g) AS (SELECT 1 UNION ALL SELECT g + 1 FROM s WHERE g < {Rows})
                        SELECT 't-' || (g % 1000), 'evt-' || printf('%016x', (g * 2654435761) % 1000000007), 'security.engine', 'op-' || (g / 10), g % 10,
                               'attempt-1', 'decision', {T0} + g, CASE WHEN g % 2 = 0 THEN 'evt-' || (g - 1) END, 'deny', NULL, 1, '0123456789abcdef', 1, printf('%.560c', 'x') FROM s;
                        """);
                    output.Line($"provider=sqlite write_cost round={round} set={name} rows={Rows} seconds={time.Elapsed.TotalSeconds.ToString("F2", CultureInfo.InvariantCulture)} file_bytes={new FileInfo(path).Length + (File.Exists(path + "-wal") ? new FileInfo(path + "-wal").Length : 0)}");
                }

                SqliteConnection.ClearAllPools();
                foreach (string file in Directory.GetFiles(directory, $"cost-{name}.db*"))
                {
                    File.Delete(file);
                }
            }
        }
    }
}
