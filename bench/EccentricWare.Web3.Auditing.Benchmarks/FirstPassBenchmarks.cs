using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using EccentricWare.Web3.Auditing;

namespace EccentricWare.Web3.Auditing.Benchmarks;

/// <summary>
/// The cold cost of an event, isolated: each iteration is preceded by an unmeasured setup that builds a batch of fresh events
/// whose canonical size and fingerprint have not been computed. The measured call touches each event once. This measures the
/// first pass directly instead of as the difference of two noisy means. Construction is not in the measured region.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 3, iterationCount: 25, invocationCount: Batch, id: "FirstPass")]
public class FirstPassBenchmarks
{
    private const int Batch = 4096;
    private Web3AuditEvent[] _fresh = null!;
    private MemoryAuditWriter _writer = null!;
    private int _next;

    [GlobalSetup(Target = nameof(FirstAppendOfAFreshEvent))]
    public void SetupWriter()
    {
        // A writer at steady state, so each measured append evicts one event.
        _writer = BenchEvents.Writer(4096, 256, 1024 * 1024);
        for (int i = 0; i < 1024; i++)
        {
            _writer.WriteAsync(BenchEvents.Create(i), CancellationToken.None).GetAwaiter().GetResult();
        }
    }

    [IterationSetup]
    public void BuildFreshEvents()
    {
        _fresh = new Web3AuditEvent[Batch];
        for (int i = 0; i < Batch; i++)
        {
            _fresh[i] = BenchEvents.Create(2_000_000 + i);
        }

        // Settle the batch before timing so a collection triggered by building it is not charged to the measured call.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        _next = 0;
    }

    [Benchmark(Description = "First size and fingerprint pass on a fresh 562-byte event")]
    public int FirstSizeAndFingerprintPass() => _fresh[_next++].GetCanonicalEncodedSize();

    [Benchmark(Description = "First append of a fresh event, evicting one (first pass plus append, construction excluded)")]
    public AuditReceipt FirstAppendOfAFreshEvent() =>
        _writer.WriteAsync(_fresh[_next++], CancellationToken.None).GetAwaiter().GetResult();
}
