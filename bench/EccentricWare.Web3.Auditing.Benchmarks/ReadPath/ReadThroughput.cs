using System.Diagnostics;
using System.Globalization;
using EccentricWare.Web3.Auditing.Benchmarks.Spikes;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using EccentricWare.Web3.Auditing.Tests.TestSupport;

namespace EccentricWare.Web3.Auditing.Benchmarks.ReadPath;

/// <summary>Reads of 50 rows a second with 8 readers, and the writer's rate with no reader, one reader and eight.</summary>
internal static class ReadThroughput
{
    private static readonly TimeSpan Cell = TimeSpan.FromSeconds(20);

    private static int _written;

    public static async Task RunAsync(Output output, PostgresServer server, CancellationToken ct)
    {
        ReadWorkload workload = await ReadWorkload.LoadAsync(output, server, ct);

        // A pooled factory for the writer; the writer's default options, so one write at a time.
        EfAuditWriter<BenchContext> writer = new(ReadPathDatabase.Pooled(workload.ConnectionString), new EfAuditWriterOptions());
        ReadScenario[] queries = [workload["time_rows_50", "hot"], workload["operation_rows_50", "hot"], workload["time_rows_50", "small"]];

        await ReadPathProgram.WaitForQuietAsync(output, ct);
        await CellAsync(output, "warmup", queries[0], 8, writer, ct);
        foreach (int round in new[] { 0, 1 })
        {
            foreach (ReadScenario query in queries)
            {
                await CellAsync(output, "reads_only", query, 8, null, ct);
            }

            int[] readers = round == 0 ? [0, 1, 8] : [8, 1, 0];
            foreach (int count in readers)
            {
                await CellAsync(output, "writer_beside_readers", queries[0], count, writer, ct);
            }
        }
    }

    private static async Task CellAsync(Output output, string cell, ReadScenario query, int readers, EfAuditWriter<BenchContext>? writer, CancellationToken ct)
    {
        using CancellationTokenSource stop = new(Cell);
        string before = Output.Load();
        long reads = 0;
        long writes = 0;
        Dictionary<string, long> receipts = new(StringComparer.Ordinal);
        long start = Stopwatch.GetTimestamp();
        List<Task> tasks = [.. Enumerable.Range(0, readers).Select(reader => Task.Run(async () =>
        {
            for (int i = reader * 7919; !stop.IsCancellationRequested; i++)
            {
                await query.Call(i);
                Interlocked.Increment(ref reads);
            }
        }, ct))];
        if (writer is not null)
        {
            tasks.Add(Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    int n = _written++;
                    Web3AuditEvent entry = BenchEvents.Create(
                        "tenant-writer", string.Create(CultureInfo.InvariantCulture, $"w-{n:D8}"), "op-w", n % 100, ReadPathDatabase.Base.AddHours(2), n);
                    AuditReceipt receipt = await writer.WriteAsync(entry, ct);
                    string key = $"{receipt.Status}/{receipt.Reason}";
                    receipts[key] = receipts.GetValueOrDefault(key) + 1;
                    writes++;
                }
            }, ct));
        }

        await Task.WhenAll(tasks);
        double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        output.Line(string.Create(CultureInfo.InvariantCulture,
            $"throughput cell={cell} query={query.Name} distribution={query.Distribution} readers={readers} writer={(writer is null ? 0 : 1)} seconds={seconds:F1} reads={reads} reads_per_s={reads / seconds:F0} writes={writes} writes_per_s={writes / seconds:F0} receipts={string.Join(',', receipts.Select(p => $"{p.Key}:{p.Value}"))} load_before={before} load_after={Output.Load()}"));
    }
}
