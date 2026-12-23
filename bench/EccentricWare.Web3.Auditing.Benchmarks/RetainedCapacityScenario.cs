using System.Diagnostics;
using System.Runtime.InteropServices;
using EccentricWare.Web3.Auditing;

namespace EccentricWare.Web3.Auditing.Benchmarks;

/// <summary>
/// Sustained eviction: writes a million freshly built events through a writer whose limits stay fixed, then reports what
/// is retained, how much the loss counters say was dropped, and what the managed heap actually holds, so the encoded-byte
/// budget can be compared with real memory. Event construction is outside the timed and allocation-counted write loop.
/// </summary>
internal static class RetainedCapacityScenario
{
    internal static void Run(int writes)
    {
        Console.WriteLine($"Runtime: {RuntimeInformation.FrameworkDescription}, {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}");
        Console.WriteLine($"Server GC: {System.Runtime.GCSettings.IsServerGC}, logical processors: {Environment.ProcessorCount}");
        Console.WriteLine($"Writes per case: {writes:N0}");
        Console.WriteLine();
        RunCase("default limits (4 KiB / 256 events / 1 MiB), count binds", 4096, 256, 1024 * 1024, writes);
        int size = BenchEvents.Create(0).GetCanonicalEncodedSize();
        RunCase($"byte-bound (limit {size * 100} bytes = 100 events of {size} bytes, count limit 100,000)", size, 100_000, size * 100, writes);
    }

    private static void RunCase(string name, int maxEventBytes, int maxEvents, int maxTotalBytes, int writes)
    {
        // Pre-build the events so the timed loop measures the append only. The pool is larger than capacity.
        const int Pool = 4096;
        Web3AuditEvent[] events = new Web3AuditEvent[Pool];
        for (int i = 0; i < Pool; i++)
        {
            events[i] = BenchEvents.Create(i);
        }

        // Pass 1: append cost and allocation per append, events prebuilt and shared.
        MemoryAuditWriter timed = BenchEvents.Writer(maxEventBytes, maxEvents, maxTotalBytes);
        // Warm up well past the tiered-JIT promotion threshold, then pause so the background tier-1 compile can finish.
        for (int round = 0; round < 2; round++)
        {
            for (int i = 0; i < 1_000_000; i++)
            {
                timed.WriteAsync(events[i & (Pool - 1)], CancellationToken.None).GetAwaiter().GetResult();
            }

            Thread.Sleep(500);
        }

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        int gen0Before = GC.CollectionCount(0);
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < writes; i++)
        {
            timed.WriteAsync(events[i & (Pool - 1)], CancellationToken.None).GetAwaiter().GetResult();
        }

        long elapsedTicks = Stopwatch.GetTimestamp() - start;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        int gen0 = GC.CollectionCount(0) - gen0Before;
        MemoryAuditWriterStatistics s = timed.GetStatistics();

        // Pass 2: managed heap held by the retained events. Each event is built fresh, so the writer is the only owner.
        events = null!;
        timed = null!;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long heapBefore = GC.GetTotalMemory(true);
        MemoryAuditWriter writer = BenchEvents.Writer(maxEventBytes, maxEvents, maxTotalBytes);
        for (int i = 0; i < writes; i++)
        {
            writer.WriteAsync(BenchEvents.Create(i), CancellationToken.None).GetAwaiter().GetResult();
        }

        long heapAfter = GC.GetTotalMemory(true);
        MemoryAuditWriterStatistics f = writer.GetStatistics();
        long heapPerRetained = f.RetainedEvents == 0 ? 0 : (heapAfter - heapBefore) / f.RetainedEvents;

        Console.WriteLine($"Case: {name}");
        Console.WriteLine($"  append pass ({writes:N0} appends of prebuilt events, one eviction per append):");
        Console.WriteLine($"    mean time per append: {elapsedTicks * 1e9 / Stopwatch.Frequency / writes:F1} ns");
        Console.WriteLine($"    allocated per append: {allocated / (double)writes:F1} B (GC.GetAllocatedBytesForCurrentThread, single thread)");
        Console.WriteLine($"    gen0 collections during pass: {gen0}");
        Console.WriteLine($"    retained: {s.RetainedEvents} events, {s.RetainedEncodedBytes:N0} encoded bytes; evicted: {s.EvictedEvents:N0} events, {s.EvictedEncodedBytes:N0} bytes");
        Console.WriteLine($"  retained-heap pass ({writes:N0} freshly built events, only the retained ones survive):");
        Console.WriteLine($"    retained: {f.RetainedEvents} events, {f.RetainedEncodedBytes:N0} encoded bytes; evicted: {f.EvictedEvents:N0}");
        Console.WriteLine($"    managed heap growth after forced GC: {heapAfter - heapBefore:N0} B ({heapPerRetained:N0} B per retained event, against {(f.RetainedEvents == 0 ? 0 : f.RetainedEncodedBytes / f.RetainedEvents):N0} encoded B)");
        Console.WriteLine($"    working set now: {Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024):N0} MiB (includes runtime and benchmark overhead; not attributable to the writer)");
        GC.KeepAlive(writer);
        Console.WriteLine();
    }
}
