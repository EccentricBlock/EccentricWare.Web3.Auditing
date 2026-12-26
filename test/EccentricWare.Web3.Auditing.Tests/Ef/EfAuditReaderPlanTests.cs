using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// Every command text the reader builds uses its index, on the table of the checked-in script. Only the shape of a plan is
/// asserted, never a cost, an estimate or a time.
/// </summary>
[TestClass]
public sealed class EfAuditReaderPlanTests
{
    private const string OperationIndex = "ix_web3_audit_events_scope_operation_item_event";
    private const string TimeIndex = "ix_web3_audit_events_scope_observed_event";

    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Token => TestContext.CancellationToken;

    private static AuditReadPlan PlanOf(ReadHost host)
    {
        using AuditTestContext context = host.NewFactory().CreateDbContext();
        return AuditReadPlan.Create(context);
    }

    // EXPLAIN QUERY PLAN's wording is SQLite's own and may change with a new version: this names the version it was read from.
    [TestMethod]
    [Timeout(60_000)]
    public async Task OnSqlite_EveryCommandSeeksItsIndex_AndAContinuationSeeksPastTheCursor()
    {
        await using SqliteReadHost host = new();
        AuditReadPlan plan = PlanOf(host);
        await using DbConnection connection = await host.OpenAsync(Token);
        Assert.AreEqual("3.53.3", await host.ScalarAsync("SELECT sqlite_version()", Token), "read the plans again before changing this");
        (AuditQueryShape Shape, string Search)[] expected =
        [
            (AuditQueryShape.Point, "sqlite_autoindex_web3_audit_events_1 (scope=? AND event_id=?)"),
            (AuditQueryShape.OperationFirst, OperationIndex + " (scope=? AND operation_id=? AND item_ordinal>? AND item_ordinal<?)"),

            // The row value is the access predicate, so a large group of equal ordinals is not read again from its start.
            (AuditQueryShape.OperationAfter, OperationIndex + " (scope=? AND operation_id=? AND (item_ordinal,event_id)>(?,?) AND item_ordinal<?)"),
            (AuditQueryShape.TimeFirst, TimeIndex + " (scope=? AND observed_at_ms>? AND observed_at_ms<?)"),

            // SQLite seeks by the scalar bound, which the reader raises to the cursor's time.
            (AuditQueryShape.TimeAfter, TimeIndex + " (scope=? AND observed_at_ms>? AND observed_at_ms<?)"),
        ];

        // With the record, the point shape is the validated point lookup's own command.
        foreach ((AuditQueryShape shape, string search) in expected)
        {
            foreach (bool record in new[] { false, true })
            {
                await using DbCommand command = connection.CreateCommand();
                command.CommandText = "EXPLAIN QUERY PLAN " + plan.Statement(shape, record).Text;
                foreach (string name in new[] { "@scope", "@event", "@operation", "@min", "@max", "@after", "@afterId", "@from", "@to", "@limit" })
                {
                    DbParameter parameter = command.CreateParameter();
                    parameter.ParameterName = name;
                    parameter.Value = 1;
                    command.Parameters.Add(parameter);
                }

                List<string> steps = [];
                await using (DbDataReader reader = await command.ExecuteReaderAsync(Token))
                {
                    while (await reader.ReadAsync(Token))
                    {
                        steps.Add(reader.GetString(3));
                    }
                }

                // One step: a seek. No scan, and no temporary tree for the ORDER BY.
                Assert.AreEqual("SEARCH web3_audit_events USING INDEX " + search, string.Join(" | ", steps), shape.ToString());
            }
        }
    }

    [TestMethod]
    [TestCategory(PostgresFixture.Category)]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task OnPostgres_EveryCommandUsesItsIndex_AndReadsAboutOnePageOfIt()
    {
        await AssertPostgresPlansAsync(hotRows: 40_000, scopes: 200);
    }

    [TestMethod]
    [TestCategory(PostgresFixture.HeavyCategory)]
    [Timeout(900_000)]
    public async Task OnPostgres_WithAMillionRowScopeAndTenThousandSmallOnes_EveryCommandStillUsesItsIndex()
    {
        PostgresFixture.RequireHeavy();
        await AssertPostgresPlansAsync(hotRows: 1_000_000, scopes: 10_000);
    }

    // One hot scope, with one large operation whose ordinals tie in five groups, and many scopes of 100 rows.
    private async Task AssertPostgresPlansAsync(int hotRows, int scopes)
    {
        PostgresScope empty = await PostgresFixture.Durable.EmptyScopeAsync(Token);
        await using PostgresReadHost host = new(empty, empty.ConnectionString);
        await AuditSqlScripts.ApplyToPostgresAsync(empty.ConnectionString, AuditSqlScripts.Read(AuditSqlScripts.PostgresPath), Token);
        const string Insert = """
            INSERT INTO web3_audit_events
            SELECT {0}, 'evt-' || lpad(g::text, 9, '0'), 'security.engine', {1}, {2}, 'attempt-1', 'decision', 1800000000000 + g, NULL,
                   'deny', NULL, true, '0123456789abcdef', 1, repeat('r', 560)
            FROM generate_series(1, {3}) AS g{4}
            """;
        await RunAsync(host, string.Format(CultureInfo.InvariantCulture, Insert, "'hot'", $"CASE WHEN g <= {hotRows / 2} THEN 'op-big' ELSE 'op-' || (g / 10) END", $"(g % 5)", hotRows, string.Empty));
        await RunAsync(host, string.Format(CultureInfo.InvariantCulture, Insert, "'small-' || s", "'op-' || (g / 10)", "(g % 5)", 100, $", generate_series(1, {scopes}) AS s"));
        await RunAsync(host, "VACUUM (ANALYZE) web3_audit_events");

        AuditReadPlan plan = PlanOf(host);
        const int Page = 100;
        long base_ = 1_800_000_000_000;
        string half = "evt-" + (hotRows / 2).ToString("D9", CultureInfo.InvariantCulture);
        string late = "evt-" + (hotRows - 500).ToString("D9", CultureInfo.InvariantCulture);
        Dictionary<string, object> Values(string scope) => new()
        {
            ["@scope"] = scope, ["@limit"] = Page + 1, ["@event"] = half, ["@operation"] = scope == "hot" ? "op-big" : "op-1",
            ["@min"] = 0, ["@max"] = int.MaxValue, ["@from"] = base_, ["@to"] = base_ + 10_000_000, ["@after"] = 0, ["@afterId"] = half,
        };
        // Blocks bounds the index and table blocks the scan touches: a plan can seek badly, reading entries it does not return,
        // without any filter to show for it. A page's rows lie together here, or one block apart in a scope of 100 rows among
        // many, and a big operation's page lies across five times its own blocks.
        List<(string Name, AuditQueryShape Shape, Dictionary<string, object> Values, string Index, int Rows, bool RowValue, int Blocks)> cases =
        [
            ("point", AuditQueryShape.Point, Values("hot"), "pk_web3_audit_events", 1, false, 8),
            ("operation, first page of the big one", AuditQueryShape.OperationFirst, Values("hot"), OperationIndex, Page + 1, false, 75),
            ("operation, half way through it", AuditQueryShape.OperationAfter, With(Values("hot"), ("@after", 2), ("@afterId", half)), OperationIndex, Page + 1, true, 75),
            ("time, first page", AuditQueryShape.TimeFirst, Values("hot"), TimeIndex, Page + 1, false, 30),
            ("time, near the end", AuditQueryShape.TimeAfter, With(Values("hot"), ("@after", base_ + hotRows - 500), ("@from", base_ + hotRows - 500), ("@afterId", late)), TimeIndex, Page + 1, true, 30),
            ("time, first page of a small scope", AuditQueryShape.TimeFirst, Values("small-7"), TimeIndex, 100, false, 130),
        ];

        // The reader's command keeps the record column out of rows; a validated read adds it and must plan the same way. The point
        // case with the record is the validated point lookup's own command.
        foreach (bool record in new[] { false, true })
        {
            foreach ((string name, AuditQueryShape shape, Dictionary<string, object> values, string index, int rows, bool rowValue, int blocks) in cases)
            {
                foreach (string mode in new[] { "force_custom_plan", "force_generic_plan" })
                {
                    List<JsonElement> nodes = await ExplainAsync(host, plan.Statement(shape, record), values, mode);
                    string what = $"{name}, record={record}, {mode}: {string.Join(" > ", nodes.Select(n => n.GetProperty("Node Type").GetString()))}";
                    TestContext.WriteLine(what);
                    Assert.DoesNotContain("Seq Scan", nodes.Select(n => n.GetProperty("Node Type").GetString()), what);
                    Assert.DoesNotContain("Sort", nodes.Select(n => n.GetProperty("Node Type").GetString()), what);
                    Assert.DoesNotContain("Incremental Sort", nodes.Select(n => n.GetProperty("Node Type").GetString()), what);
                    JsonElement scan = Assert.ContainsSingle(nodes.Where(n => n.TryGetProperty("Index Name", out _)), what);
                    Assert.AreEqual(index, scan.GetProperty("Index Name").GetString(), what);
                    string condition = scan.GetProperty("Index Cond").GetString()!;
                    Assert.Contains("scope", condition, what);
                    Assert.AreEqual(rowValue, condition.Contains("ROW(", StringComparison.Ordinal), what + ": " + condition);
                    Assert.IsFalse(scan.TryGetProperty("Filter", out _), what + ": nothing the index reads is filtered out afterwards");
                    Assert.AreEqual((double)rows, scan.GetProperty("Actual Rows").GetDouble(), what);
                    long touched = scan.GetProperty("Shared Hit Blocks").GetInt64() + scan.GetProperty("Shared Read Blocks").GetInt64();
                    Assert.IsLessThanOrEqualTo((long)blocks, touched, what + ": blocks");
                }
            }
        }
    }

    private static Dictionary<string, object> With(Dictionary<string, object> values, params (string Name, object Value)[] changes)
    {
        foreach ((string name, object value) in changes)
        {
            values[name] = value;
        }

        return values;
    }

    private async Task RunAsync(PostgresReadHost host, string sql)
    {
        await using DbConnection connection = await host.OpenAsync(Token);
        await using DbCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 600;
        await command.ExecuteNonQueryAsync(Token);
    }

    // PREPARE and EXECUTE with a forced plan mode, so that the custom and the generic plan are each asked for by name. The values
    // are this test's own literals.
    private async Task<List<JsonElement>> ExplainAsync(PostgresReadHost host, AuditStatement statement, Dictionary<string, object> values, string mode)
    {
        IReadOnlyList<string> names = statement.Parameters;
        string prepared = statement.Text;
        string Literal(object value) => value is string s ? "'" + s + "'" : Convert.ToString(value, CultureInfo.InvariantCulture)!;
        string types = string.Join(", ", names.Select(n => values[n] switch { string => "text", long => "bigint", _ => "integer" }));

        await using DbConnection connection = await host.OpenAsync(Token);
        async Task<object?> ScalarAsync(string sql)
        {
            await using DbCommand command = connection.CreateCommand();
            command.CommandText = sql;
            return await command.ExecuteScalarAsync(Token);
        }

        await ScalarAsync($"SET plan_cache_mode = {mode}");
        await ScalarAsync($"PREPARE q({types}) AS {prepared}");
        string json = (string)(await ScalarAsync($"EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) EXECUTE q({string.Join(", ", names.Select(n => Literal(values[n])))})"))!;
        using JsonDocument document = JsonDocument.Parse(json);
        List<JsonElement> nodes = [];
        void Walk(JsonElement node)
        {
            nodes.Add(node.Clone());
            if (node.TryGetProperty("Plans", out JsonElement children))
            {
                foreach (JsonElement child in children.EnumerateArray())
                {
                    Walk(child);
                }
            }
        }

        Walk(document.RootElement[0].GetProperty("Plan"));
        return nodes;
    }
}
