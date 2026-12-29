using System.Data.Common;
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
        AuditReceipt probe = _writer.WriteAsync(BenchEvents.Create(PoolSize + 1), CancellationToken.None).ResultBlocking();
        if (probe.Status != AuditReceiptStatus.Accepted || probe.Reason != AuditReceiptReason.Retained)
        {
            throw new InvalidOperationException($"The setup write was {probe.Status}/{probe.Reason}, not ACCEPTED/Retained.");
        }
    }

    [Benchmark(Description = "JSONL append, warmed, default options (ACCEPTED, Retained)")]
    public AuditReceipt Append()
    {
        AuditReceipt receipt = _writer.WriteAsync(_events[_next++ & (PoolSize - 1)], CancellationToken.None).ResultBlocking();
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

/// <summary>
/// A factory with its options built once, as a host's <c>AddDbContextFactory</c> would. The documented sample builds its options on
/// every call instead, so the figures belong to this shape. Without <c>synchronousExtra</c> it adds no interceptor:
/// <c>synchronous</c> is the SQLite default and the writer verifies it on its own connection at every measured write.
/// </summary>
internal sealed class BenchContextFactory(string connectionString, bool synchronousExtra = false) : IDbContextFactory<BenchContext>
{
    private readonly DbContextOptions<BenchContext> _options = Build(connectionString, synchronousExtra);

    public BenchContext CreateDbContext() => new(_options);

    private static DbContextOptions<BenchContext> Build(string connectionString, bool synchronousExtra)
    {
        DbContextOptionsBuilder<BenchContext> builder = new();
        builder.UseSqlite(connectionString);
        if (synchronousExtra)
        {
            builder.AddInterceptors(new SynchronousExtra());
        }

        return builder.Options;
    }

    // The writer gives COMMITTED on a delete journal only with synchronous=EXTRA, a setting of each connection.
    private sealed class SynchronousExtra : DbConnectionInterceptor
    {
        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) => Set(connection);

        public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            Set(connection);
            return Task.CompletedTask;
        }

        private static void Set(DbConnection connection)
        {
            using DbCommand command = connection.CreateCommand();
            command.CommandText = "PRAGMA synchronous=EXTRA";
            command.ExecuteNonQuery();
        }
    }
}

/// <summary>
/// Cost of one write through the EF Core writer to a SQLite file database with settings under which the writer verifies durability
/// and returns COMMITTED: <c>PRAGMA synchronous=EXTRA</c> with a <c>delete</c> journal and <c>FULL</c> with <c>wal</c>. Each iteration is preceded by an unmeasured setup that builds 128 fresh
/// events and computes their canonical size and fingerprint, because every stored event needs a new key. The measured call is the
/// writer alone: admission, a context from the factory, the connection, the three PRAGMA reads that verify durability, the insert
/// and its commit. Every measured receipt must be COMMITTED / Retained or the benchmark fails at cleanup. Journal modes: a rollback
/// journal (<c>delete</c>) and write-ahead logging (<c>wal</c>). EF Core's <c>EnsureCreated</c> leaves a new file in WAL, so setup
/// sets the mode explicitly in both cases, then reads <c>journal_mode</c> and <c>synchronous</c> back on a connection from the
/// measured factory and fails the run if either is not what the parameter needs. The figure belongs to this machine's file system
/// and its fsync behaviour, and to a factory whose options are built once.
/// </summary>
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 3, iterationCount: 15, invocationCount: Batch, id: "EfSqliteCommitted")]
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

    [Params("delete", "wal")]
    public string JournalMode { get; set; } = "delete";

    [GlobalSetup]
    public void Setup()
    {
        _directory = new BenchDirectory("eccentricware-bench-ef-");
        string connectionString = new SqliteConnectionStringBuilder { DataSource = _directory.Combine("audit.db") }.ToString();
        bool delete = JournalMode == "delete";
        BenchContextFactory factory = new(connectionString, synchronousExtra: delete);
        using (BenchContext context = factory.CreateDbContext())
        {
            context.Database.EnsureCreated(); // benchmark setup only: the package never creates a schema
        }

        if (JournalMode is not ("delete" or "wal"))
        {
            throw new InvalidOperationException($"Unknown journal mode parameter '{JournalMode}'.");
        }

        // EnsureCreated leaves the new file in WAL, so the mode is set explicitly for both parameters. Leaving WAL needs every other
        // connection closed, so the pool is emptied first and the change is made on an unpooled connection. The mode is stored in the file.
        SqliteConnection.ClearAllPools();
        using (SqliteConnection connection = new(new SqliteConnectionStringBuilder(connectionString) { Pooling = false }.ToString()))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=" + JournalMode.ToUpperInvariant();
            command.ExecuteNonQuery();
        }

        // Read the effective settings back on a connection opened through the measured factory, the shape the writer saves with.
        using (BenchContext probeContext = factory.CreateDbContext())
        {
            probeContext.Database.OpenConnection();
            string effectiveJournal = Convert.ToString(ReadPragma(probeContext, "journal_mode"), System.Globalization.CultureInfo.InvariantCulture)!;
            long effectiveSynchronous = Convert.ToInt64(ReadPragma(probeContext, "synchronous"), System.Globalization.CultureInfo.InvariantCulture);
            long neededSynchronous = delete ? 3 : 2;
            if (!string.Equals(effectiveJournal, JournalMode, StringComparison.OrdinalIgnoreCase) || effectiveSynchronous != neededSynchronous)
            {
                throw new InvalidOperationException($"The effective settings are journal_mode={effectiveJournal} and synchronous={effectiveSynchronous}; the run needs journal_mode={JournalMode} and synchronous={neededSynchronous}.");
            }

            Console.WriteLine($"// EF setup: effective journal_mode={effectiveJournal}, synchronous={effectiveSynchronous}");
        }

        _writer = new EfAuditWriter<BenchContext>(factory, new EfAuditWriterOptions());
        Web3AuditEvent probe = BenchEvents.Create(_nextEvent++);
        AuditReceipt receipt = _writer.WriteAsync(probe, CancellationToken.None).ResultBlocking();
        if (!receipt.IsCommittedFor(_writer.WriterId, probe) || receipt.Reason != AuditReceiptReason.Retained)
        {
            throw new InvalidOperationException($"The setup write was {receipt.Status}/{receipt.Reason}, not COMMITTED/Retained: durability was not verified.");
        }
    }

    private static object? ReadPragma(BenchContext context, string pragma)
    {
        using DbCommand command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = "PRAGMA " + pragma;
        return command.ExecuteScalar();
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

    [Benchmark(Description = "EF write, SQLite file, delete+EXTRA or wal+FULL (COMMITTED, Retained)")]
    public AuditReceipt Write()
    {
        Web3AuditEvent entry = _events[_index++];
        AuditReceipt receipt = _writer.WriteAsync(entry, CancellationToken.None).ResultBlocking();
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
