using System.Globalization;
using EccentricWare.Web3.Auditing.Benchmarks.Spikes;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using EccentricWare.Web3.Auditing.Tests.TestSupport;

namespace EccentricWare.Web3.Auditing.Benchmarks.ReadPath;

/// <summary>One kind of read with prepared arguments. <see cref="Call"/> takes any number and fails unless the page is as expected.</summary>
internal sealed record ReadScenario(string Name, string Distribution, Func<int, ValueTask> Call);

/// <summary>
/// The table of the workload model and the reads made on it: one hot scope of 1,000,000 rows and 10,000 scopes of 100 rows,
/// stored in time order and alternating, so that the rows of a small scope lie on separate pages. The hot scope's first 100,000
/// rows form 20 operations of 5,000 items and the rest operations of 100; a small scope has two operations of 50.
/// </summary>
internal sealed class ReadWorkload
{
    internal const string Database = "reads";
    private const string Hot = "tenant-hot";
    private const int HotRows = 1_000_000;
    private const int Tenants = 10_000;
    private const int BigRows = 100_000;
    private const int BigOperationRows = 5_000;
    private const int Requests = 1 << 16;
    private const int Cursors = 1 << 11;

    private static ReadWorkload? _loaded;

    private ReadWorkload(string connectionString, EfAuditReader<BenchContext> reader, List<ReadScenario> scenarios)
    {
        ConnectionString = connectionString;
        Reader = reader;
        Scenarios = scenarios;
    }

    public string ConnectionString { get; }

    public EfAuditReader<BenchContext> Reader { get; }

    public List<ReadScenario> Scenarios { get; }

    public ReadScenario this[string name, string distribution] => Scenarios.Single(s => s.Name == name && s.Distribution == distribution);

    public static async Task<ReadWorkload> LoadAsync(Output output, PostgresServer server, CancellationToken ct)
    {
        if (_loaded is not null)
        {
            return _loaded;
        }

        await ReadPathDatabase.CreateAsync(server, Database, ct);
        string connectionString = server.ConnectionString(Database);
        output.Line($"loading rows={2 * HotRows} hot_scope_rows={HotRows} small_scopes={Tenants} small_scope_rows={HotRows / Tenants} load={Output.Load()}");
        await ReadPathDatabase.CopyAsync(connectionString, Rows(), ct);
        await server.ExecuteAsync(Database, "VACUUM ANALYZE web3_audit_events", ct, 3600);
        await server.ExecuteAsync(Database, "CHECKPOINT", ct);
        string size = (await server.QueryAsync(Database, "SELECT count(*), pg_table_size('web3_audit_events'), pg_indexes_size('web3_audit_events'), round(avg(octet_length(record))) FROM web3_audit_events", ct))[0];
        output.Line($"loaded rows | table_bytes | index_bytes | mean_record_bytes: {size}");

        EfAuditReader<BenchContext> reader = new(ReadPathDatabase.Pooled(connectionString), new EfAuditReaderOptions());
        return _loaded = new ReadWorkload(connectionString, reader, await ScenariosAsync(reader, ct));
    }

    private static IEnumerable<Web3AuditEvent> Rows()
    {
        for (int i = 0; i < HotRows; i++)
        {
            DateTimeOffset at = ReadPathDatabase.Base.AddMilliseconds(i);
            yield return BenchEvents.Create(Hot, EventId(i), i < BigRows ? BigOperation(i / BigOperationRows) : Operation(i / 100), i < BigRows ? i % BigOperationRows : i % 100, at, i);

            int tenant = i % Tenants;
            int row = i / Tenants;
            yield return BenchEvents.Create(Tenant(tenant), SmallId(row), string.Create(CultureInfo.InvariantCulture, $"op-{row / 50}"), row % 50, at, i);
        }
    }

    private static string EventId(int i) => string.Create(CultureInfo.InvariantCulture, $"evt-{i:D8}");

    private static string SmallId(int row) => string.Create(CultureInfo.InvariantCulture, $"s-{row:D3}");

    private static string Tenant(int tenant) => string.Create(CultureInfo.InvariantCulture, $"t-{tenant:D5}");

    private static string Operation(int number) => string.Create(CultureInfo.InvariantCulture, $"op-{number:D6}");

    private static string BigOperation(int number) => string.Create(CultureInfo.InvariantCulture, $"big-{number:D2}");

    private static async Task<List<ReadScenario>> ScenariosAsync(EfAuditReader<BenchContext> reader, CancellationToken ct)
    {
        Random random = new(1);
        string[] hotIds = new string[Requests];
        (string Scope, string Id)[] smallIds = new (string, string)[Requests];
        string[] hotOperations = new string[Requests];
        (string Scope, string Operation)[] smallOperations = new (string, string)[Requests];
        string[] tenants = new string[Requests];
        for (int i = 0; i < Requests; i++)
        {
            hotIds[i] = EventId(random.Next(HotRows));
            smallIds[i] = (Tenant(random.Next(Tenants)), SmallId(random.Next(HotRows / Tenants)));
            hotOperations[i] = Operation(random.Next(BigRows / 100, HotRows / 100));
            smallOperations[i] = (Tenant(random.Next(Tenants)), "op-" + random.Next(2).ToString(CultureInfo.InvariantCulture));
            tenants[i] = Tenant(random.Next(Tenants));
        }

        DateTimeOffset start = ReadPathDatabase.Base;
        DateTimeOffset end = start.AddHours(1);

        // Page requests: half are first pages and half continue from a cursor a first page gave.
        async Task<PageRequest[]> PagesAsync(Func<int, PageRequest> first, Func<PageRequest, ValueTask<AuditRowPage>> read)
        {
            PageRequest[] requests = new PageRequest[2 * Cursors];
            for (int i = 0; i < Cursors; i++)
            {
                PageRequest request = first(i);
                using AuditRowPage page = await read(request);
                requests[2 * i] = request;
                requests[(2 * i) + 1] = request with { Cursor = page.NextCursor ?? throw new InvalidOperationException($"The first page was {page.Status} with {page.Count} rows and no cursor.") };
            }

            return requests;
        }

        DateTimeOffset HotFrom(int size) => start.AddMilliseconds(random.Next(HotRows - (2 * size) - 1));

        PageRequest[] time50 = await PagesAsync(
            _ => new(Hot, "", HotFrom(50), 0, null),
            r => reader.ReadRowsByTimeAsync(r.Scope, r.From, end, 50, r.Cursor, ct));
        PageRequest[] time1000 = await PagesAsync(
            _ => new(Hot, "", HotFrom(1000), 0, null),
            r => reader.ReadRowsByTimeAsync(r.Scope, r.From, end, 1000, r.Cursor, ct));
        PageRequest[] smallTime50 = await PagesAsync(
            i => new(tenants[i], "", start, 0, null),
            r => reader.ReadRowsByTimeAsync(r.Scope, r.From, end, 50, r.Cursor, ct));
        PageRequest[] operation50 = await PagesAsync(
            i => new(Hot, hotOperations[i], default, 0, null),
            r => reader.ReadRowsByOperationAsync(r.Scope, r.Operation, 50, r.Cursor, cancellationToken: ct));
        // Not comparable with time1000 above: these pages come only from the first BigRows rows of the hot scope, those from all of it,
        // so the by-time pages touch more of the table than the cache holds (docs/performance.md, reads on PostgreSQL).
        PageRequest[] operation1000 = await PagesAsync(
            _ => new(Hot, BigOperation(random.Next(BigRows / BigOperationRows)), default, random.Next(BigOperationRows - 2001), null),
            r => reader.ReadRowsByOperationAsync(r.Scope, r.Operation, 1000, r.Cursor, r.MinItem, cancellationToken: ct));

        static void Check(AuditReadStatus status, int count, int expected)
        {
            if (status != AuditReadStatus.Success || count != expected)
            {
                throw new InvalidOperationException($"The read was {status} with {count} items, not {expected}.");
            }
        }

        async ValueTask Rows(ValueTask<AuditRowPage> read, int expected)
        {
            using AuditRowPage page = await read;
            Check(page.Status, page.Count, expected);
        }

        async ValueTask Events(ValueTask<AuditEventPage> read, int expected)
        {
            AuditEventPage page = await read;
            Check(page.Status, page.Events.Length, expected);
        }

        ReadScenario TimeRows(string name, string distribution, PageRequest[] requests, int size) => new(name, distribution, i =>
        {
            PageRequest r = requests[i & (requests.Length - 1)];
            return Rows(reader.ReadRowsByTimeAsync(r.Scope, r.From, end, size, r.Cursor, ct), size);
        });

        ReadScenario TimeEvents(string distribution, PageRequest[] requests) => new("time_events_50", distribution, i =>
        {
            PageRequest r = requests[i & (requests.Length - 1)];
            return Events(reader.ReadEventsByTimeAsync(r.Scope, r.From, end, 50, r.Cursor, ct), 50);
        });

        ReadScenario OperationRows(string name, PageRequest[] requests, int size) => new(name, "hot", i =>
        {
            PageRequest r = requests[i & (requests.Length - 1)];
            return Rows(reader.ReadRowsByOperationAsync(r.Scope, r.Operation, size, r.Cursor, r.MinItem, cancellationToken: ct), size);
        });

        return
        [
            new("point_row", "hot", i => Rows(reader.ReadRowAsync(Hot, hotIds[i & (Requests - 1)], ct), 1)),
            new("point_row", "small", i => Rows(reader.ReadRowAsync(smallIds[i & (Requests - 1)].Scope, smallIds[i & (Requests - 1)].Id, ct), 1)),
            OperationRows("operation_rows_50", operation50, 50),
            new("operation_rows_50", "small", i => Rows(reader.ReadRowsByOperationAsync(smallOperations[i & (Requests - 1)].Scope, smallOperations[i & (Requests - 1)].Operation, 50, cancellationToken: ct), 50)),
            TimeRows("time_rows_50", "hot", time50, 50),
            TimeRows("time_rows_50", "small", smallTime50, 50),
            OperationRows("operation_rows_1000", operation1000, 1000),
            TimeRows("time_rows_1000", "hot", time1000, 1000),
            new("point_event", "hot", i => Events(reader.ReadEventAsync(Hot, hotIds[i & (Requests - 1)], ct), 1)),
            TimeEvents("hot", time50),
            TimeEvents("small", smallTime50),
            new("operation_events_50", "hot", i =>
            {
                PageRequest r = operation50[i & (operation50.Length - 1)];
                return Events(reader.ReadEventsByOperationAsync(r.Scope, r.Operation, 50, r.Cursor, cancellationToken: ct), 50);
            }),
        ];
    }

    private sealed record PageRequest(string Scope, string Operation, DateTimeOffset From, int MinItem, string? Cursor);
}
