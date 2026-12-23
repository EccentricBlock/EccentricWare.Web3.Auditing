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
    private Web3AuditEvent _equalTwin = null!;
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
        _equalTwin = BenchEvents.Create(0); // equal to _events[0] but a different instance: no ReferenceEquals shortcut
        _equalTwin.GetCanonicalEncodedSize(); // a rebuilt event pays its first size pass once; warm it so the benchmark isolates the retry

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

    [Benchmark(Description = "Duplicate retry, same instance (ReferenceEquals shortcut)")]
    public AuditReceipt DuplicateSameInstance() =>
        _duplicate.WriteAsync(_events[0], CancellationToken.None).GetAwaiter().GetResult();

    [Benchmark(Description = "Duplicate retry, equal but distinct instance (full content comparison)")]
    public AuditReceipt DuplicateEqualInstance() =>
        _duplicate.WriteAsync(_equalTwin, CancellationToken.None).GetAwaiter().GetResult();

    [Benchmark(Description = "Cached size read (already computed)")]
    public int EncodedSizeCached() => _events[_next++ & (PoolSize - 1)].GetCanonicalEncodedSize();

    [Benchmark(Description = "Cached fingerprint read (already computed)")]
    public ulong FingerprintCached() => _events[_next++ & (PoolSize - 1)].ContentFingerprint;

    [Benchmark(Baseline = true, Description = "Construct one event (interpolated strings and fresh arrays included)")]
    public Web3AuditEvent ConstructEvent() => BenchEvents.Create(_next++);

    [Benchmark(Description = "Construct one event and run its first size and fingerprint pass")]
    public int ConstructEventAndFirstPass()
    {
        Web3AuditEvent e = BenchEvents.Create(_next++);
        return e.GetCanonicalEncodedSize();
    }

    [Benchmark(Description = "Construct a new event and append it, evicting one (first pass included)")]
    public AuditReceipt ConstructAndAppendEvict() =>
        _evictByCount.WriteAsync(BenchEvents.Create(1_000_000 + _next++), CancellationToken.None).GetAwaiter().GetResult();
}
