using System.Diagnostics;
using System.Runtime.InteropServices;
using EccentricWare.Web3.Auditing;

namespace EccentricWare.Web3.Auditing.Benchmarks;

/// <summary>
/// Throughput of one shared <see cref="MemoryAuditWriter"/> under contention. Events are prebuilt, so the loop measures
/// WriteAsync only. Each case runs a short warm-up, then a fixed measured duration, at 1, 8 and 32 threads.
/// </summary>
internal static class ContendedScenario
{
    private const int SlicePerThread = 1024; // larger than the writer's 256-event capacity, so every distinct write evicts

    internal static void Run(double seconds)
    {
        Console.WriteLine($"Runtime: {RuntimeInformation.FrameworkDescription}, {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}");
        Console.WriteLine($"Logical processors: {Environment.ProcessorCount}; measured duration per case: {seconds:F1} s after a 1 s warm-up");
        Console.WriteLine();
        Console.WriteLine("| Mode | Threads | Total ops/s | Per-thread ops/s | Allocated B/op | Retained at end | Evicted | Duplicates |");
        Console.WriteLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
        foreach (string mode in new[] { "distinct, evicting", "same instance, duplicate", "equal instances, duplicate" })
        {
            foreach (int threads in new[] { 1, 8, 32 })
            {
                RunCase(mode, threads, seconds);
            }
        }
    }

    private static void RunCase(string mode, int threads, double seconds)
    {
        MemoryAuditWriter writer = BenchEvents.Writer(4096, 256, 1024 * 1024);

        // Prebuilt events: a private slice per thread for the evicting mode, one shared event for the same-instance mode,
        // and an equal but separately built event per thread for the equal-instance mode.
        Web3AuditEvent[][] slices = new Web3AuditEvent[threads][];
        Web3AuditEvent shared = BenchEvents.Create(0);
        for (int t = 0; t < threads; t++)
        {
            slices[t] = mode switch
            {
                "distinct, evicting" => [.. Enumerable.Range(t * SlicePerThread, SlicePerThread).Select(BenchEvents.Create)],
                "same instance, duplicate" => [shared],
                _ => [BenchEvents.Create(0)],
            };
        }

        // Retain the duplicate source once, so every measured write is a duplicate.
        if (mode != "distinct, evicting")
        {
            writer.WriteAsync(shared, CancellationToken.None).GetAwaiter().GetResult();
        }

        long[] ops = new long[threads];
        long[] allocated = new long[threads];
        using Barrier start = new(threads + 1);
        using CancellationTokenSource stopWarmup = new();
        bool measuring = false;
        bool stop = false;

        Thread[] workers = new Thread[threads];
        for (int t = 0; t < threads; t++)
        {
            int index = t;
            workers[t] = new Thread(() =>
            {
                Web3AuditEvent[] mine = slices[index];
                start.SignalAndWait();
                int i = 0;
                long count = 0;
                long allocBefore = 0;
                bool counted = false;
                while (!Volatile.Read(ref stop))
                {
                    if (!counted && Volatile.Read(ref measuring))
                    {
                        counted = true;
                        count = 0;
                        allocBefore = GC.GetAllocatedBytesForCurrentThread();
                    }

                    writer.WriteAsync(mine[i], CancellationToken.None).GetAwaiter().GetResult();
                    i = i + 1 == mine.Length ? 0 : i + 1;
                    count++;
                }

                ops[index] = count;
                allocated[index] = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            })
            { IsBackground = true };
            workers[t].Start();
        }

        start.SignalAndWait();
        Thread.Sleep(1000);
        Volatile.Write(ref measuring, true);
        Stopwatch clock = Stopwatch.StartNew();
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        Volatile.Write(ref stop, true);
        double elapsed = clock.Elapsed.TotalSeconds;
        foreach (Thread worker in workers)
        {
            worker.Join();
        }

        long totalOps = ops.Sum();
        MemoryAuditWriterStatistics s = writer.GetStatistics();
        Console.WriteLine($"| {mode} | {threads} | {totalOps / elapsed:N0} | {totalOps / elapsed / threads:N0} | {allocated.Sum() / (double)totalOps:F1} | {s.RetainedEvents} | {s.EvictedEvents:N0} | {s.DuplicateRetries:N0} |");
    }
}
