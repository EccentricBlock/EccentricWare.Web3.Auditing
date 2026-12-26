using System.Diagnostics.Metrics;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// What a table that no longer keeps its own rules can hold: a NULL where the package's table forbids one, and values far larger than
/// any the package writes, whose cost to a read must stay bounded.
/// </summary>
[TestClass]
public sealed class EfAuditReaderHostileDataTests
{
    private const int Limit = PostgresFixture.TestTimeout;

    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Token => TestContext.CancellationToken;

    private static DateTimeOffset From => ReadEvents.At(0);

    private static DateTimeOffset To => ReadEvents.At(10);

    // The columns that may not be NULL, apart from the primary key.
    private static readonly string[] Required =
    [
        "producer", "operation_id", "item_ordinal", "attempt_id", "kind", "observed_at_ms", "action_withheld", "content_fingerprint", "schema_version", "record",
    ];

    [TestMethod]
    [Timeout(Limit)]
    public async Task OnSqlite_ANullWhereTheTableForbidsOne_IsCorrupt()
    {
        await using SqliteReadHost host = new(script => script.Replace(" NOT NULL", string.Empty, StringComparison.Ordinal));

        await AssertNullsAsync(host);
    }

    [TestMethod]
    [TestCategory(PostgresFixture.Category)]
    [Timeout(Limit)]
    public async Task OnPostgres_ANullWhereTheTableForbidsOne_IsCorrupt()
    {
        PostgresScope empty = await PostgresFixture.Durable.EmptyScopeAsync(Token);
        await using PostgresReadHost host = new(empty, empty.ConnectionString);
        await AuditSqlScripts.ApplyToPostgresAsync(empty.ConnectionString, AuditSqlScripts.Read(AuditSqlScripts.PostgresPath), Token);
        foreach (string column in Required)
        {
            await host.ExecuteAsync($"ALTER TABLE web3_audit_events ALTER COLUMN {column} DROP NOT NULL", Token);
        }

        await AssertNullsAsync(host);
    }

    private async Task AssertNullsAsync(ReadHost host)
    {
        EfAuditReader<AuditTestContext> reader = host.Reader();
        foreach (string column in Required)
        {
            string scope = host.Scope + "-" + column.Replace('_', '-');
            await host.SeedAsync([ReadEvents.Decision(scope, "evt-1", at: 1)], Token);
            await host.TamperAsync(scope, "evt-1", column, null, Token);

            AuditEventPage point = await reader.ReadEventAsync(scope, "evt-1", Token);
            Assert.AreEqual(AuditReadStatus.CorruptRecord, point.Status, column);

            using AuditRowPage row = await reader.ReadRowAsync(scope, "evt-1", Token);
            Assert.AreEqual(column == "record" ? AuditReadStatus.Success : AuditReadStatus.CorruptRecord, row.Status, column + ": rows do not read the record");

            // A NULL in a column that a query filters or ranges on takes the row out of that query's reach.
            if (column is not ("operation_id" or "item_ordinal"))
            {
                AuditEventPage byOperation = await reader.ReadEventsByOperationAsync(scope, "op-1", cancellationToken: Token);
                Assert.AreEqual(AuditReadStatus.CorruptRecord, byOperation.Status, column);
            }

            if (column != "observed_at_ms")
            {
                AuditEventPage byTime = await reader.ReadEventsByTimeAsync(scope, From, To, cancellationToken: Token);
                Assert.AreEqual(AuditReadStatus.CorruptRecord, byTime.Status, column);
            }
        }
    }

    // ---- the point lookup, against damage a query that converts would accept ----

    // Each value is what a converting read would take for the event's own: "zero" and 2 to the power 32 for ordinal 0, 2 for true,
    // and the very bytes of a text. The rest are values no conversion can hide. The event is at ordinal 0, with its action withheld.
    [TestMethod]
    [Timeout(Limit)]
    public async Task OnSqlite_TheValidatedPointLookup_RefusesEveryKindOfDamagedValue()
    {
        await using SqliteReadHost host = new(script => script.Replace(" NOT NULL", string.Empty, StringComparison.Ordinal));
        EfAuditReader<AuditTestContext> reader = host.Reader();
        string[] damage =
        [
            "item_ordinal = 'zero'", "item_ordinal = 4294967296", "action_withheld = 2", "action_withheld = 'yes'", "observed_at_ms = 'now'",
            "schema_version = 'one'", "producer = CAST(producer AS BLOB)", "kind = CAST(kind AS BLOB)", "disposition = CAST(disposition AS BLOB)",
            "content_fingerprint = CAST(content_fingerprint AS BLOB)", "record = CAST(record AS BLOB)", "producer = NULL", "item_ordinal = NULL",
            "action_withheld = NULL", "record = NULL", "record = record || replace(hex(zeroblob(2048)), '0', ' ')",
            "record = replace(hex(zeroblob(50000)), '0', 'z')",
        ];
        for (int i = 0; i < damage.Length; i++)
        {
            string scope = "tenant-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await host.SeedAsync([ReadEvents.Decision(scope, "evt-1", at: 1)], Token);
            Assert.AreEqual(AuditReadStatus.Success, (await reader.ReadEventAsync(scope, "evt-1", Token)).Status, "before: " + damage[i]);

            Assert.AreEqual(1, await host.ExecuteAsync($"UPDATE web3_audit_events SET {damage[i]} WHERE scope = @scope", Token, ("@scope", scope)));
            AuditEventPage page = await reader.ReadEventAsync(scope, "evt-1", Token);

            Assert.AreEqual(AuditReadStatus.CorruptRecord, page.Status, damage[i]);
            Assert.IsEmpty(page.Events, damage[i]);
        }
    }

    // PostgreSQL's column types refuse these values, so each needs a table that was altered first: a database of its own.
    [TestMethod]
    [TestCategory(PostgresFixture.Category)]
    [Timeout(Limit)]
    public async Task OnPostgres_TheValidatedPointLookup_RefusesEveryKindOfDamagedValue()
    {
        (string Alter, string Damage)[] cases =
        [
            ("item_ordinal TYPE text", "item_ordinal = 'zero'"),
            ("item_ordinal TYPE bigint", "item_ordinal = 4294967296"),
            ("action_withheld TYPE integer USING action_withheld::integer", "action_withheld = 2"),
            ("producer TYPE bytea USING convert_to(producer, 'UTF8')", "producer = producer"),
            ("record TYPE bytea USING convert_to(record, 'UTF8')", "record = record"),
            ("producer DROP NOT NULL", "producer = NULL"),
            ("record DROP NOT NULL", "record = NULL"),
            ("action_withheld DROP NOT NULL", "action_withheld = NULL"),
            ("record SET NOT NULL", "record = record || repeat(' ', 4096)"),
        ];
        foreach ((string alter, string damage) in cases)
        {
            PostgresScope empty = await PostgresFixture.Durable.EmptyScopeAsync(Token);
            await using PostgresReadHost host = new(empty, empty.ConnectionString);
            await AuditSqlScripts.ApplyToPostgresAsync(empty.ConnectionString, AuditSqlScripts.Read(AuditSqlScripts.PostgresPath), Token);
            await host.SeedAsync([ReadEvents.Decision(host.Scope, "evt-1", at: 1)], Token);
            EfAuditReader<AuditTestContext> reader = host.Reader();
            Assert.AreEqual(AuditReadStatus.Success, (await reader.ReadEventAsync(host.Scope, "evt-1", Token)).Status, "before: " + damage);

            await host.ExecuteAsync($"ALTER TABLE web3_audit_events ALTER COLUMN {alter}", Token);
            Assert.AreEqual(1, await host.ExecuteAsync($"UPDATE web3_audit_events SET {damage} WHERE scope = @scope", Token, ("@scope", host.Scope)));
            AuditEventPage page = await reader.ReadEventAsync(host.Scope, "evt-1", Token);

            Assert.AreEqual(AuditReadStatus.CorruptRecord, page.Status, damage);
            Assert.IsEmpty(page.Events, damage);
        }
    }

    // ---- size ----

    private const int Characters = 5_000_000;

    // The least a call allocated, of a few: the values are large enough that unbounded reading cannot hide in the noise.
    private static async Task<long> AllocatedAsync(Func<Task> call)
    {
        await call();
        long smallest = long.MaxValue;
        for (int i = 0; i < 5; i++)
        {
            long before = GC.GetTotalAllocatedBytes(precise: true);
            await call();
            smallest = Math.Min(smallest, GC.GetTotalAllocatedBytes(precise: true) - before);
        }

        return smallest;
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task OnSqlite_AHugeStoredValue_CostsARawReadNoMoreThanItsBound()
    {
        await using SqliteReadHost host = new();
        string[] columns = ["record", "producer", "attempt_id", "parent_event_id", "kind", "disposition", "outcome", "content_fingerprint"];
        foreach (string column in columns)
        {
            string scope = "tenant-" + column.Replace('_', '-');
            await host.SeedAsync([ReadEvents.Decision(scope, "evt-1", at: 1, parent: "evt-0")], Token);
            await host.ExecuteAsync(
                $"UPDATE web3_audit_events SET {column} = replace(hex(zeroblob({Characters / 2})), '0', 'z') WHERE scope = @scope", Token, ("@scope", scope));

            await AssertBoundedAsync(host, scope, column);
        }

        // SQLite's own length of a text stops at its first NUL, so a huge value can hide behind one.
        foreach (string column in new[] { "record", "producer" })
        {
            string scope = "tenant-nul-" + column;
            await host.SeedAsync([ReadEvents.Decision(scope, "evt-1", at: 1)], Token);
            await host.ExecuteAsync(
                $"UPDATE web3_audit_events SET {column} = 'z' || char(0) || replace(hex(zeroblob({Characters / 2})), '0', 'z') WHERE scope = @scope", Token, ("@scope", scope));

            await AssertBoundedAsync(host, scope, column);
        }

        // The event ID is a filter of the point lookup and part of every order.
        await host.SeedAsync([ReadEvents.Decision("tenant-id", "evt-1", at: 1)], Token);
        await host.ExecuteAsync($"UPDATE web3_audit_events SET event_id = replace(hex(zeroblob({Characters / 2})), '0', 'z') WHERE scope = 'tenant-id'", Token);
        await AssertBoundedAsync(host, "tenant-id", "event_id");
    }

    // What Npgsql says it received on the connections of one pool, told apart by the application name in the pool's name.
    private static async Task<long> ReceivedAsync(string applicationName, Func<Task> call)
    {
        long received = 0;
        using MeterListener listener = new();
        listener.InstrumentPublished = (instrument, self) =>
        {
            if (instrument.Meter.Name == "Npgsql" && instrument.Name == "db.client.operation.npgsql.bytes_read")
            {
                self.EnableMeasurementEvents(instrument);
            }
        };
        void Count(long value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            foreach ((string key, object? tag) in tags)
            {
                if (key == "db.client.connection.pool.name" && ((string)tag!).Contains(applicationName, StringComparison.Ordinal))
                {
                    Interlocked.Add(ref received, value);
                }
            }
        }

        listener.SetMeasurementEventCallback<int>((_, value, tags, _) => Count(value, tags));
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) => Count(value, tags));
        listener.Start();
        await call();
        return received;
    }

    // PostgreSQL's column types bound every text but the record. What a huge one costs is what the server sends: Npgsql holds a
    // whole row in a buffer it may keep, so the allocations of a later read would not show it.
    [TestMethod]
    [TestCategory(PostgresFixture.Category)]
    [Timeout(Limit)]
    public async Task OnPostgres_AHugeStoredRecord_CostsAValidatedPageNoMoreThanItsBound()
    {
        await using PostgresReadHost host = await PostgresReadHost.CreateAsync(typeof(EfAuditReaderHostileDataTests), Token);
        await host.SeedAsync([ReadEvents.Decision(host.Scope, "evt-1", at: 1)], Token);
        await host.ExecuteAsync($"UPDATE web3_audit_events SET record = repeat('z', {Characters}) WHERE scope = @scope", Token, ("@scope", host.Scope));
        EfAuditReader<AuditTestContext> reader = host.Reader();

        long received = await ReceivedAsync(host.Scope, async () =>
        {
            AuditEventPage page = await reader.ReadEventsByTimeAsync(host.Scope, From, To, cancellationToken: Token);
            Assert.AreEqual(AuditReadStatus.CorruptRecord, page.Status);
        });
        long point = await ReceivedAsync(host.Scope, async () => Assert.AreEqual(AuditReadStatus.CorruptRecord, (await reader.ReadEventAsync(host.Scope, "evt-1", Token)).Status));
        Assert.IsGreaterThan(4096L, point);
        Assert.IsLessThan(64L * 1024, point, "the point lookup too");

        TestContext.WriteLine($"received {received} bytes");
        Assert.IsGreaterThan(4096L, received, "the count is of this read: the bounded record at least");
        Assert.IsLessThan(64L * 1024, received, "of five million characters stored");
    }

    private async Task AssertBoundedAsync(ReadHost host, string scope, string column)
    {
        DbContextOptionsBuilder<AuditTestContext> builder = new();
        _ = host is PostgresReadHost postgres
            ? builder.UseNpgsql(postgres.Pg.ConnectionString)
            : builder.UseSqlite(((SqliteReadHost)host).ConnectionString);

        // A pooled factory, so that building a context does not drown what the values cost.
        EfAuditReader<AuditTestContext> reader = ReadHost.Reader(new PooledDbContextFactory<AuditTestContext>(builder.Options));
        // The event ID of this row may itself be huge, so the point lookup of the key that was seeded finds it or nothing.
        long point = await AllocatedAsync(async () =>
        {
            AuditEventPage page = await reader.ReadEventAsync(scope, "evt-1", Token);
            Assert.AreEqual(column == "event_id" ? AuditReadStatus.Success : AuditReadStatus.CorruptRecord, page.Status, column);
        });
        long validated = await AllocatedAsync(async () =>
        {
            AuditEventPage page = await reader.ReadEventsByTimeAsync(scope, From, To, cancellationToken: Token);
            Assert.AreEqual(AuditReadStatus.CorruptRecord, page.Status, column);
        });
        long rows = await AllocatedAsync(async () =>
        {
            using AuditRowPage page = await reader.ReadRowsByTimeAsync(scope, From, To, cancellationToken: Token);
            Assert.AreEqual(column == "record" ? AuditReadStatus.Success : AuditReadStatus.CorruptRecord, page.Status, column);
        });

        TestContext.WriteLine($"{column}: point lookup {point}, validated page {validated}, rows {rows}");

        // Read whole, five million characters are megabytes on either provider.
        Assert.IsLessThan(64L * 1024, point, column);
        Assert.IsLessThan(256L * 1024, validated, column);
        Assert.IsLessThan(64L * 1024, rows, column);
    }
}
