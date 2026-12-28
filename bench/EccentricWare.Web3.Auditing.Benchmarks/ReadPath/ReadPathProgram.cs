using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using BenchmarkDotNet.Engines;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;
using EccentricWare.Web3.Auditing.Benchmarks.Spikes;
using EccentricWare.Web3.Auditing.Tests.TestSupport;
using Npgsql;

namespace EccentricWare.Web3.Auditing.Benchmarks.ReadPath;

/// <summary>
/// The measurements of the finished read path and of the EF write path on PostgreSQL:
/// <c>read-path &lt;output directory&gt; [phase...]</c>. Each phase writes <c>read-path-&lt;phase&gt;.txt</c> there, with the
/// one-minute load average around every timed part. No output holds a password, a connection string, a port or a local path.
/// </summary>
internal static class ReadPathProgram
{
    // Allocation and written bytes first: they hold under load. The rest are timings.
    private static readonly string[] Phases = ["allocation", "allocation-floor", "index-cost", "write-profile", "latency", "cold", "throughput"];

    public static async Task<int> RunAsync(string directory, string[] requested)
    {
        string[] phases = requested.Length == 0 ? Phases : requested;
        if (phases.Except(Phases).Any())
        {
            Console.Error.WriteLine("phases: " + string.Join(' ', Phases));
            return 1;
        }

        using CancellationTokenSource limit = new(TimeSpan.FromHours(3));
        CancellationToken ct = limit.Token;
        await using PostgresServer server = await ReadPathDatabase.StartServerAsync(ct);
        try
        {
            await EnvironmentAsync(directory, server, ct);
            foreach (string phase in phases)
            {
                using Output output = new(directory, phase, "read-path");
                switch (phase)
                {
                    case "allocation":
                        if (!await AllocationAsync(output))
                        {
                            return 1;
                        }

                        break;
                    case "allocation-floor":
                        try
                        {
                            await AllocationFloor.RunAsync(output);
                        }
                        finally
                        {
                            await AllocationTable.StopAsync();
                        }

                        break;
                    case "index-cost":
                        await IndexWriteCost.RunAsync(output, server, ct);
                        break;
                    case "write-profile":
                        await WriteProfile.RunAsync(output, server, ct);
                        break;
                    case "latency":
                        await ReadLatency.RunAsync(output, server, ct);
                        break;
                    case "cold":
                        await ReadLatency.ColdAsync(output, server, ct);
                        break;
                    default:
                        await ReadThroughput.RunAsync(output, server, ct);
                        break;
                }
            }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
        }

        return 0;
    }

    private static async Task<bool> AllocationAsync(Output output)
    {
        try
        {
            Summary[] summaries = BenchmarkRunner.Run(
                [typeof(PointReadAllocationBenchmarks), typeof(RowPageAllocationBenchmarks), typeof(EventPageAllocationBenchmarks)]);
            bool complete = true;
            foreach (BenchmarkReport report in summaries.SelectMany(s => s.Reports))
            {
                BenchmarkCase benchmark = report.BenchmarkCase;
                string name = $"class={benchmark.Descriptor.Type.Name} method={benchmark.Descriptor.WorkloadMethod.Name} "
                    + string.Join(' ', benchmark.Parameters.Items.Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.Name.ToLowerInvariant()}={p.Value}")));
                if (!report.Success || report.ResultStatistics is null)
                {
                    output.Line("failed " + name);
                    complete = false;
                    continue;
                }

                output.Line(string.Create(CultureInfo.InvariantCulture,
                    $"allocation {name} bytes_per_call={report.GcStats.GetBytesAllocatedPerOperation(benchmark)} calls={report.GcStats.TotalOperations} mean_us={report.ResultStatistics.Mean / 1000:F1}"));
                foreach (BenchmarkDotNet.Reports.Measurement measurement in report.AllMeasurements.Where(m => m.IterationMode == IterationMode.Workload && m.IterationStage == IterationStage.Actual))
                {
                    output.Line("  " + measurement);
                }
            }

            return complete && summaries.Sum(s => s.Reports.Length) > 0;
        }
        finally
        {
            await AllocationTable.StopAsync();
        }
    }

    private static async Task EnvironmentAsync(string directory, PostgresServer server, CancellationToken ct)
    {
        using Output output = new(directory, "environment", "read-path");
        output.Line($"runtime={RuntimeInformation.FrameworkDescription} os={RuntimeInformation.OSDescription} arch={RuntimeInformation.ProcessArchitecture} server_gc={System.Runtime.GCSettings.IsServerGC}");
        output.Line($"logical_cpus={Environment.ProcessorCount} harness_cpus={Affinity()} cpu_model={File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal))?.Split(':')[1].Trim()}");
        output.Line($"memory_kib={File.ReadLines("/proc/meminfo").First().Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]}");
        output.Line($"docker_engine={await DockerAsync(["version", "--format", "{{.Server.Version}}"], ct)}");
        output.Line($"image={PostgresServer.Image}");
        output.Line($"container_limits cpus={PostgresServer.CpuLimit} memory_bytes={PostgresServer.MemoryLimitBytes} shm_bytes={PostgresServer.SharedMemoryBytes} cpuset={Environment.GetEnvironmentVariable("AUDITING_BENCH_CPUSET") ?? "none"}");
        foreach ((string key, string value) in server.Settings.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            output.Line($"show {key}={value}");
        }

        // The last line of df -PT names the file system type in its second column; only the type is kept.
        string[] df = (await DockerAsync(["exec", server.ContainerId, "sh", "-c", "df -PT \"$PGDATA\" | tail -n 1"], ct)).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        output.Line($"data_directory_file_system={df[1]} (an anonymous Docker volume)");
        output.Line("connection=loopback TCP through Docker's published port, no TLS, Npgsql pooling with the default Maximum Pool Size (100), no automatic preparation");
    }

    private static string Affinity()
    {
        string line = File.ReadLines("/proc/self/status").FirstOrDefault(l => l.StartsWith("Cpus_allowed_list", StringComparison.Ordinal)) ?? "Cpus_allowed_list: unknown";
        return line.Split(':')[1].Trim();
    }

    // With AUDITING_BENCH_WAIT_MINUTES set, a timed part waits for a one-minute load average below 6, until that many minutes
    // after the first wait began; then it measures whatever the load is. Every figure is written with its load.
    private static long _waitUntil;

    internal static async Task WaitForQuietAsync(Spikes.Output output, CancellationToken ct)
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("AUDITING_BENCH_WAIT_MINUTES"), CultureInfo.InvariantCulture, out int minutes))
        {
            return;
        }

        if (_waitUntil == 0)
        {
            _waitUntil = Stopwatch.GetTimestamp() + (minutes * 60L * Stopwatch.Frequency);
        }

        long start = Stopwatch.GetTimestamp();
        while (double.Parse(Spikes.Output.Load().Split(' ')[0], CultureInfo.InvariantCulture) >= 6 && Stopwatch.GetTimestamp() < _waitUntil)
        {
            await Task.Delay(TimeSpan.FromSeconds(15), ct);
        }

        output.Line(string.Create(CultureInfo.InvariantCulture, $"waited_for_quiet seconds={Stopwatch.GetElapsedTime(start).TotalSeconds:F0} load={Spikes.Output.Load()}"));
    }

    internal static async Task<string> DockerAsync(string[] arguments, CancellationToken ct)
    {
        ProcessStartInfo start = new("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(start)!;
        Task<string> error = process.StandardError.ReadToEndAsync(ct);
        string output = await process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        await error;

        // The error text is not passed on: it can name local paths.
        return process.ExitCode == 0 ? output.Trim() : throw new InvalidOperationException($"docker {arguments[0]} failed with exit code {process.ExitCode}.");
    }
}
