using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using EccentricWare.Web3.Auditing;

namespace EccentricWare.Web3.Auditing.Benchmarks;

/// <summary>
/// What constructing a JSONL writer costs over a directory that already holds files: the time and the allocation of the
/// constructor, which lists the directory, checks the newest tail and rebuilds the recent-key window from the newest files. The
/// files are written once for each case, so they are in the operating system's cache: a cold disk is not measured.
/// </summary>
internal static class JsonlStartScenario
{
    private const long FullFile = JsonlAuditWriterOptions.DefaultMaxFileBytes;

    internal static void Run(int constructions)
    {
        Console.WriteLine($"Runtime: {RuntimeInformation.FrameworkDescription}, {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}");
        Console.WriteLine($"Server GC: {System.Runtime.GCSettings.IsServerGC}, logical processors: {Environment.ProcessorCount}");
        Console.WriteLine($"Scratch directory variable {BenchDirectory.VariableName}: {(Environment.GetEnvironmentVariable(BenchDirectory.VariableName) is { Length: > 0 } ? "set" : "not set (system temporary directory)")}");
        Console.WriteLine($"Constructions per case: {constructions} after one that is reported apart. A line of the event used is {BenchEvents.Create(0).GetCanonicalEncodedSize() + 1} bytes.");
        Console.WriteLine();

        byte[] events = Records(FullFile);
        // The shortest bytes that reach the event's constructor and are refused by it, so that each line costs an exception.
        byte[] refused = Repeat("{\"v\":1,\"kind\":\"decision\",\"scope\":\" \",\"producer\":\"a\",\"eventId\":\"a\",\"operationId\":\"a\",\"item\":0,\"attemptId\":\"a\",\"observedAt\":0}\n"u8, FullFile);
        byte[] nul = new byte[FullFile];

        Case("no audit file", constructions, [], 256);
        Case("one full 16 MiB file of events, default window (256)", constructions, [events], 256);
        Case("sixteen full 16 MiB files of events (the default quota), default window (256)", constructions, [.. Enumerable.Repeat(events, 16)], 256);
        Case("one full 16 MiB file of events, window 100,000 (every line is read)", Math.Max(1, constructions / 5), [events], 100_000);
        Case("one 16 MiB file of NUL bytes, default window", constructions, [nul], 256);
        Case("one 16 MiB file of lines the event constructor refuses, default window", constructions, [refused], 256);
    }

    private static byte[] Records(long bytes)
    {
        using BenchDirectory directory = new("eccentricware-bench-start-make-");
        using (JsonlAuditWriter writer = new(new JsonlAuditWriterOptions { DirectoryPath = directory.FullPath }))
        {
            long line = BenchEvents.Create(0).GetCanonicalEncodedSize() + 1;
            for (int i = 0; i < bytes / line; i++)
            {
                writer.WriteAsync(BenchEvents.Create(i), CancellationToken.None).ResultBlocking();
            }
        }

        return File.ReadAllBytes(Directory.GetFiles(directory.FullPath, "audit-*.jsonl").Single());
    }

    private static byte[] Repeat(ReadOnlySpan<byte> line, long bytes)
    {
        byte[] result = new byte[bytes / line.Length * line.Length];
        for (int i = 0; i < result.Length; i += line.Length)
        {
            line.CopyTo(result.AsSpan(i));
        }

        return result;
    }

    private static void Case(string name, int constructions, byte[][] files, int window)
    {
        using BenchDirectory directory = new("eccentricware-bench-start-");
        for (int i = 0; i < files.Length; i++)
        {
            File.WriteAllBytes(directory.Combine($"audit-20261201T000000000Z-{i:D6}.jsonl"), files[i]);
        }

        JsonlAuditWriterOptions options = new() { DirectoryPath = directory.FullPath, RecentKeyWindow = window };
        (double first, long firstBytes) = Construct(options);
        double[] milliseconds = new double[constructions];
        long[] allocated = new long[constructions];
        for (int i = 0; i < constructions; i++)
        {
            (milliseconds[i], allocated[i]) = Construct(options);
        }

        Array.Sort(milliseconds);
        Array.Sort(allocated);
        Console.WriteLine($"{name}");
        Console.WriteLine($"  files {files.Length}, bytes {files.Sum(f => (long)f.Length):N0}");
        Console.WriteLine($"  first construction: {first:F3} ms, {firstBytes:N0} B");
        Console.WriteLine($"  then {constructions}: median {milliseconds[constructions / 2]:F3} ms, fastest {milliseconds[0]:F3} ms, slowest {milliseconds[^1]:F3} ms; allocated median {allocated[constructions / 2]:N0} B");
    }

    private static (double Milliseconds, long Allocated) Construct(JsonlAuditWriterOptions options)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        long before = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        JsonlAuditWriter writer = new(options);
        double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        writer.Dispose();
        return (elapsed, allocated);
    }
}
