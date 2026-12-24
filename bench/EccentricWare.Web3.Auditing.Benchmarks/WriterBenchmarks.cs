using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using EccentricWare.Web3.Auditing;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace EccentricWare.Web3.Auditing.Benchmarks;

/// <summary>
/// Warmed append cost of the JSONL writer on its default options, in a directory on disk. Events are built and their canonical size
/// and fingerprint computed once in setup, so the measured call is the writer alone: admission, the lock, the writer's own byte
/// encoding of the record, the write and the flush. A pool of 1,024 distinct events cycles, which is larger than the 256-key
/// deduplication window, so every measured call writes a new line and none is a duplicate retry. The default 16 MiB file size and
/// 256 MiB quota mean the cost of rotation and deletion is amortised into the mean, about once per 30,000 appends.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 5, iterationCount: 15, id: "JsonlWarmAppend")]
public class JsonlWriterBenchmarks : IDisposable
{
    private const int PoolSize = 1024;
    private BenchDirectory _directory = null!;
    private JsonlAuditWriter _writer = null!;
    private Web3AuditEvent[] _events = null!;
    private int _next;
    private long _notAccepted;

    [GlobalSetup]
    public void Setup()
    {
        _directory = new BenchDirectory("eccentricware-bench-jsonl-");
        _writer = new JsonlAuditWriter(new JsonlAuditWriterOptions { DirectoryPath = _directory.FullPath });
        _events = new Web3AuditEvent[PoolSize];
        for (int i = 0; i < PoolSize; i++)
        {
            _events[i] = BenchEvents.Create(i);
            _events[i].GetCanonicalEncodedSize(); // the first size and fingerprint pass happens here, outside the measured region
        }

        // A probe that is not in the pool, so the first measured write is not a duplicate retry of it.
        AuditReceipt probe = _writer.WriteAsync(BenchEvents.Create(PoolSize + 1), CancellationToken.None).GetAwaiter().GetResult();
        if (probe.Status != AuditReceiptStatus.Accepted || probe.Reason != AuditReceiptReason.Retained)
        {
            throw new InvalidOperationException($"The setup write was {probe.Status}/{probe.Reason}, not ACCEPTED/Retained.");
        }
    }

    [Benchmark(Description = "JSONL append, warmed, default options (ACCEPTED, Retained)")]
    public AuditReceipt Append()
    {
        AuditReceipt receipt = _writer.WriteAsync(_events[_next++ & (PoolSize - 1)], CancellationToken.None).GetAwaiter().GetResult();
        if (receipt.Status != AuditReceiptStatus.Accepted || receipt.Reason != AuditReceiptReason.Retained)
        {
            _notAccepted++;
        }

        return receipt;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        JsonlAuditWriterStatistics statistics = _writer.GetStatistics();
        Dispose();

        // A line starting with "//" is carried into the BenchmarkDotNet log, so the tally is kept with the raw output.
        Console.WriteLine($"// JSONL tally: appended {statistics.AppendedEvents:N0}, duplicate retries {statistics.DuplicateRetries:N0}, files created {statistics.FilesCreated:N0}, quota-deleted files {statistics.QuotaDeletedFiles:N0}, degraded {statistics.IsDegraded}, receipts other than ACCEPTED/Retained {_notAccepted:N0}");
        if (_notAccepted != 0 || statistics.DuplicateRetries != 0 || statistics.IsDegraded)
        {
            throw new InvalidOperationException("The measured writes were not all plain ACCEPTED/Retained appends.");
        }
    }

    public void Dispose()
    {
        _writer?.Dispose();
        _directory?.Dispose();
        GC.SuppressFinalize(this);
    }
}

/// <summary>A host's context for the benchmark. The package defines none.</summary>
internal sealed class BenchContext(DbContextOptions<BenchContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.AddWeb3Auditing();
    }
}

/// <summary>Sets <c>PRAGMA synchronous=FULL</c> on every connection EF Core opens, so the setting is explicit and not left to the library default.</summary>
internal sealed class SynchronousFullInterceptor : DbConnectionInterceptor
{
    public override void ConnectionOpened(System.Data.Common.DbConnection connection, ConnectionEndEventData eventData) => Apply(connection);

    public override Task ConnectionOpenedAsync(System.Data.Common.DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Apply(connection);
        return Task.CompletedTask;
    }

    private static void Apply(System.Data.Common.DbConnection connection)
    {
        using System.Data.Common.DbCommand command = connection.CreateCommand();
        command.CommandText = "PRAGMA synchronous=FULL";
        command.ExecuteNonQuery();
    }
}

/// <summary>A factory with its options built once, as a host's <c>AddDbContextFactory</c> would.</summary>
internal sealed class BenchContextFactory(string connectionString) : IDbContextFactory<BenchContext>
{
    private readonly DbContextOptions<BenchContext> _options = new DbContextOptionsBuilder<BenchContext>()
        .UseSqlite(connectionString)
        .AddInterceptors(new SynchronousFullInterceptor())
        .Options;

    public BenchContext CreateDbContext() => new(_options);
}

/// <summary>
/// Cost of one write through the EF Core writer to a SQLite file database with <c>PRAGMA synchronous=FULL</c>, the setting under which
/// the writer verifies durability and returns COMMITTED. Each iteration is preceded by an unmeasured setup that builds 128 fresh
/// events and computes their canonical size and fingerprint, because every stored event needs a new key. The measured call is the
/// writer alone: admission, a context from the factory, the connection, the two PRAGMA reads that verify durability, the insert
/// and its commit. Every measured receipt must be COMMITTED / Retained or the benchmark fails at cleanup. Journal modes: the SQLite
/// default (a rollback journal) and write-ahead logging. The figure belongs to this machine's file system and its fsync behaviour.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 3, iterationCount: 15, invocationCount: Batch, id: "EfSqliteFull")]
public class EfWriterBenchmarks : IDisposable
{
    private const int Batch = 128;
    private static int _nextEvent = 10_000_000;
    private BenchDirectory _directory = null!;
    private EfAuditWriter<BenchContext> _writer = null!;
    private Web3AuditEvent[] _events = null!;
    private int _index;
    private long _notCommitted;
    private long _measured;

    [Params("rollback-journal", "wal")]
    public string JournalMode { get; set; } = "rollback-journal";

    [GlobalSetup]
    public void Setup()
    {
        _directory = new BenchDirectory("eccentricware-bench-ef-");
        string connectionString = new SqliteConnectionStringBuilder { DataSource = _directory.Combine("audit.db") }.ToString();
        BenchContextFactory factory = new(connectionString);
        using (BenchContext context = factory.CreateDbContext())
        {
            context.Database.EnsureCreated(); // benchmark setup only: the package never creates a schema
        }

        if (JournalMode == "wal")
        {
            using SqliteConnection connection = new(connectionString);
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL";
            command.ExecuteNonQuery();
        }

        _writer = new EfAuditWriter<BenchContext>(factory, new EfAuditWriterOptions());
        Web3AuditEvent probe = BenchEvents.Create(_nextEvent++);
        AuditReceipt receipt = _writer.WriteAsync(probe, CancellationToken.None).GetAwaiter().GetResult();
        if (!receipt.IsCommittedFor(_writer.WriterId, probe) || receipt.Reason != AuditReceiptReason.Retained)
        {
            throw new InvalidOperationException($"The setup write was {receipt.Status}/{receipt.Reason}, not COMMITTED/Retained: durability was not verified.");
        }
    }

    [IterationSetup]
    public void BuildFreshEvents()
    {
        _events = new Web3AuditEvent[Batch];
        for (int i = 0; i < Batch; i++)
        {
            _events[i] = BenchEvents.Create(_nextEvent++);
            _events[i].GetCanonicalEncodedSize();
        }

        _index = 0;
    }

    [Benchmark(Description = "EF write, SQLite file, synchronous=FULL (COMMITTED, Retained)")]
    public AuditReceipt Write()
    {
        Web3AuditEvent entry = _events[_index++];
        AuditReceipt receipt = _writer.WriteAsync(entry, CancellationToken.None).GetAwaiter().GetResult();
        _measured++;
        if (!receipt.IsCommittedFor(_writer.WriterId, entry) || receipt.Reason != AuditReceiptReason.Retained)
        {
            _notCommitted++;
        }

        return receipt;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        Dispose();
        Console.WriteLine($"// EF tally ({JournalMode}): writes {_measured:N0}, receipts other than COMMITTED/Retained {_notCommitted:N0}");
        if (_notCommitted != 0)
        {
            throw new InvalidOperationException("Not every measured write was COMMITTED / Retained.");
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _directory?.Dispose();
        GC.SuppressFinalize(this);
    }
}
