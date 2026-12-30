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

    // ---- the approved budgets, end to end on PostgreSQL ----

    // One read, of rows or of validated events, and how many it must return.
    private readonly record struct Read(string Name, int Count, Func<ValueTask<AuditRowPage>>? Rows = null, Func<ValueTask<AuditEventPage>>? Events = null);

    private const int BudgetRounds = 7;
    private const int BudgetSamples = 40;

    // The representative event of the benchmarks (bench BenchEvents), which the budget of a validated event is approved for.
    private static Web3AuditEvent Representative(string scope, int n) => new(
        Web3AuditEventKind.Decision, scope, "security.engine", ReadEvents.Id(n), "op-1", 0, "attempt-1", ReadEvents.At(n),
        disposition: AuditDisposition.Deny, comparison: AuditComparison.Mismatch, actionWithheld: true, expectationLink: AuditExpectationLink.Linked,
        requestReference: "req:" + n.ToString("D8", CultureInfo.InvariantCulture), expectationReference: "order:77", policyReference: "policy:pilot-1",
        factsReference: "facts:rev-12", engineReference: "engine:0.1", packReference: "pack:erc20", findingCodes: ["AMOUNT_MISMATCH", "TX-01"],
        gapCodes: ["PRIOR_ALLOWANCE_MISSING"], evidenceReferences: ["evidence:capture-17", "evidence:facts-12"]);

    // What the process allocates across one call of each read. The reads are taken in turn, so that they meet the same process, and
    // no method of the test's own is awaited round a read, which would allocate with it. A read lands on one of two levels about
    // 1.3 KiB apart, sometimes for a whole run (AllocationSamples), so the lowest round's median is the one judged.
    private async Task<Dictionary<string, long>> MedianBytesAsync(Read[] reads)
    {
        long[][] samples = [.. reads.Select(_ => new long[BudgetSamples])];
        long[] lowest = [.. reads.Select(_ => long.MaxValue)];

        // The rounds before 0 warm up and are not kept: code that the runtime has not yet recompiled allocates more, and it
        // recompiles in the background, so the last of them follows a pause.
        for (int round = -3; round < BudgetRounds; round++)
        {
            if (round == -1)
            {
                await Task.Delay(500, Token);
            }

            for (int i = 0; i < BudgetSamples; i++)
            {
                for (int r = 0; r < reads.Length; r++)
                {
                    Read read = reads[r];
                    AuditReadStatus status;
                    int count;
                    long before = GC.GetTotalAllocatedBytes(precise: true);
                    if (read.Rows is not null)
                    {
                        using AuditRowPage page = await read.Rows();
                        (status, count) = (page.Status, page.Count);
                    }
                    else
                    {
                        AuditEventPage page = await read.Events!();
                        (status, count) = (page.Status, page.Events.Length);
                    }

                    samples[r][i] = GC.GetTotalAllocatedBytes(precise: true) - before;
                    if (status != AuditReadStatus.Success || count != read.Count)
                    {
                        Assert.Fail($"{read.Name}: {status}, {count} of {read.Count}");
                    }
                }
            }

            for (int r = 0; round >= 0 && r < reads.Length; r++)
            {
                lowest[r] = Math.Min(lowest[r], AllocationSamples.Summarise(samples[r]).Median);
            }
        }

        return reads.Select((read, r) => (read.Name, Bytes: lowest[r])).ToDictionary(x => x.Name, x => x.Bytes);
    }

    // Holds, on PostgreSQL with a factory that pools, what a continuous integration runner can hold of the budgets the maintainer
    // approved (decision log, "Proposed budgets"): a point lookup 4 KiB; a page of 50 rows 6 KiB; validated events 8 KiB and 1.5 KiB a
    // further event; and that a further row allocates no object. The approved 2 B a further row and 8 KiB for 1,000 rows are measured by
    // the benchmarks on loopback and are not asserted here: where rows reach the reader in pieces, as on the CI runners, each wait costs
    // about 184 B, which came to 2.8 B a row there. No object is under 24 B, so 8 B a row still fails for one allocated for every row.
    // For a Release build, which is what is shipped and what CI tests. A reader with a warning logger is held to the same.
    [TestMethod]
    [TestCategory(PostgresFixture.Category)]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OnPostgres_ARead_StaysInsideItsApprovedAllocationBudgets(bool logged)
    {
#if DEBUG
        Assert.Inconclusive("The budgets are of a Release build.");
#endif
        await using PostgresReadHost host = await PostgresReadHost.CreateAsync(typeof(EfAuditReaderAllocationTests), Token);
        await host.SeedAsync(Enumerable.Range(0, 1001).Select(i => Representative(host.Scope, i)), Token);
        PooledDbContextFactory<AuditTestContext> factory = new(new DbContextOptionsBuilder<AuditTestContext>().UseNpgsql(host.Pg.ConnectionString).Options);
        EfAuditReader<AuditTestContext> reader = ReadHost.Reader(factory, new EfAuditReaderOptions { Logger = logged ? new DiscardingLogger() : null });
        string scope = host.Scope;
        string id = ReadEvents.Id(500);
        DateTimeOffset from = ReadEvents.At(0);
        DateTimeOffset to = ReadEvents.At(5000);

        Read ByTime(int size) => new($"time {size}", size, Rows: () => reader.ReadRowsByTimeAsync(scope, from, to, size, null, Token));
        Read ByOperation(int size) => new($"operation {size}", size, Rows: () => reader.ReadRowsByOperationAsync(scope, "op-1", size, cancellationToken: Token));
        Read EventsByTime(int size) => new($"events {size}", size, Events: () => reader.ReadEventsByTimeAsync(scope, from, to, size, null, Token));

        Dictionary<string, long> bytes = await MedianBytesAsync(
        [
            new("point", 1, Rows: () => reader.ReadRowAsync(scope, id, Token)),
            ByTime(1), ByTime(50), ByTime(1000),
            ByOperation(1), ByOperation(50), ByOperation(1000),
            new("validated point", 1, Events: () => reader.ReadEventAsync(scope, id, Token)),
            EventsByTime(1), EventsByTime(50),
        ]);

        TestContext.WriteLine($"logged {logged}: {string.Join(", ", bytes.Select(b => $"{b.Key} {b.Value}"))}");
        List<string> over = [];

        void AtMost(string what, double measured, double budget)
        {
            if (measured > budget)
            {
                over.Add(string.Create(CultureInfo.InvariantCulture, $"{what}: {measured:0.#} B, budget {budget:0} B"));
            }
        }

        AtMost("a point lookup", bytes["point"], 4 * 1024);
        foreach (string kind in new[] { "time", "operation" })
        {
            foreach ((int size, int budget) in new[] { (50, 6 * 1024), (1000, 16 * 1024) })
            {
                AtMost($"a page of {size} rows by {kind}", bytes[$"{kind} {size}"], budget);
                AtMost($"a further row by {kind}, to {size}", (bytes[$"{kind} {size}"] - bytes[$"{kind} 1"]) / (size - 1.0), 8);
            }
        }

        double perEvent = (bytes["events 50"] - bytes["events 1"]) / 49.0;
        AtMost("a further validated event", perEvent, 1536);
        AtMost("a validated point lookup", bytes["validated point"], 8 * 1024);
        AtMost("a page of validated events, without its events", bytes["events 1"] - perEvent, 8 * 1024);
        Assert.IsEmpty(over, string.Join("; ", over));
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
