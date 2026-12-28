using System.Diagnostics;
using System.Globalization;
using EccentricWare.Web3.Auditing.Benchmarks.Spikes;
using EccentricWare.Web3.Auditing.Tests.TestSupport;

namespace EccentricWare.Web3.Auditing.Benchmarks.ReadPath;

/// <summary>
/// The write cost of the secondary indexes above the primary key, on the table the checked-in script creates: WAL bytes and index
/// bytes for one server-side insert of rows of the shape the proposal was measured with (random-looking event IDs).
/// </summary>
internal static class IndexWriteCost
{
    private const int Rows = 500_000;
    private const string OperationIndex = "ix_web3_audit_events_scope_operation_item_event";
    private const string TimeIndex = "ix_web3_audit_events_scope_observed_event";

    public static async Task RunAsync(Output output, PostgresServer server, CancellationToken ct)
    {
        await ReadPathDatabase.CreateAsync(server, "cost", ct);
        long t0 = ReadPathDatabase.Base.ToUnixTimeMilliseconds();
        await server.ExecuteAsync("cost", $"""
            CREATE UNLOGGED TABLE staging AS
            SELECT 't-' || (g % 1000) AS scope, 'evt-' || md5(g::text) AS event_id, 'security.engine'::text AS producer, 'op-' || (g / 10) AS operation_id,
                   g % 10 AS item_ordinal, 'attempt-1'::text AS attempt_id, 'decision'::text AS kind, {t0} + g AS observed_at_ms,
                   CASE WHEN g % 2 = 0 THEN 'evt-' || md5((g - 1)::text) END AS parent_event_id, 'deny'::text AS disposition, NULL::text AS outcome,
                   true AS action_withheld, '0123456789abcdef'::char(16) AS content_fingerprint, 1 AS schema_version, repeat('x', 560) AS record
            FROM generate_series(1, {Rows}) g;
            """, ct, 3600);

        (string Name, string[] Dropped)[] sets =
        [
            ("pk_only", [OperationIndex, TimeIndex]),
            ("pk_operation", [TimeIndex]),
            ("pk_time", [OperationIndex]),
            ("schema", []),
        ];
        output.Line($"rows={Rows} per insert; 'schema' is the primary key and both indexes, as the script creates them");
        for (int round = 0; round < 3; round++)
        {
            foreach ((string name, string[] dropped) in round % 2 == 0 ? sets : sets.Reverse())
            {
                await server.ExecuteAsync("cost", "DROP TABLE web3_audit_events", ct);
                await ReadPathDatabase.ApplyScriptAsync(server, "cost", ct);
                foreach (string index in dropped)
                {
                    await server.ExecuteAsync("cost", "DROP INDEX " + index, ct);
                }

                await server.ExecuteAsync("cost", "CHECKPOINT", ct);
                string before = (await server.QueryAsync("cost", "SELECT pg_current_wal_insert_lsn()", ct))[0];
                Stopwatch time = Stopwatch.StartNew();
                await server.ExecuteAsync("cost", "INSERT INTO web3_audit_events SELECT * FROM staging", ct, 3600);
                double seconds = time.Elapsed.TotalSeconds;
                string wal = (await server.QueryAsync("cost", $"SELECT pg_wal_lsn_diff(pg_current_wal_insert_lsn(), '{before}')::bigint", ct))[0];
                string sizes = (await server.QueryAsync("cost", "SELECT pg_indexes_size('web3_audit_events'), pg_table_size('web3_audit_events')", ct))[0].Replace(" | ", " table_bytes=", StringComparison.Ordinal);
                output.Line($"write_cost round={round} set={name} rows={Rows} seconds={seconds.ToString("F2", CultureInfo.InvariantCulture)} wal_bytes={wal} index_bytes={sizes} load={Output.Load()}");
            }
        }

        await server.ExecuteAsync("postgres", "DROP DATABASE cost WITH (FORCE)", ct);
    }
}
