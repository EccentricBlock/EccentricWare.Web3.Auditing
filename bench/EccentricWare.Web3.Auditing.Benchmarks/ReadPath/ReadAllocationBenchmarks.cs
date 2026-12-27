using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Toolchains.InProcess.Emit;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using EccentricWare.Web3.Auditing.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace EccentricWare.Web3.Auditing.Benchmarks.ReadPath;

/// <summary>
/// The read benchmarks run in this process, so that one server serves every case and its password never leaves the process. The
/// figure to keep is the allocation; BenchmarkDotNet's mean here is a closed-loop time on whatever load the machine has.
/// </summary>
public sealed class ReadAllocationConfig : ManualConfig
{
    public ReadAllocationConfig()
    {
        // Never BenchmarkDotNet.Artifacts in the current directory: its log carries local paths.
        ArtifactsPath = Path.Combine("artifacts", "bdn");
        AddJob(Job.Default
            .WithToolchain(InProcessEmitToolchain.Instance)
            .WithLaunchCount(1)
            .WithWarmupCount(6)
            .WithIterationCount(8)
            .WithId("ReadInProcess"));
    }
}

/// <summary>One server and one small table for all the allocation cases: allocation does not depend on the size of the table.</summary>
internal sealed class AllocationTable
{
    internal const string Scope = "tenant-a";
    internal const string Operation = "op-big";
    internal const int Rows = 2_500;

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static PostgresServer? _server;
    private static string? _connectionString;

    internal static async Task<string> ConnectionStringAsync()
    {
        await Gate.WaitAsync();
        try
        {
            if (_connectionString is null)
            {
                _server = await ReadPathDatabase.StartServerAsync(CancellationToken.None);
                await ReadPathDatabase.CreateAsync(_server, "allocation", CancellationToken.None);
                string connectionString = _server.ConnectionString("allocation");
                await ReadPathDatabase.CopyAsync(
                    connectionString,
                    Enumerable.Range(0, Rows).Select(i => BenchEvents.Create(Scope, $"evt-{i:D8}", Operation, i, ReadPathDatabase.Base.AddMilliseconds(i), i)),
                    CancellationToken.None);
                await _server.ExecuteAsync("allocation", "VACUUM ANALYZE web3_audit_events", CancellationToken.None);
                _connectionString = connectionString;
            }

            return _connectionString;
        }
        finally
        {
            Gate.Release();
        }
    }

    internal static async Task StopAsync()
    {
        NpgsqlConnection.ClearAllPools();
        if (_server is not null)
        {
            await _server.DisposeAsync();
            _server = null;
            _connectionString = null;
        }
    }

    internal static async Task<EfAuditReader<BenchContext>> ReaderAsync(bool pooled)
    {
        string connectionString = await ConnectionStringAsync();
        IDbContextFactory<BenchContext> factory = pooled
            ? ReadPathDatabase.Pooled(connectionString)
            : new UnpooledFactory(ReadPathDatabase.Options(connectionString));
        return new EfAuditReader<BenchContext>(factory, new EfAuditReaderOptions());
    }
}

public abstract class ReadAllocationBase : IDisposable
{
    private readonly CancellationTokenSource _caller = new();

    [Params(true, false)]
    public bool Pooled { get; set; }

    private protected EfAuditReader<BenchContext> Reader { get; private set; } = null!;

    // A token that can be cancelled, as a request's is.
    private protected CancellationToken Token => _caller.Token;

    private protected async Task OpenAsync() => Reader = await AllocationTable.ReaderAsync(Pooled);

    private protected static int Check(AuditReadStatus status, int count, int expected) =>
        status == AuditReadStatus.Success && count == expected ? count : throw new InvalidOperationException($"The read was {status} with {count} items.");

    public void Dispose()
    {
        _caller.Dispose();
        GC.SuppressFinalize(this);
    }
}

[MemoryDiagnoser]
[Config(typeof(ReadAllocationConfig))]
public class PointReadAllocationBenchmarks : ReadAllocationBase
{
    [GlobalSetup]
    public Task Setup() => OpenAsync();

    [Benchmark]
    public async Task<int> PointRow()
    {
        using AuditRowPage page = await Reader.ReadRowAsync(AllocationTable.Scope, "evt-00000500", Token);
        return Check(page.Status, page.Count, 1);
    }

    [Benchmark]
    public async Task<int> PointEvent()
    {
        AuditEventPage page = await Reader.ReadEventAsync(AllocationTable.Scope, "evt-00000500", Token);
        return Check(page.Status, page.Events.Length, 1);
    }
}

/// <summary>Row pages, first and continuation (with a cursor). Every page has more rows after it, so each builds its next cursor.</summary>
[MemoryDiagnoser]
[Config(typeof(ReadAllocationConfig))]
public class RowPageAllocationBenchmarks : ReadAllocationBase
{
    private string _timeCursor = "";
    private string _operationCursor = "";

    [Params(1, 50, 1000)]
    public int Size { get; set; }

    [GlobalSetup]
    public async Task Setup()
    {
        await OpenAsync();
        using AuditRowPage byTime = await Reader.ReadRowsByTimeAsync(AllocationTable.Scope, From, To, Size, null, Token);
        _timeCursor = byTime.NextCursor!;
        using AuditRowPage byOperation = await Reader.ReadRowsByOperationAsync(AllocationTable.Scope, AllocationTable.Operation, Size, null, cancellationToken: Token);
        _operationCursor = byOperation.NextCursor!;
    }

    private static DateTimeOffset From => ReadPathDatabase.Base;

    private static DateTimeOffset To => ReadPathDatabase.Base.AddHours(1);

    [Benchmark]
    public Task<int> TimeFirst() => TimeAsync(null);

    [Benchmark]
    public Task<int> TimeNext() => TimeAsync(_timeCursor);

    [Benchmark]
    public Task<int> OperationFirst() => OperationAsync(null);

    [Benchmark]
    public Task<int> OperationNext() => OperationAsync(_operationCursor);

    private async Task<int> TimeAsync(string? cursor)
    {
        using AuditRowPage page = await Reader.ReadRowsByTimeAsync(AllocationTable.Scope, From, To, Size, cursor, Token);
        return Check(page.Status, page.Count, Size);
    }

    private async Task<int> OperationAsync(string? cursor)
    {
        using AuditRowPage page = await Reader.ReadRowsByOperationAsync(AllocationTable.Scope, AllocationTable.Operation, Size, cursor, cancellationToken: Token);
        return Check(page.Status, page.Count, Size);
    }
}

/// <summary>Validated pages of the representative 562-byte decision.</summary>
[MemoryDiagnoser]
[Config(typeof(ReadAllocationConfig))]
public class EventPageAllocationBenchmarks : ReadAllocationBase
{
    private string _cursor = "";

    [Params(1, 50, 200)]
    public int Size { get; set; }

    [GlobalSetup]
    public async Task Setup()
    {
        await OpenAsync();
        _cursor = (await Reader.ReadEventsByTimeAsync(AllocationTable.Scope, From, To, Size, null, Token)).NextCursor!;
    }

    private static DateTimeOffset From => ReadPathDatabase.Base;

    private static DateTimeOffset To => ReadPathDatabase.Base.AddHours(1);

    [Benchmark]
    public Task<int> TimeFirst() => TimeAsync(null);

    [Benchmark]
    public Task<int> TimeNext() => TimeAsync(_cursor);

    [Benchmark]
    public async Task<int> OperationFirst()
    {
        AuditEventPage page = await Reader.ReadEventsByOperationAsync(AllocationTable.Scope, AllocationTable.Operation, Size, null, cancellationToken: Token);
        return Check(page.Status, page.Events.Length, Size);
    }

    private async Task<int> TimeAsync(string? cursor)
    {
        AuditEventPage page = await Reader.ReadEventsByTimeAsync(AllocationTable.Scope, From, To, Size, cursor, Token);
        return Check(page.Status, page.Events.Length, Size);
    }
}

/// <summary>
/// The smallest allocation of any one call, for the same cases. BenchmarkDotNet's figure is a mean, which carries what else the
/// process allocated during an iteration (some hundred bytes a call here): more than a budget of 2 bytes a further row can bear.
/// The smallest difference of the process-wide counter across one call leaves that out.
/// </summary>
internal static class AllocationFloor
{
    private const int Warmup = 1_000;
    private const int Calls = 400;

    public static async Task RunAsync(Spikes.Output output)
    {
        foreach (bool pooled in new[] { true, false })
        {
            using PointReadAllocationBenchmarks point = new() { Pooled = pooled };
            await point.Setup();
            await MeasureAsync(output, "PointRead", "PointRow", pooled, 1, point.PointRow);
            await MeasureAsync(output, "PointRead", "PointEvent", pooled, 1, point.PointEvent);

            foreach (int size in new[] { 1, 50, 1000 })
            {
                using RowPageAllocationBenchmarks rows = new() { Pooled = pooled, Size = size };
                await rows.Setup();
                await MeasureAsync(output, "RowPage", "TimeFirst", pooled, size, rows.TimeFirst);
                await MeasureAsync(output, "RowPage", "TimeNext", pooled, size, rows.TimeNext);
                await MeasureAsync(output, "RowPage", "OperationFirst", pooled, size, rows.OperationFirst);
                await MeasureAsync(output, "RowPage", "OperationNext", pooled, size, rows.OperationNext);
            }

            foreach (int size in new[] { 1, 50, 200 })
            {
                using EventPageAllocationBenchmarks events = new() { Pooled = pooled, Size = size };
                await events.Setup();
                await MeasureAsync(output, "EventPage", "TimeFirst", pooled, size, events.TimeFirst);
                await MeasureAsync(output, "EventPage", "TimeNext", pooled, size, events.TimeNext);
                await MeasureAsync(output, "EventPage", "OperationFirst", pooled, size, events.OperationFirst);
            }
        }
    }

    private static async Task MeasureAsync(Spikes.Output output, string name, string method, bool pooled, int size, Func<Task<int>> call)
    {
        for (int i = 0; i < Warmup; i++)
        {
            await call();
        }

        long[] bytes = new long[Calls];
        for (int i = 0; i < Calls; i++)
        {
            long before = GC.GetTotalAllocatedBytes(precise: true);
            await call();
            bytes[i] = GC.GetTotalAllocatedBytes(precise: true) - before;
        }

        Array.Sort(bytes);
        output.Line(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"floor class={name} method={method} pooled={pooled} size={size} bytes_min={bytes[0]} bytes_median={bytes[Calls / 2]} calls={Calls}"));
    }
}
