using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using EccentricWare.Web3.Auditing;

namespace EccentricWare.Web3.Auditing.Benchmarks;

/// <summary>
/// Warmed append cost, measured apart from event construction: events are built once in setup and the benchmark only
/// calls WriteAsync. Distinct events cycle through a pool larger than the writer's capacity, so every append in the
/// eviction cases evicts exactly one older event (sustained eviction).
/// </summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 5, iterationCount: 15)]
public class AppendBenchmarks
{
    private const int PoolSize = 1024; // power of two, larger than the 256-event capacity
    private Web3AuditEvent[] _events = null!;
    private MemoryAuditWriter _evictByCount = null!;
    private MemoryAuditWriter _evictByBytes = null!;
    private MemoryAuditWriter _duplicate = null!;
    private int _next;

    [GlobalSetup]
    public void Setup()
    {
        _events = new Web3AuditEvent[PoolSize];
        for (int i = 0; i < PoolSize; i++)
        {
            _events[i] = BenchEvents.Create(i);
        }

        int size = _events[0].GetCanonicalEncodedSize();

        // Count binds: 256 events of about 0.5 KiB are far below 1 MiB.
        _evictByCount = BenchEvents.Writer(4096, 256, 1024 * 1024);

        // Bytes bind: room for 128 events by size while the count limit is 100,000.
        _evictByBytes = BenchEvents.Writer(size, 100_000, size * 128);

        // The same event again and again: the duplicate-retry path.
        _duplicate = BenchEvents.Writer(4096, 256, 1024 * 1024);
        _duplicate.WriteAsync(_events[0], CancellationToken.None).GetAwaiter().GetResult();

        // Fill both eviction writers so the measured appends are steady state.
        for (int i = 0; i < PoolSize; i++)
        {
            _evictByCount.WriteAsync(_events[i], CancellationToken.None).GetAwaiter().GetResult();
            _evictByBytes.WriteAsync(_events[i], CancellationToken.None).GetAwaiter().GetResult();
        }
    }

    [Benchmark(Description = "Append, evict one by count (steady state)")]
    public AuditReceipt AppendEvictByCount() =>
        _evictByCount.WriteAsync(_events[_next++ & (PoolSize - 1)], CancellationToken.None).GetAwaiter().GetResult();

    [Benchmark(Description = "Append, evict by bytes (steady state)")]
    public AuditReceipt AppendEvictByBytes() =>
        _evictByBytes.WriteAsync(_events[_next++ & (PoolSize - 1)], CancellationToken.None).GetAwaiter().GetResult();

    [Benchmark(Description = "Identical retry (duplicate, no new record)")]
    public AuditReceipt IdenticalRetry() =>
        _duplicate.WriteAsync(_events[0], CancellationToken.None).GetAwaiter().GetResult();

    [Benchmark(Description = "Canonical encoded size only")]
    public int EncodedSizeOnly() => _events[_next++ & (PoolSize - 1)].GetCanonicalEncodedSize();

    [Benchmark(Description = "Event construction and validation (not part of append)")]
    public Web3AuditEvent ConstructEvent() => BenchEvents.Create(_next++);
}
