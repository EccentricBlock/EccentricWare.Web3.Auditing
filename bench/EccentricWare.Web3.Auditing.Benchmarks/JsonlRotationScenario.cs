using System.Diagnostics;
using System.Runtime.InteropServices;
using EccentricWare.Web3.Auditing;

namespace EccentricWare.Web3.Auditing.Benchmarks;

/// <summary>
/// Retained behaviour of the JSONL writer under rotation. A small file size and a small quota make the writer rotate and delete
/// many times. Pass 1 times the writes and counts allocation and garbage collections with no other work in the loop. Pass 2 lists
/// the directory after every write and checks that the bytes on disk never exceed the quota. Pass 2 is the independent check: the
/// "balance" line of pass 1 adds up the writer's own statistics against one another, so it checks the bookkeeping and not the disk.
/// Event construction and the first size and fingerprint pass are outside both passes.
/// </summary>
internal static class JsonlRotationScenario
{
    private const long MaxFileBytes = 64 * 1024;
    private const long MaxTotalBytes = 256 * 1024;
    private const int Pool = 4096; // larger than the 256-key deduplication window, so no write is a duplicate retry

    internal static void Run(int writes)
    {
        Console.WriteLine($"Runtime: {RuntimeInformation.FrameworkDescription}, {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}");
        Console.WriteLine($"Server GC: {System.Runtime.GCSettings.IsServerGC}, logical processors: {Environment.ProcessorCount}");
        Console.WriteLine($"Scratch directory variable {BenchDirectory.VariableName}: {(Environment.GetEnvironmentVariable(BenchDirectory.VariableName) is { Length: > 0 } ? "set" : "not set (system temporary directory)")}");

        Web3AuditEvent[] events = new Web3AuditEvent[Pool];
        for (int i = 0; i < Pool; i++)
        {
            events[i] = BenchEvents.Create(i);
            events[i].GetCanonicalEncodedSize();
        }

        int recordBytes = events[0].GetCanonicalEncodedSize();
        Console.WriteLine($"Writes per pass: {writes:N0}; event record {recordBytes} bytes (a line is {recordBytes + 1}); MaxFileBytes {MaxFileBytes:N0}; MaxTotalBytes {MaxTotalBytes:N0}; default MaxFileAge (30 days)");
        Console.WriteLine();

        // Warm up the code and the tiered JIT on another writer and directory, then pause so the background compile can finish.
        using (BenchDirectory warm = new("eccentricware-bench-rotation-warm-"))
        using (JsonlAuditWriter warmWriter = NewWriter(warm.FullPath))
        {
            for (int i = 0; i < 100_000; i++)
            {
                warmWriter.WriteAsync(events[i & (Pool - 1)], CancellationToken.None).GetAwaiter().GetResult();
            }
        }

        Thread.Sleep(500);

        Timed(events, writes);
        Verified(events, writes);
    }

    private static JsonlAuditWriter NewWriter(string directory) => new(new JsonlAuditWriterOptions
    {
        DirectoryPath = directory,
        MaxFileBytes = MaxFileBytes,
        MaxTotalBytes = MaxTotalBytes,
    });

    private static void Timed(Web3AuditEvent[] events, int writes)
    {
        using BenchDirectory directory = new("eccentricware-bench-rotation-");
        using JsonlAuditWriter writer = NewWriter(directory.FullPath);
        long notAccepted = 0;

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        int gen0 = GC.CollectionCount(0);
        int gen1 = GC.CollectionCount(1);
        int gen2 = GC.CollectionCount(2);
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < writes; i++)
        {
            AuditReceipt receipt = writer.WriteAsync(events[i & (Pool - 1)], CancellationToken.None).GetAwaiter().GetResult();
            if (receipt.Status != AuditReceiptStatus.Accepted)
            {
                notAccepted++;
            }
        }

        long ticks = Stopwatch.GetTimestamp() - start;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        gen0 = GC.CollectionCount(0) - gen0;
        gen1 = GC.CollectionCount(1) - gen1;
        gen2 = GC.CollectionCount(2) - gen2;
        JsonlAuditWriterStatistics s = writer.GetStatistics();
        (int files, long bytes) = OnDisk(directory.FullPath);

        Console.WriteLine("Pass 1: timed writes (nothing else in the loop)");
        Console.WriteLine($"  mean time per append, rotation and deletion included: {ticks * 1e9 / Stopwatch.Frequency / writes:F1} ns");
        Console.WriteLine($"  allocated per append: {allocated / (double)writes:F1} B (GC.GetAllocatedBytesForCurrentThread, single thread)");
        Console.WriteLine($"  garbage collections during the pass: gen0 {gen0}, gen1 {gen1}, gen2 {gen2}");
        Console.WriteLine($"  appended: {s.AppendedEvents:N0} events, {s.AppendedBytes:N0} bytes; receipts other than ACCEPTED: {notAccepted:N0}");
        Console.WriteLine($"  files created: {s.FilesCreated:N0}; rotations: {s.FilesCreated - 1:N0}");
        Console.WriteLine($"  quota deletions: {s.QuotaDeletedFiles:N0} files, {s.QuotaDeletedBytes:N0} bytes; age expiries: {s.ExpiredFiles:N0} files, {s.ExpiredBytes:N0} bytes; deletion failures: {s.DeletionFailures:N0}; degraded: {s.IsDegraded}");
        Console.WriteLine($"  at the end: {files} audit files holding {bytes:N0} bytes on disk (statistics: {s.TotalBytesOnDisk:N0}); quota {MaxTotalBytes:N0}; within quota: {bytes <= MaxTotalBytes}");
        Console.WriteLine($"  balance of the writer's own counters (not independent evidence: pass 2 is the check): appended bytes {s.AppendedBytes:N0} = deleted {s.QuotaDeletedBytes + s.ExpiredBytes:N0} + on disk {s.TotalBytesOnDisk:N0}: {s.AppendedBytes == s.QuotaDeletedBytes + s.ExpiredBytes + s.TotalBytesOnDisk}");
        Console.WriteLine();
    }

    private static void Verified(Web3AuditEvent[] events, int writes)
    {
        using BenchDirectory directory = new("eccentricware-bench-rotation-");
        using JsonlAuditWriter writer = NewWriter(directory.FullPath);
        long maxBytes = 0;
        int maxFiles = 0;
        long overQuota = 0;

        for (int i = 0; i < writes; i++)
        {
            writer.WriteAsync(events[i & (Pool - 1)], CancellationToken.None).GetAwaiter().GetResult();
            (int files, long bytes) = OnDisk(directory.FullPath);
            maxBytes = Math.Max(maxBytes, bytes);
            maxFiles = Math.Max(maxFiles, files);
            if (bytes > MaxTotalBytes)
            {
                overQuota++;
            }
        }

        JsonlAuditWriterStatistics s = writer.GetStatistics();
        Console.WriteLine("Pass 2: the directory listed after every write (not timed)");
        Console.WriteLine($"  writes checked: {writes:N0}; files created {s.FilesCreated:N0}; quota deletions {s.QuotaDeletedFiles:N0} files");
        Console.WriteLine($"  largest total of audit files seen on disk: {maxBytes:N0} bytes (quota {MaxTotalBytes:N0}); most files at once: {maxFiles}");
        Console.WriteLine($"  writes after which the quota was exceeded: {overQuota:N0}");
        Console.WriteLine($"  retained bytes stayed within the quota: {overQuota == 0}");
    }

    private static (int Files, long Bytes) OnDisk(string directory)
    {
        int files = 0;
        long bytes = 0;
        foreach (string path in Directory.EnumerateFiles(directory, "audit-*.jsonl"))
        {
            files++;
            bytes += new FileInfo(path).Length;
        }

        return (files, bytes);
    }
}
