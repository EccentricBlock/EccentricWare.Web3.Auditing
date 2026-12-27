using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using EccentricWare.Web3.Auditing.Benchmarks.Spikes;
using EccentricWare.Web3.Auditing.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace EccentricWare.Web3.Auditing.Benchmarks.ReadPath;

/// <summary>
/// Latency and client CPU of each read. A closed loop (each caller waits for its answer) gives service times. An open loop (a
/// fixed arrival rate, each latency counted from the time the call was due) gives the latency a p99 claim rests on. CPU is the
/// whole process's time over the closed loop divided by its calls.
/// </summary>
internal static class ReadLatency
{
    private const int Warmup = 2_000;
    private const int Samples = 10_000;

    // Arrivals a second: a low rate, at which a call seldom waits for another, and a high one, at which several are in flight.
    private static (int Low, int High) Rates(string scenario) =>
        scenario.EndsWith("_1000", StringComparison.Ordinal) ? (100, 500)
        : scenario.EndsWith("events_50", StringComparison.Ordinal) ? (250, 1_000)
        : (250, 2_000);

    public static async Task RunAsync(Output output, PostgresServer server, CancellationToken ct)
    {
        ReadWorkload workload = await ReadWorkload.LoadAsync(output, server, ct);
        ReadScenario selectOne = SelectOne(workload.ConnectionString, ct);
        await ReadPathProgram.WaitForQuietAsync(output, ct);
        foreach (ReadScenario scenario in (ReadScenario[])[selectOne, .. workload.Scenarios, selectOne])
        {
            await ClosedAsync(scenario, 8, Warmup, null);
            foreach (int callers in new[] { 1, 8 })
            {
                await ClosedAsync(scenario, callers, Samples, output);
            }

            if (scenario != selectOne)
            {
                (int low, int high) = Rates(scenario.Name);
                await OpenAsync(scenario, low, output);
                await OpenAsync(scenario, high, output);
            }
        }
    }

    /// <summary>The same reads first with PostgreSQL's buffers and the operating system's cache of the data files dropped, then again.</summary>
    public static async Task ColdAsync(Output output, PostgresServer server, CancellationToken ct)
    {
        const int Calls = 500;
        ReadWorkload workload = await ReadWorkload.LoadAsync(output, server, ct);
        await server.ExecuteAsync(ReadWorkload.Database, "CREATE EXTENSION IF NOT EXISTS pg_buffercache", ct);
        output.Line("cold: pg_buffercache_evict_all(), then posix_fadvise(DONTNEED) on every data file (dd iflag=nocache), then a new connection pool; warm: the same calls again. A host's or hypervisor's cache below the container is not dropped.");
        await ReadPathProgram.WaitForQuietAsync(output, ct);
        foreach (ReadScenario scenario in workload.Scenarios)
        {
            await server.ExecuteAsync(ReadWorkload.Database, "CHECKPOINT", ct);
            await server.ExecuteAsync(ReadWorkload.Database, "SELECT pg_buffercache_evict_all()", ct);
            await ReadPathProgram.DockerAsync(
                ["exec", server.ContainerId, "sh", "-c", "find \"$PGDATA\"/base \"$PGDATA\"/global -type f -exec sh -c 'for f; do dd if=\"$f\" iflag=nocache count=0 status=none; done' sh {} +"], ct);
            NpgsqlConnection.ClearAllPools();

            foreach (string state in new[] { "cold", "warm" })
            {
                double[] times = new double[Calls];
                string before = Output.Load();
                for (int i = 0; i < Calls; i++)
                {
                    long start = Stopwatch.GetTimestamp();
                    await scenario.Call(i * 7);
                    times[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                }

                double first = times[0];
                double total = times.Sum();
                Array.Sort(times);
                output.Line(string.Create(CultureInfo.InvariantCulture,
                    $"cache scenario={scenario.Name} distribution={scenario.Distribution} state={state} callers=1 samples={Calls} first_us={first:F0} p50_us={times[Calls / 2]:F0} p99_us={times[(int)(Calls * 0.99)]:F0} max_us={times[^1]:F0} total_ms={total / 1000:F0} load_before={before} load_after={Output.Load()}"));
            }
        }
    }

    // The round trip of SELECT 1 through the path a read takes: a context from the pooled factory, its connection, one command.
    private static ReadScenario SelectOne(string connectionString, CancellationToken ct)
    {
        PooledDbContextFactory<BenchContext> factory = ReadPathDatabase.Pooled(connectionString);
        return new ReadScenario("select_1", "none", async _ =>
        {
            await using BenchContext context = await factory.CreateDbContextAsync(ct);
            await context.Database.OpenConnectionAsync(ct);
            using (DbCommand command = context.Database.GetDbConnection().CreateCommand())
            {
                command.CommandText = "SELECT 1";
                await command.ExecuteScalarAsync(ct);
            }

            await context.Database.CloseConnectionAsync();
        });
    }

    private static async Task ClosedAsync(ReadScenario scenario, int callers, int samples, Output? output)
    {
        double[] times = new double[samples];
        int next = -1;
        GC.Collect();
        string before = Output.Load();
        TimeSpan cpu = Environment.CpuUsage.TotalTime;
        long start = Stopwatch.GetTimestamp();
        await Task.WhenAll(Enumerable.Range(0, callers).Select(_ => Task.Run(async () =>
        {
            for (int i = Interlocked.Increment(ref next); i < samples; i = Interlocked.Increment(ref next))
            {
                long called = Stopwatch.GetTimestamp();
                await scenario.Call(i);
                times[i] = Stopwatch.GetElapsedTime(called).TotalMicroseconds;
            }
        })));
        double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        double cpuPerCall = (Environment.CpuUsage.TotalTime - cpu).TotalMicroseconds / samples;
        output?.Line(string.Create(CultureInfo.InvariantCulture,
            $"latency scenario={scenario.Name} distribution={scenario.Distribution} mode=closed callers={callers} samples={samples} {Percentiles(times)} calls_per_s={samples / seconds:F0} cpu_us_per_call={cpuPerCall:F0} load_before={before} load_after={Output.Load()}"));
    }

    private static async Task OpenAsync(ReadScenario scenario, int rate, Output output)
    {
        double[] times = new double[Samples];
        double[] late = new double[Samples];
        int remaining = Samples;
        Exception? failure = null;
        TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        GC.Collect();
        string before = Output.Load();

        async Task RunAsync(int i, long due)
        {
            try
            {
                await scenario.Call(i);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            times[i] = Stopwatch.GetElapsedTime(due).TotalMicroseconds;
            if (Interlocked.Decrement(ref remaining) == 0)
            {
                done.SetResult();
            }
        }

        // One thread hands each call to the pool when it is due and never waits for an answer.
        Thread dispatcher = new(() =>
        {
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < Samples; i++)
            {
                long due = start + (long)((double)i * Stopwatch.Frequency / rate);
                while (Stopwatch.GetTimestamp() < due)
                {
                    if (due - Stopwatch.GetTimestamp() > Stopwatch.Frequency / 500)
                    {
                        Thread.Sleep(1);
                    }
                    else
                    {
                        Thread.SpinWait(20);
                    }
                }

                late[i] = Stopwatch.GetElapsedTime(due).TotalMicroseconds;
                int call = i;
                ThreadPool.UnsafeQueueUserWorkItem(_ => _ = RunAsync(call, due), null);
            }
        });
        long began = Stopwatch.GetTimestamp();
        dispatcher.Start();
        await done.Task;
        double seconds = Stopwatch.GetElapsedTime(began).TotalSeconds;
        dispatcher.Join();
        if (failure is not null)
        {
            // A rate the reader cannot take ends in Saturated or Timeout: recorded, not hidden.
            output.Line($"latency_failed scenario={scenario.Name} distribution={scenario.Distribution} mode=open rate_per_s={rate} error={failure.Message}");
        }

        Array.Sort(late);
        output.Line(string.Create(CultureInfo.InvariantCulture,
            $"latency scenario={scenario.Name} distribution={scenario.Distribution} mode=open rate_per_s={rate} samples={Samples} {Percentiles(times)} achieved_per_s={Samples / seconds:F0} dispatch_late_p99_us={late[(int)(Samples * 0.99)]:F0} load_before={before} load_after={Output.Load()}"));
    }

    private static string Percentiles(double[] times)
    {
        Array.Sort(times);
        return string.Create(CultureInfo.InvariantCulture,
            $"p50_us={times[times.Length / 2]:F0} p99_us={times[(int)(times.Length * 0.99)]:F0} p999_us={times[(int)(times.Length * 0.999)]:F0} max_us={times[^1]:F0} mean_us={times.Average():F0}");
    }
}
