// Spike code (see Harness.cs): two claims checked directly. Which LINQ can express a row value, and which settings an INSERT ...
// RETURNING sees when a trigger changes synchronous_commit inside the same statement's transaction.
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using EccentricWare.Web3.Auditing.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace EccentricWare.Web3.Auditing.Benchmarks.Spikes;

internal static class EvidenceSpike
{
    // ToQueryString and query compilation need no server.
    public static void RowValues(Output output)
    {
        using SpikeContext db = new(SpikeData.Postgres("Host=unused.invalid;Database=unused"));
        long time = 1;
        string id = "evt-1";
        string sql = db.Set<Web3AuditRecord>()
            .Where(r => r.Scope == "hot" && EF.Functions.GreaterThan(ValueTuple.Create(r.ObservedAtUnixMilliseconds, r.EventId), ValueTuple.Create(time, id)))
            .Select(r => r.EventId).ToQueryString();
        output.Line("provider=postgres npgsql_row_value_linq sql: " + PlanSpike.Flat(sql));
    }

    public static async Task TriggersAsync(Output output, PostgresServer server, CancellationToken ct)
    {
        await server.ExecuteAsync("postgres", "CREATE DATABASE trig", ct);
        await server.ExecuteAsync("trig", """
            CREATE TABLE seen (test text, at_commit text);
            CREATE FUNCTION set_off() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN PERFORM set_config('synchronous_commit', 'off', true); RETURN NEW; END $$;
            CREATE FUNCTION observe() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN INSERT INTO seen VALUES (TG_TABLE_NAME, current_setting('synchronous_commit')); RETURN NULL; END $$;
            CREATE TABLE t_before (id int); CREATE TABLE t_after (id int); CREATE TABLE t_deferred (id int);
            CREATE TRIGGER a_set BEFORE INSERT ON t_before FOR EACH ROW EXECUTE FUNCTION set_off();
            CREATE TRIGGER a_set AFTER INSERT ON t_after FOR EACH ROW EXECUTE FUNCTION set_off();
            CREATE CONSTRAINT TRIGGER a_set AFTER INSERT ON t_deferred DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION set_off();
            CREATE CONSTRAINT TRIGGER z_observe AFTER INSERT ON t_before DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION observe();
            CREATE CONSTRAINT TRIGGER z_observe AFTER INSERT ON t_after DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION observe();
            CREATE CONSTRAINT TRIGGER z_observe AFTER INSERT ON t_deferred DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION observe();
            """, ct);
        await using NpgsqlConnection connection = new(server.ConnectionString("trig", b => b.Pooling = false));
        await connection.OpenAsync(ct);
        foreach (string table in new[] { "t_before", "t_after", "t_deferred" })
        {
            await using NpgsqlCommand insert = new($"INSERT INTO {table} VALUES (1) RETURNING current_setting('synchronous_commit')", connection);
            string returned = (string)(await insert.ExecuteScalarAsync(ct))!;
            await using NpgsqlCommand read = new($"SELECT at_commit FROM seen WHERE test = '{table}'", connection);
            output.Line($"provider=postgres trigger_sets_local_off table={table} returning_saw={returned} in_effect_at_commit={(string)(await read.ExecuteScalarAsync(ct))!}");
        }

        await server.ExecuteAsync("postgres", "DROP DATABASE trig WITH (FORCE)", ct);
    }
}
