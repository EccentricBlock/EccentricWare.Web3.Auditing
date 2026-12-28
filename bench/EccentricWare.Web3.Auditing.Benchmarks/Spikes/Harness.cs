// Spike code: exploratory measurements made before the read path exists. It is not part of the package and is kept only as the source of
// the figures the decision log quotes. Delete it when the measured benchmarks replace it.
using System.Diagnostics;
using System.Globalization;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace EccentricWare.Web3.Auditing.Benchmarks.Spikes;

internal readonly record struct Sample(long BytesMin, long BytesMedian, double P50, double P99, double Mean, int Count)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"bytes_min={BytesMin} bytes_med={BytesMedian} us_p50={P50:F1} us_p99={P99:F1} us_mean={Mean:F1} n={Count}");
}

internal sealed class Output : IDisposable
{
    private readonly StreamWriter _writer;

    public Output(string directory, string name, string kind = "spike")
    {
        Directory.CreateDirectory(directory);
        _writer = new StreamWriter(Path.Combine(directory, kind + "-" + name + ".txt")) { AutoFlush = true };
        Line("# " + kind + " " + name + " " + DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mmZ", CultureInfo.InvariantCulture));
        Line("# load_before=" + Load());
    }

    public void Line(string text)
    {
        _writer.WriteLine(text);
        Console.WriteLine(text);
    }

    public static string Load() => string.Join(' ', File.ReadAllText("/proc/loadavg").Split(' ').Take(3));

    public void Dispose()
    {
        Line("# load_after=" + Load());
        _writer.Dispose();
    }
}

internal static class Harness
{
    // Bytes are the process-wide counter (Npgsql continues on other threads), the smallest and the median of the batches, per call.
    // Times are closed-loop service times of single calls.
    public static async Task<Sample> MeasureAsync(Func<int, Task> op, int warmup, int batches, int perBatch)
    {
        int n = 0;
        for (int i = 0; i < warmup; i++)
        {
            await op(n++);
        }

        long[] bytes = new long[batches];
        double[] times = new double[batches * perBatch];
        for (int b = 0; b < batches; b++)
        {
            GC.Collect();
            long before = GC.GetTotalAllocatedBytes(precise: true);
            for (int i = 0; i < perBatch; i++)
            {
                long start = Stopwatch.GetTimestamp();
                await op(n++);
                times[(b * perBatch) + i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            }

            bytes[b] = (GC.GetTotalAllocatedBytes(precise: true) - before) / perBatch;
        }

        return Summarise(bytes, times);
    }

    public static Sample Summarise(long[] bytes, double[] times)
    {
        Array.Sort(bytes);
        Array.Sort(times);
        return new Sample(bytes[0], bytes[bytes.Length / 2], times[times.Length / 2], times[(int)(times.Length * 0.99)], times.Average(), times.Length);
    }
}

internal sealed class SpikeContext(DbContextOptions<SpikeContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.AddWeb3Auditing();
}

internal sealed class SpikeFactory(DbContextOptions<SpikeContext> options) : IDbContextFactory<SpikeContext>
{
    public SpikeContext CreateDbContext() => new(options);
}

internal static class SpikeData
{
    public static readonly DateTimeOffset Base = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Puts back the one secondary index the table had when the spikes were written, after <c>EnsureCreated</c> has made the model's
    /// two, so that each spike still measures what its figures describe and finds the index names it drops and creates.
    /// </summary>
    public static async Task RestoreSpikeIndexesAsync(SpikeContext db, CancellationToken cancellationToken = default)
    {
        await db.Database.ExecuteSqlRawAsync("DROP INDEX ix_web3_audit_events_scope_observed_event", cancellationToken);
        await db.Database.ExecuteSqlRawAsync("DROP INDEX ix_web3_audit_events_scope_operation_item_event", cancellationToken);
        await db.Database.ExecuteSqlRawAsync("CREATE INDEX ix_web3_audit_events_scope_operation_item ON web3_audit_events (scope, operation_id, item_ordinal)", cancellationToken);
    }

    public static DbContextOptions<SpikeContext> Sqlite(string path) =>
        new DbContextOptionsBuilder<SpikeContext>().UseSqlite("Data Source=" + path).Options;

    public static DbContextOptions<SpikeContext> Postgres(string connectionString) =>
        new DbContextOptionsBuilder<SpikeContext>().UseNpgsql(connectionString).Options;

    // A representative decision, with a time and an operation that depend on the number.
    public static Web3AuditEvent Event(int n, string scope = "tenant-a", string prefix = "evt") => new(
        Web3AuditEventKind.Decision, scope, "security.engine", $"{prefix}-{n:D8}", $"op-{n / 10:D8}", n % 10, "attempt-1",
        Base.AddMilliseconds(n), disposition: AuditDisposition.Deny, comparison: AuditComparison.Mismatch, actionWithheld: true,
        expectationLink: AuditExpectationLink.Linked, requestReference: $"req:{n:D8}", expectationReference: "order:77",
        policyReference: "policy:pilot-1", factsReference: "facts:rev-12", engineReference: "engine:0.1", packReference: "pack:erc20",
        findingCodes: ["AMOUNT_MISMATCH", "TX-01"], gapCodes: ["PRIOR_ALLOWANCE_MISSING"],
        evidenceReferences: ["evidence:capture-17", "evidence:facts-12"]);

    public static async Task SeedAsync(IDbContextFactory<SpikeContext> factory, int count)
    {
        for (int start = 0; start < count; start += 1000)
        {
            await using SpikeContext db = factory.CreateDbContext();
            for (int i = start; i < Math.Min(count, start + 1000); i++)
            {
                db.StageWeb3Audit(Event(i));
            }

            await db.SaveChangesAsync();
        }
    }
}
