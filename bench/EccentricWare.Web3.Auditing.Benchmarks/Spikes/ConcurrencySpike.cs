// Spike code (see Harness.cs): closed-loop throughput and client CPU of the buffered raw read under concurrent callers, with and
// without writers beside it, and what a key collation costs a read.
using System.Diagnostics;
using System.Globalization;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using EccentricWare.Web3.Auditing.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace EccentricWare.Web3.Auditing.Benchmarks.Spikes;

internal static class ConcurrencySpike
{
    public static async Task RunAsync(Output output, IDbContextFactory<SpikeContext> fresh, IDbContextFactory<SpikeContext> pooled)
    {
        long from = SpikeData.Base.ToUnixTimeMilliseconds();
        long to = from + 1_000_000;
        int next = 0;
        await Load(output, "warmup", 4, 0, () => Shapes.BytesAsync(pooled, "tenant-a", from, to, 50, buffered: true), pooled, () => 0);
        foreach ((string name, IDbContextFactory<SpikeContext> factory) in new[] { ("pooled", pooled), ("fresh", fresh) })
        {
            foreach (int size in new[] { 1, 50 })
            {
                foreach (int readers in new[] { 1, 8, 32 })
                {
                    foreach (int writers in new[] { 0, 1 })
                    {
                        await Load(output, $"factory={name} rows={size}", readers, writers,
                            () => Shapes.BytesAsync(factory, "tenant-a", from, to, size, buffered: true), fresh, () => Interlocked.Increment(ref next));
                    }
                }
            }
        }
    }

    private static async Task Load(Output output, string label, int readers, int writers, Func<Task<int>> read, IDbContextFactory<SpikeContext> writeFactory, Func<int> nextKey)
    {
        EfAuditWriter<SpikeContext> writer = new(writeFactory, new EfAuditWriterOptions { WriterId = "ef:spike", MaxConcurrentWrites = 8 });
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(label == "warmup" ? 2 : 5));
        long reads = 0, writes = 0, failures = 0;
        List<double>[] latencies = [.. Enumerable.Range(0, readers).Select(_ => new List<double>(200_000))];
        TimeSpan cpu = Process.GetCurrentProcess().TotalProcessorTime;
        Stopwatch wall = Stopwatch.StartNew();
        Task[] tasks =
        [
            .. Enumerable.Range(0, readers).Select(i => Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    long start = Stopwatch.GetTimestamp();
                    try
                    {
                        await read();
                        Interlocked.Increment(ref reads);
                        latencies[i].Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
                    }
                    catch (NpgsqlException)
                    {
                        Interlocked.Increment(ref failures);
                    }
                }
            })),
            .. Enumerable.Range(0, writers).Select(_ => Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    AuditReceipt receipt = await writer.WriteAsync(SpikeData.Event(1_000_000 + nextKey(), "tenant-w", "load"), CancellationToken.None);
                    if (receipt.Status == AuditReceiptStatus.Accepted)
                    {
                        Interlocked.Increment(ref writes);
                    }
                    else
                    {
                        Interlocked.Increment(ref failures);
                    }
                }
            })),
        ];
        await Task.WhenAll(tasks);
        double seconds = wall.Elapsed.TotalSeconds;
        double cpuMicroseconds = (Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalMicroseconds;
        if (label == "warmup")
        {
            return;
        }

        double[] all = [.. latencies.SelectMany(l => l)];
        Array.Sort(all);
        output.Line(string.Create(CultureInfo.InvariantCulture,
            $"load {label} readers={readers} writers={writers} reads_per_s={reads / seconds:F0} writes_per_s={writes / seconds:F0} client_cpu_us_per_op={cpuMicroseconds / Math.Max(1, reads + writes):F0} read_us_p50={all[all.Length / 2]:F0} read_us_p99={all[(int)(all.Length * 0.99)]:F0} n={all.Length} failures={failures}"));
    }

    // The same rows in two tables, one with the database's default collation on the key columns and one with "C".
    public static async Task CollationReadAsync(Output output, PostgresServer server, CancellationToken ct)
    {
        await server.ExecuteAsync("postgres", "CREATE DATABASE collread", ct);
        foreach ((string table, string collation) in new[] { ("d", ""), ("c", " COLLATE \"C\"") })
        {
            await server.ExecuteAsync("collread", $"""
                CREATE TABLE {table} (scope varchar(64){collation} NOT NULL, event_id varchar(64){collation} NOT NULL, observed_at_ms bigint NOT NULL, PRIMARY KEY (scope, event_id));
                INSERT INTO {table} SELECT 'tenant-a', 'evt-' || md5(g::text), g / 50 FROM generate_series(1, 300000) g;
                CREATE INDEX {table}_time ON {table} (scope, observed_at_ms, event_id);
                """, ct);
            await server.ExecuteAsync("collread", "VACUUM ANALYZE " + table, ct);
        }

        await using NpgsqlDataSource source = NpgsqlDataSource.Create(server.ConnectionString("collread"));
        for (int round = 0; round < 3; round++)
        {
            foreach (string table in round % 2 == 0 ? new[] { "d", "c" } : ["c", "d"])
            {
                foreach ((string name, string sql) in new[]
                {
                    ("page", $"SELECT event_id FROM {table} WHERE scope = 'tenant-a' AND observed_at_ms >= 3000 AND (observed_at_ms, event_id) > (3000, 'evt-') ORDER BY observed_at_ms, event_id LIMIT 1000"),
                    ("sort_ties", $"SELECT event_id FROM {table} WHERE scope = 'tenant-a' AND observed_at_ms < 1000 ORDER BY event_id DESC LIMIT 1000"),
                })
                {
                    double[] serverMs = new double[15];
                    for (int i = 0; i < serverMs.Length; i++)
                    {
                        await using NpgsqlCommand command = source.CreateCommand("EXPLAIN (ANALYZE, TIMING OFF, SUMMARY ON, FORMAT JSON) " + sql);
                        string json = (string)(await command.ExecuteScalarAsync(ct))!;
                        using System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(json);
                        serverMs[i] = document.RootElement[0].GetProperty("Execution Time").GetDouble();
                    }

                    Array.Sort(serverMs);
                    output.Line(string.Create(CultureInfo.InvariantCulture, $"collation_read round={round} collation={(table == "c" ? "C" : "default")} query={name} server_exec_ms_median={serverMs[serverMs.Length / 2]:F3}"));
                }
            }
        }

        await server.ExecuteAsync("postgres", "DROP DATABASE collread WITH (FORCE)", ct);
    }
}
