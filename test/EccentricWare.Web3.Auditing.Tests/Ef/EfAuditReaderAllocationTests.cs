using System.Data.Common;
using System.Globalization;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// What a read allocates. A page of rows may allocate a constant per call and, per further row, only the strings its provider
/// materialises: none on PostgreSQL, one per text column on SQLite.
/// </summary>
[TestClass]
public sealed class EfAuditReaderAllocationTests
{
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Token => TestContext.CancellationToken;

    // The fourteen columns of a row, with a value in every optional one. SQLite holds a boolean as an integer.
    private static object?[] Row(bool postgres) =>
    [
        "tenant-a", "evt-00000001", "security.engine", "op-000001", 3L, "attempt-1", "decision", 1_800_000_000_000L, "evt-00000000",
        "review", "notDispatched", postgres ? true : (object)1L, "0123456789abcdef", 1L,
    ];

    // ---- the decoder and the page fill, on one thread ----

    private static long SmallestBatch(SyntheticReader reader, bool postgres)
    {
        using AuditRowPage page = new(new AuditReadFilter("tenant-a"), 1000, postgres);
        AuditReadStatus status = AuditReadStatus.Success;
        long smallest = Allocations.SmallestBatch(i =>
        {
            if (i == 0)
            {
                page.Clear();
            }

            AuditReadStatus added = page.Add(reader);
            status = added == AuditReadStatus.Success ? status : added;
        });

        Assert.AreEqual(AuditReadStatus.Success, status);
        Assert.AreEqual(1000, page.Count);
        Assert.AreEqual("evt-00000000", page[999].GetParentEventId(), "the rows were decoded");
        return smallest;
    }

    [TestMethod]
    [Timeout(60_000)]
    public void DecodingARowFromStoredBytes_AllocatesNothing()
    {
        Assert.AreEqual(0L, SmallestBatch(new SyntheticReader(Row(postgres: true)), postgres: true));
    }

    [TestMethod]
    [Timeout(60_000)]
    public void DecodingARowFromStrings_AllocatesExactlyThoseStrings()
    {
        object?[] row = Row(postgres: false);
        SyntheticReader reader = new(row);
        int[] texts = [.. Enumerable.Range(0, row.Length).Where(i => row[i] is string)];
        long strings = Allocations.SmallestBatch(_ =>
        {
            foreach (int column in texts)
            {
                GC.KeepAlive(reader.GetString(column));
            }
        });

        Assert.IsGreaterThan(300_000L, strings, "ten strings for each of 1,000 rows");
        Assert.AreEqual(strings, SmallestBatch(reader, postgres: false));
    }

    // ---- end to end on SQLite, with a pooled factory as the budgets assume ----

    private static long StringBytes(string? value) => value is null ? 0 : (22 + (2L * value.Length) + 7) / 8 * 8;

    // The smallest difference across the call: other work in the process can only add to a difference.
    private static async Task<long> SmallestAsync(Func<Task> call)
    {
        long smallest = long.MaxValue;
        for (int i = 0; i < 20; i++)
        {
            long before = GC.GetTotalAllocatedBytes(precise: true);
            await call();
            smallest = Math.Min(smallest, GC.GetTotalAllocatedBytes(precise: true) - before);
        }

        return smallest;
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task OnSqlite_AFurtherRowAllocatesItsStringsOnly_AndACallAConstant()
    {
        await using SqliteReadHost host = new();
        List<Web3AuditEvent> events = [.. Enumerable.Range(0, 1001).Select(i => ReadEvents.Decision("tenant-a", ReadEvents.Id(i), at: i, parent: "evt-parent"))];
        await host.SeedAsync(events, Token);
        PooledDbContextFactory<AuditTestContext> factory = new(new DbContextOptionsBuilder<AuditTestContext>().UseSqlite(host.ConnectionString).Options);
        EfAuditReader<AuditTestContext> reader = ReadHost.Reader(factory);
        DateTimeOffset from = ReadEvents.At(0);
        DateTimeOffset to = ReadEvents.At(5000);

        async Task Rows(int size)
        {
            using AuditRowPage page = await reader.ReadRowsByTimeAsync("tenant-a", from, to, size, null, Token);
            Assert.IsTrue(page.Status == AuditReadStatus.Success && page.Count == size && page.HasMore);
        }

        async Task Events(int size)
        {
            AuditEventPage page = await reader.ReadEventsByTimeAsync("tenant-a", from, to, size, null, Token);
            Assert.IsTrue(page.Status == AuditReadStatus.Success && page.Events.Length == size && page.HasMore);
        }

        foreach (int size in new[] { 1, 1000 })
        {
            await Rows(size);
        }

        await Events(1);
        await Events(200);
        long floor = await SmallestAsync(() => Task.CompletedTask);
        long one = await SmallestAsync(() => Rows(1));
        long many = await SmallestAsync(() => Rows(1000));

        // Every text column of this event: ten strings, the requested scope's bytes being compared and not kept.
        Web3AuditEvent sample = events[500];
        long expected = new[] { sample.Scope, sample.EventId, sample.Producer, sample.OperationId, sample.AttemptId, "decision", sample.ParentEventId, "deny", null, "0123456789abcdef" }
            .Sum(StringBytes);
        long perRow = (many - one) / 999;
        TestContext.WriteLine($"floor {floor}, one row {one}, 1,000 rows {many}, per further row {perRow}, the row's strings {expected}");

        Assert.IsGreaterThanOrEqualTo(expected - 8, perRow, "the measurement sees the strings");
        Assert.IsLessThanOrEqualTo(expected + 8, perRow, "nothing per row beyond the strings");
        Assert.IsLessThanOrEqualTo((16 * 1024) + floor, one, "the constant of a call");

        // The validated path: each further event may add its column strings, the record string and at most the 1.5 KiB approved
        // for building the event.
        long firstEvent = await SmallestAsync(() => Events(1));
        long manyEvents = await SmallestAsync(() => Events(200));
        long perEvent = (manyEvents - firstEvent) / 199;
        long record = StringBytes(new string('r', sample.GetCanonicalEncodedSize()));
        TestContext.WriteLine($"one event {firstEvent}, 200 events {manyEvents}, per further event {perEvent}, strings {expected + record}");

        Assert.IsLessThanOrEqualTo(expected + record + 1536, perEvent);
        Assert.IsLessThanOrEqualTo((24 * 1024) + floor, firstEvent);
    }

    // ---- the accessor the PostgreSQL pages rest on ----

    // Npgsql 10.0.4 copies a text column's UTF-8 with GetBytes, and says a column's type with GetFieldType, and neither allocates.
    // A later version that refuses the one or allocates for either must be noticed: the pages' zero allocation per row depends on it.
    [TestMethod]
    [TestCategory(PostgresFixture.Category)]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task NpgsqlSaysTheTypeOfATextColumnAndCopiesItsBytes_WithoutAllocating()
    {
        PostgresServer server = await PostgresFixture.Durable.ServerAsync(Token);
        await using NpgsqlConnection connection = new(server.ConnectionString());
        await connection.OpenAsync(Token);
        await using NpgsqlCommand command = new(
            "SELECT 'evt-' || g, ('op-' || g)::character varying(64), 'abc'::character(16) FROM generate_series(1000, 1999) g", connection);
        byte[] buffer = new byte[128];

        long Measure(bool copy)
        {
            long smallest = long.MaxValue;
            for (int round = 0; round < 20; round++)
            {
                using NpgsqlDataReader reader = command.ExecuteReader();
                long bytes = 0;
                int rows = 0;
                long before = GC.GetAllocatedBytesForCurrentThread();
                while (reader.Read())
                {
                    rows++;
                    if (copy)
                    {
                        Assert.IsTrue(reader.GetFieldType(0) == typeof(string) && reader.GetFieldType(1) == typeof(string) && reader.GetFieldType(2) == typeof(string));
                        bytes += reader.GetBytes(0, 0, buffer, 0, 65) + reader.GetBytes(1, 0, buffer, 0, 65) + reader.GetBytes(2, 0, buffer, 0, 65);
                    }
                }

                smallest = Math.Min(smallest, GC.GetAllocatedBytesForCurrentThread() - before);
                Assert.AreEqual(1000, rows);
                Assert.AreEqual(copy ? 8000L + 7000 + 16_000 : 0, bytes);
            }

            return smallest;
        }

        long read = Measure(copy: false);
        long copied = Measure(copy: true);

        TestContext.WriteLine($"1,000 rows: {read} bytes to read, {copied} with three GetBytes a row");
        Assert.IsLessThan(1000L, copied - read, "less than a byte a row");
    }
}
