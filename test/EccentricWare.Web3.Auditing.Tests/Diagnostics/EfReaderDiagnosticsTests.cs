using System.Data.Common;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

namespace EccentricWare.Web3.Auditing.Tests.Diagnostics;

/// <summary>
/// What the EF reader logs, on SQLite: refused reads by status, a row that does not match the request exactly and reads over one
/// second. No entry holds anything of a request or a row, and no logger changes what a read returns.
/// </summary>
[TestClass]
public sealed class EfReaderDiagnosticsTests
{
    private const string Scope = "canary-scope-7f3a";

    private static readonly DateTimeOffset Start = new(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);

    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Token => TestContext.CancellationToken;

    private static DateTimeOffset From => ReadEvents.At(0);

    private static DateTimeOffset To => ReadEvents.At(1000);

    private async Task<SqliteReadHost> SeededAsync(Func<string, string>? script = null)
    {
        SqliteReadHost host = new(script);
        await host.SeedAsync(Enumerable.Range(0, 3).Select(i => ReadEvents.Decision(Scope, $"canary-event-{i}", at: i, operationId: "canary-operation")), Token);
        return host;
    }

    private static EfAuditReader<AuditTestContext> Reader(IDbContextFactory<AuditTestContext> factory, ILogger? logger, ManualClock? clock = null) =>
        new(factory, new EfAuditReaderOptions { Logger = logger, TimeProvider = clock ?? new ManualClock(Start), MaxConcurrentReads = 1, MaxWaitingReads = 0 });

    private async Task<AuditReadStatus> RowAsync(EfAuditReader<AuditTestContext> reader, CancellationToken? token = null)
    {
        using AuditRowPage page = await reader.ReadRowAsync(Scope, "canary-event-1", token ?? Token);
        return page.Status;
    }

    private static string[] Secrets(SqliteReadHost host) => [host.ConnectionString, "audit.db", Scope, "canary-event", "canary-operation"];

    // Holds the connection open until the test releases it, or throws while it opens.
    private sealed class Opening : DbConnectionInterceptor
    {
        public Func<CancellationToken, Task>? OnOpening { get; set; }

        public override async ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (OnOpening is { } hook)
            {
                await hook(cancellationToken);
            }

            return result;
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ASuccessfulReadAndACancelledOne_LogNothing()
    {
        await using SqliteReadHost host = await SeededAsync();
        CapturingLogger log = new();
        using CancellationTokenSource caller = new();
        Opening opening = new() { OnOpening = async token => { await caller.CancelAsync(); await Task.Delay(Timeout.Infinite, token); } };
        EfAuditReader<AuditTestContext> healthy = Reader(host.NewFactory(), log);
        EfAuditReader<AuditTestContext> cancelled = Reader(host.NewFactory(b => b.AddInterceptors(opening)), log);

        Assert.AreEqual(AuditReadStatus.Success, await RowAsync(healthy));
        Assert.AreEqual(AuditReadStatus.Cancelled, await RowAsync(healthy, new CancellationToken(true)));
        Assert.AreEqual(AuditReadStatus.Cancelled, await RowAsync(cancelled, caller.Token));

        Assert.IsEmpty(log.Entries);
    }

    private static CapturedEntry Refusal(CapturingLogger log, string query, AuditReadStatus status, string[] secrets)
    {
        CapturedEntry entry = Assert.ContainsSingle(log.Entries.Where(e => e.Id.Id == 3000 && Equals(e["Status"], status) && (string)e["Query"]! == query).ToList());
        Assert.AreEqual((3000, "EfReaderRefused"), (entry.Id.Id, entry.Id.Name));
        CollectionAssert.AreEqual(new[] { "Query", "Status", "ExceptionType", "ErrorCode", "SqlState", "Suppressed" }, entry.Fields);
        DiagnosticAssertions.CarriesNothing(entry, secrets);
        return entry;
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task EachRefusal_IsAWarning_WithItsStatusAndTheKindOfQuery()
    {
        await using SqliteReadHost host = await SeededAsync();
        TestContextFactory factory = host.NewFactory();
        CapturingLogger log = new();
        EfAuditReader<AuditTestContext> reader = Reader(factory, log);

        using (AuditRowPage page = await reader.ReadRowsByOperationAsync(Scope, "canary-operation", cursor: "not a cursor", cancellationToken: Token))
        {
            Assert.AreEqual(AuditReadStatus.InvalidCursor, page.Status);
        }

        Assert.IsNull(Refusal(log, "Operation", AuditReadStatus.InvalidCursor, Secrets(host))["ExceptionType"]);

        factory.FailCreate = _ => new InvalidOperationException("injected: " + host.ConnectionString);
        Assert.AreEqual(AuditReadStatus.StorageUnavailable, (await reader.ReadEventAsync(Scope, "canary-event-1", Token)).Status);
        Assert.AreEqual("InvalidOperationException", Refusal(log, "Point", AuditReadStatus.StorageUnavailable, Secrets(host))["ExceptionType"]);
        factory.FailCreate = null;

        // A provider error, on a query of another kind, is under the same status: the minute has not passed, so it is counted.
        await host.ExecuteAsync("ALTER TABLE web3_audit_events RENAME TO elsewhere", Token);
        Assert.AreEqual(AuditReadStatus.StorageUnavailable, (await reader.ReadEventsByTimeAsync(Scope, From, To, cancellationToken: Token)).Status);
        Assert.HasCount(2, log.Entries);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ADatabaseThatCannotBeOpened_IsTheRefusalWarning_AndNoOtherOne()
    {
        using TempDirectory directory = new();
        string connectionString = new SqliteConnectionStringBuilder { DataSource = directory.Combine(Path.Combine("canary-missing", "audit.db")), Pooling = false }.ToString();
        CapturingLogger log = new();
        EfAuditReader<AuditTestContext> reader = Reader(new TestContextFactory(b => b.UseSqlite(connectionString)), log);

        Assert.AreEqual(AuditReadStatus.StorageUnavailable, await RowAsync(reader));
        Assert.AreEqual(AuditReadStatus.StorageUnavailable, (await reader.ReadEventAsync(Scope, "canary-event-1", Token)).Status);
        Assert.AreEqual(AuditReadStatus.StorageUnavailable, (await reader.ReadEventsByTimeAsync(Scope, From, To, cancellationToken: Token)).Status);

        Assert.ContainsSingle(log.Entries);
        CapturedEntry entry = Refusal(log, "Point", AuditReadStatus.StorageUnavailable, [directory.Path, connectionString, "audit.db", "unable to open", Scope]);
        Assert.AreEqual("SqliteException", entry["ExceptionType"]);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AProviderError_NamesTheDatabaseExceptionAndItsCode()
    {
        await using SqliteReadHost host = await SeededAsync();
        CapturingLogger log = new();
        await host.ExecuteAsync("ALTER TABLE web3_audit_events RENAME TO elsewhere", Token);

        Assert.AreEqual(AuditReadStatus.StorageUnavailable, await RowAsync(Reader(host.NewFactory(), log)));

        CapturedEntry entry = Refusal(log, "Point", AuditReadStatus.StorageUnavailable, [.. Secrets(host), "no such table"]);
        Assert.AreEqual("SqliteException", entry["ExceptionType"]);
        Assert.IsNotNull(entry["ErrorCode"]);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task SaturationAndTimeout_AreWarnings()
    {
        await using SqliteReadHost host = await SeededAsync();
        CapturingLogger log = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Opening opening = new() { OnOpening = async token => { entered.TrySetResult(); await release.Task.WaitAsync(token); } };
        EfAuditReader<AuditTestContext> held = new(host.NewFactory(b => b.AddInterceptors(opening)),
            new EfAuditReaderOptions { Logger = log, MaxConcurrentReads = 1, MaxWaitingReads = 0, ReadTimeout = TimeSpan.FromSeconds(60) });

        Task<AuditReadStatus> first = RowAsync(held);
        try
        {
            await entered.Task.WaitAsync(Token);
            Assert.AreEqual(AuditReadStatus.Saturated, await RowAsync(held));
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.AreEqual(AuditReadStatus.Success, await first);
        _ = Refusal(log, "Point", AuditReadStatus.Saturated, Secrets(host));

        // A read that only its own timeout ends, during the opening.
        Opening never = new() { OnOpening = token => Task.Delay(Timeout.Infinite, token) };
        CapturingLogger late = new();
        EfAuditReader<AuditTestContext> hasty = new(host.NewFactory(b => b.AddInterceptors(never)),
            new EfAuditReaderOptions { Logger = late, ReadTimeout = TimeSpan.FromMilliseconds(50) });
        Assert.AreEqual(AuditReadStatus.Timeout, await RowAsync(hasty));
        _ = Refusal(late, "Point", AuditReadStatus.Timeout, Secrets(host));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ADamagedRowAndALaterSchema_AreWarnings_OfTheirOwnStatuses()
    {
        await using SqliteReadHost host = await SeededAsync();
        CapturingLogger log = new();
        EfAuditReader<AuditTestContext> reader = Reader(host.NewFactory(), log);
        await host.TamperAsync(Scope, "canary-event-1", "kind", "canary-stored-text", Token);
        Assert.AreEqual(AuditReadStatus.CorruptRecord, await RowAsync(reader));
        await host.TamperAsync(Scope, "canary-event-1", "kind", "decision", Token);
        await host.TamperAsync(Scope, "canary-event-1", "schema_version", 2, Token);
        Assert.AreEqual(AuditReadStatus.UnsupportedSchemaVersion, await RowAsync(reader));

        _ = Refusal(log, "Point", AuditReadStatus.CorruptRecord, [.. Secrets(host), "canary-stored-text"]);
        _ = Refusal(log, "Point", AuditReadStatus.UnsupportedSchemaVersion, Secrets(host));
        Assert.HasCount(2, log.Entries);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ARowOfAnotherScopeThatTheDatabaseMatched_IsAnIntegrityWarning_WithNoIdentifier()
    {
        await using SqliteReadHost host = await SeededAsync(script => script.Replace("\"scope\" TEXT NOT NULL", "\"scope\" TEXT NOT NULL COLLATE NOCASE", StringComparison.Ordinal));
        CapturingLogger log = new();
        ManualClock clock = new(Start);
        EfAuditReader<AuditTestContext> reader = Reader(host.NewFactory(), log, clock);
        string other = Scope.ToUpperInvariant();

        for (int i = 0; i < 3; i++)
        {
            using AuditRowPage page = await reader.ReadRowAsync(other, "canary-event-1", Token);
            Assert.AreEqual(AuditReadStatus.IntegrityViolation, page.Status);
        }

        CapturedEntry entry = Assert.ContainsSingle(log.Entries);
        Assert.AreEqual((3001, "EfReaderIntegrity"), (entry.Id.Id, entry.Id.Name));
        CollectionAssert.AreEqual(new[] { "Query", "ProviderName", "Suppressed" }, entry.Fields);
        Assert.AreEqual(("Point", "Microsoft.EntityFrameworkCore.Sqlite"), ((string)entry["Query"]!, (string)entry["ProviderName"]!));
        DiagnosticAssertions.CarriesNothing(entry, Secrets(host));
        Assert.AreEqual(3L, reader.IntegrityViolations);

        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(AuditReadStatus.IntegrityViolation, (await reader.ReadEventAsync(other, "canary-event-1", Token)).Status);
        Assert.AreEqual(2L, log.Entries[1]["Suppressed"]);
    }

    // A later page is another statement than a first one, and its warnings name the same query.
    [TestMethod]
    [Timeout(60_000)]
    public async Task AWarningOfAReadWithACursor_NamesItsKindOfQuery()
    {
        await using SqliteReadHost host = await SeededAsync(script => script.Replace("\"scope\" TEXT NOT NULL", "\"scope\" TEXT NOT NULL COLLATE NOCASE", StringComparison.Ordinal));
        TestContextFactory factory = host.NewFactory();
        EfAuditReader<AuditTestContext> first = Reader(factory, null);
        string? operation;
        string? time;
        using (AuditRowPage page = await first.ReadRowsByOperationAsync(Scope, "canary-operation", pageSize: 1, cancellationToken: Token))
        {
            operation = page.NextCursor;
        }

        using (AuditRowPage page = await first.ReadRowsByTimeAsync(Scope, From, To, 1, cancellationToken: Token))
        {
            time = page.NextCursor;
        }

        Assert.IsNotNull(operation);
        Assert.IsNotNull(time);

        static async Task<AuditReadStatus> RowsAsync(ValueTask<AuditRowPage> read)
        {
            using AuditRowPage page = await read;
            return page.Status;
        }

        (string Query, Func<EfAuditReader<AuditTestContext>, string, Task<AuditReadStatus>> Read)[] reads =
        [
            ("Operation", (reader, scope) => RowsAsync(reader.ReadRowsByOperationAsync(scope, "canary-operation", cursor: operation, cancellationToken: Token))),
            ("Time", (reader, scope) => RowsAsync(reader.ReadRowsByTimeAsync(scope, From, To, cursor: time, cancellationToken: Token))),
            ("Operation", async (reader, scope) => (await reader.ReadEventsByOperationAsync(scope, "canary-operation", cursor: operation, cancellationToken: Token)).Status),
            ("Time", async (reader, scope) => (await reader.ReadEventsByTimeAsync(scope, From, To, cursor: time, cancellationToken: Token)).Status),
        ];

        foreach ((string query, Func<EfAuditReader<AuditTestContext>, string, Task<AuditReadStatus>> read) in reads)
        {
            // A reader of its own for each, so that the rate limit hides none of them.
            CapturingLogger log = new();
            EfAuditReader<AuditTestContext> reader = Reader(factory, log);

            Assert.AreEqual(AuditReadStatus.IntegrityViolation, await read(reader, Scope.ToUpperInvariant()));
            CapturedEntry entry = Assert.ContainsSingle(log.Entries);
            Assert.AreEqual((3001, query), (entry.Id.Id, (string)entry["Query"]!));
            DiagnosticAssertions.CarriesNothing(entry, Secrets(host));

            factory.FailCreate = _ => new IOException("injected");
            Assert.AreEqual(AuditReadStatus.StorageUnavailable, await read(reader, Scope));
            factory.FailCreate = null;
            _ = Refusal(log, query, AuditReadStatus.StorageUnavailable, Secrets(host));
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TenThousandRefusals_AreOneEntry_AndTheNextMinutesEntryCountsThem()
    {
        await using SqliteReadHost host = new();
        CapturingLogger log = new();
        ManualClock clock = new(Start);
        EfAuditReader<AuditTestContext> reader = Reader(host.NewFactory(), log, clock);
        const int Refused = 10_000;

        async Task BadCursorAsync()
        {
            using AuditRowPage page = await reader.ReadRowsByTimeAsync(Scope, From, To, cursor: "!", cancellationToken: Token);
            Assert.AreEqual(AuditReadStatus.InvalidCursor, page.Status);
        }

        for (int i = 0; i < Refused; i++)
        {
            await BadCursorAsync();
        }

        Assert.ContainsSingle(log.Entries);
        clock.Advance(TimeSpan.FromMinutes(1));
        await BadCursorAsync();
        Assert.HasCount(2, log.Entries);
        Assert.AreEqual((long)Refused - 1, log.Entries[1]["Suppressed"]);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AReadOverOneSecond_IsAWarning_AndOneOfExactlyASecondIsNot()
    {
        await using SqliteReadHost host = await SeededAsync();
        CapturingLogger log = new();
        ManualClock clock = new(Start);
        TimeSpan takes = TimeSpan.Zero;
        TestContextFactory factory = host.NewFactory();
        factory.OnCreated = _ => clock.Advance(takes);
        EfAuditReader<AuditTestContext> reader = Reader(factory, log, clock);

        takes = TimeSpan.FromSeconds(1);
        Assert.AreEqual(AuditReadStatus.Success, await RowAsync(reader));
        Assert.IsEmpty(log.Entries);

        takes = TimeSpan.FromSeconds(1) + TimeSpan.FromTicks(1);
        Assert.AreEqual(AuditReadStatus.Success, await RowAsync(reader));
        CapturedEntry entry = Assert.ContainsSingle(log.Entries);
        Assert.AreEqual((3002, "EfReaderSlowRead"), (entry.Id.Id, entry.Id.Name));
        CollectionAssert.AreEqual(new[] { "Query", "ElapsedMilliseconds", "Status", "Suppressed" }, entry.Fields);
        Assert.AreEqual(1000L, entry["ElapsedMilliseconds"]);
        Assert.AreEqual("Point", entry["Query"]);
        DiagnosticAssertions.CarriesNothing(entry, Secrets(host));

        takes = TimeSpan.FromSeconds(3);
        Assert.AreEqual(AuditReadStatus.Success, (await reader.ReadEventsByOperationAsync(Scope, "canary-operation", cancellationToken: Token)).Status);
        Assert.HasCount(1, log.Entries, "one a minute");
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow(AuditReadStatus.StorageUnavailable)]
    [DataRow(AuditReadStatus.Timeout)]
    public async Task ASlowReadThatReturnsNothing_IsWarnedOfAsRefusedAndAsSlow(AuditReadStatus status)
    {
        await using SqliteReadHost host = await SeededAsync();
        CapturingLogger log = new();
        ManualClock clock = new(Start);

        // The opening fails, or lasts until the read's own timeout ends it.
        Opening opening = new()
        {
            OnOpening = token => status == AuditReadStatus.Timeout ? Task.Delay(Timeout.Infinite, token) : throw new InvalidOperationException("injected"),
        };
        TestContextFactory factory = host.NewFactory(b => b.AddInterceptors(opening));
        factory.OnCreated = _ => clock.Advance(TimeSpan.FromSeconds(3));
        EfAuditReader<AuditTestContext> reader = new(factory, new EfAuditReaderOptions
        {
            Logger = log,
            TimeProvider = clock,
            ReadTimeout = status == AuditReadStatus.Timeout ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(30),
        });

        Assert.AreEqual(status, await RowAsync(reader));

        CollectionAssert.AreEqual(new[] { 3000, 3002 }, log.Entries.Select(e => e.Id.Id).ToArray());
        Assert.IsTrue(log.Entries.All(e => Equals(e["Status"], status)));
        Assert.AreEqual(3000L, log.Entries[1]["ElapsedMilliseconds"]);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheLoggersOwnTime_IsNotCountedAsTheReads()
    {
        await using SqliteReadHost host = new();
        CapturingLogger log = new();
        ManualClock clock = new(Start);
        log.OnLog = () => clock.Advance(TimeSpan.FromSeconds(5));
        EfAuditReader<AuditTestContext> reader = Reader(host.NewFactory(), log, clock);

        using AuditRowPage page = await reader.ReadRowsByTimeAsync(Scope, From, To, cursor: "!", cancellationToken: Token);

        Assert.AreEqual(3000, Assert.ContainsSingle(log.Entries).Id.Id, "the refusal, and no slow read after a slow sink");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ADisabledLogger_AddsNothingToARefusedRead()
    {
        await using SqliteReadHost host = new();
        List<long> bytes = [];
        foreach (ILogger? logger in new ILogger?[] { null, new DiscardingLogger(enabled: false) })
        {
            EfAuditReader<AuditTestContext> reader = Reader(host.NewFactory(), logger);
            Action<int> refused = _ =>
            {
                using AuditRowPage page = reader.ReadRowsByTimeAsync(Scope, From, To, cursor: "!").ResultBlocking();
                GC.KeepAlive(page);
            };
            refused(0);

            bytes.Add(Allocations.SmallestBatch(refused));
        }

        Assert.AreNotEqual(0L, bytes[0]);
        Assert.AreEqual(bytes[0], bytes[1]);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AReadIsTimed_OnlyWhileWarningsAreWanted()
    {
        await using SqliteReadHost host = await SeededAsync();
        foreach ((ILogger? logger, bool timed) in new (ILogger?, bool)[]
        {
            (null, false),
            (new CapturingLogger { MinimumLevel = LogLevel.Error }, false),
            (new CapturingLogger { ThrowOnIsEnabled = new InvalidOperationException() }, false),
            (new CapturingLogger(), true),
        })
        {
            ManualClock clock = new(Start);

            Assert.AreEqual(AuditReadStatus.Success, await RowAsync(Reader(host.NewFactory(), logger, clock)));

            Assert.AreEqual(timed ? 2 : 0, clock.TimestampsRead);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow("a damaged row", AuditReadStatus.CorruptRecord)]
    [DataRow("a factory that fails", AuditReadStatus.StorageUnavailable)]
    [DataRow("a slow read", AuditReadStatus.Success)]
    public async Task ALoggerStuckOnAWarning_HoldsNoSlotOrConnectionOfTheReader(string warning, AuditReadStatus first)
    {
        await using SqliteReadHost host = await SeededAsync();
        await host.TamperAsync(Scope, "canary-event-2", "kind", "canary-stored-text", Token);
        OpenConnections connections = new();
        ManualClock clock = new(Start);
        TestContextFactory factory = host.NewFactory(b => b.AddInterceptors(connections));
        int creations = 0;
        factory.FailCreate = _ => warning == "a factory that fails" && ++creations == 1 ? new InvalidOperationException("injected") : null;
        factory.OnCreated = _ => clock.Advance(warning == "a slow read" ? TimeSpan.FromSeconds(2) : TimeSpan.Zero);
        CapturingLogger log = new();
        EfAuditReader<AuditTestContext> reader = Reader(factory, log, clock);
        using StuckSink sink = new(log);

        Task<AuditReadStatus> stuck = Task.Run(async () =>
        {
            using AuditRowPage page = await reader.ReadRowAsync(Scope, warning == "a damaged row" ? "canary-event-2" : "canary-event-1", Token);
            return page.Status;
        });
        try
        {
            await sink.Entered.WaitAsync(Token);

            Assert.AreEqual(0, reader.InFlightReads);
            Assert.AreEqual(0, connections.Open);
            Assert.AreEqual(AuditReadStatus.Success, await RowAsync(reader));
        }
        finally
        {
            sink.Release();
        }

        Assert.AreEqual(first, await stuck);
    }

    // Fails at its first use, where EF Core runs the host's configuration.
    private sealed class FailsAtFirstUse(DbContextOptions<FailsAtFirstUse> options, Exception fault) : DbContext(options)
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) => throw fault;
    }

    private sealed class FailsAtFirstUseFactory(Exception fault) : IDbContextFactory<FailsAtFirstUse>
    {
        public FailsAtFirstUse CreateDbContext() => new(new DbContextOptionsBuilder<FailsAtFirstUse>().UseSqlite("Data Source=:memory:").Options, fault);
    }

    // The exception is kept at each of the three places a read can fail: making the context, its first use and the query.
    [TestMethod]
    [Timeout(60_000)]
    [DataRow("the factory", "NotSupportedException")]
    [DataRow("the context's first use", "TimeZoneNotFoundException")]
    [DataRow("the connection", "FormatException")]
    public async Task ARefusal_NamesTheExceptionFromWhereverTheReadFailed(string where, string exceptionType)
    {
        await using SqliteReadHost host = await SeededAsync();
        CapturingLogger log = new();
        AuditReadStatus status;
        if (where == "the context's first use")
        {
            FailsAtFirstUseFactory broken = new(new TimeZoneNotFoundException("injected: " + Scope));
            EfAuditReader<FailsAtFirstUse> reader = new(broken, new EfAuditReaderOptions { Logger = log });
            using AuditRowPage page = await reader.ReadRowAsync(Scope, "canary-event-1", Token);
            status = page.Status;
        }
        else
        {
            Opening opening = new() { OnOpening = _ => throw new FormatException("injected: " + Scope) };
            TestContextFactory factory = host.NewFactory(b => b.AddInterceptors(opening));
            factory.FailCreate = _ => where == "the factory" ? new NotSupportedException("injected: " + Scope) : null;
            status = await RowAsync(Reader(factory, log));
        }

        Assert.AreEqual(AuditReadStatus.StorageUnavailable, status);
        Assert.ContainsSingle(log.Entries);
        Assert.AreEqual(exceptionType, Refusal(log, "Point", AuditReadStatus.StorageUnavailable, Secrets(host))["ExceptionType"]);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AReadThatThrowsForAMisconfiguration_LogsNothing()
    {
        CapturingLogger log = new();
        EfAuditReader<FailsAtFirstUse> reader = new(new FailsAtFirstUseFactory(new InvalidOperationException("injected")), new EfAuditReaderOptions { Logger = log });

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => (await reader.ReadRowAsync(Scope, "canary-event-1", Token)).Dispose());

        Assert.IsEmpty(log.Entries);
        Assert.AreEqual(0, reader.InFlightReads);
    }

    // Returns its context on another thread, so that a read suspends before it has one, as a read on a server does.
    private sealed class Yielding(IDbContextFactory<AuditTestContext> inner) : IDbContextFactory<AuditTestContext>
    {
        public AuditTestContext CreateDbContext() => inner.CreateDbContext();

        public async Task<AuditTestContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            return inner.CreateDbContext();
        }
    }

    // A read that is logged and has nothing to report keeps one small object for its log: no second state machine around the read,
    // and no closure for an exception that was not thrown. Either of those costs more than the bound.
    [TestMethod]
    [Timeout(120_000)]
    public async Task ASuccessfulReadWithALogger_AllocatesAtMost96BytesMoreThanWithout()
    {
        await using SqliteReadHost host = await SeededAsync();
        PooledDbContextFactory<AuditTestContext> pooled = new(new DbContextOptionsBuilder<AuditTestContext>().UseSqlite(host.ConnectionString).Options);
        EfAuditReader<AuditTestContext> silent = Reader(new Yielding(pooled), null);
        EfAuditReader<AuditTestContext> logged = Reader(new Yielding(pooled), new DiscardingLogger(enabled: true));

        // The process-wide counter across one call, and the median of each reader's calls: a read's allocation has two levels a few
        // hundred bytes apart, so the smallest call of one reader can be on the lower level when none of the other's is.
        long[][] samples = [new long[150], new long[150]];
        for (int i = 0; i < 400; i++)
        {
            int which = i % 2;
            long before = GC.GetTotalAllocatedBytes(precise: true);
            AuditReadStatus status = await RowAsync(which == 0 ? silent : logged);
            long bytes = GC.GetTotalAllocatedBytes(precise: true) - before;
            Assert.AreEqual(AuditReadStatus.Success, status);
            if (i >= 100)
            {
                samples[which][(i - 100) / 2] = bytes;
            }
        }

        long without = AllocationSamples.Summarise(samples[0]).Median;
        long withOne = AllocationSamples.Summarise(samples[1]).Median;
        TestContext.WriteLine($"{without} B without a logger, {withOne} B with one");
        Assert.IsLessThanOrEqualTo(without + 96, withOne);
    }

    // Every read that logs and the ones beside them, as what the caller got.
    private async Task<List<string>> ScenarioAsync(ILogger? logger)
    {
        await using SqliteReadHost host = await SeededAsync(script => script.Replace("\"scope\" TEXT NOT NULL", "\"scope\" TEXT NOT NULL COLLATE NOCASE", StringComparison.Ordinal));
        TestContextFactory factory = host.NewFactory();
        ManualClock clock = new(Start);
        factory.OnCreated = _ => clock.Advance(TimeSpan.FromSeconds(2));
        EfAuditReader<AuditTestContext> reader = Reader(factory, logger, clock);
        List<string> outcomes = [];

        async Task RowsAsync(ValueTask<AuditRowPage> read)
        {
            using AuditRowPage page = await read;
            outcomes.Add(page.Status == AuditReadStatus.Success ? $"{page.Status} {page.Count} {page.NextCursor}" : $"{page.Status}");
        }

        async Task EventsAsync(ValueTask<AuditEventPage> read)
        {
            AuditEventPage page = await read;
            outcomes.Add(page.Status == AuditReadStatus.Success ? $"{page.Status} {string.Join(',', page.Events.Select(e => e.EventId))} {page.NextCursor}" : $"{page.Status}");
        }

        await RowsAsync(reader.ReadRowAsync(Scope, "canary-event-1", Token));
        await RowsAsync(reader.ReadRowsByOperationAsync(Scope, "canary-operation", pageSize: 2, cancellationToken: Token));
        await EventsAsync(reader.ReadEventsByTimeAsync(Scope, From, To, cancellationToken: Token));
        await RowsAsync(reader.ReadRowsByTimeAsync(Scope, From, To, cursor: "!", cancellationToken: Token));
        await RowsAsync(reader.ReadRowAsync(Scope.ToUpperInvariant(), "canary-event-1", Token));
        await EventsAsync(reader.ReadEventAsync(Scope.ToUpperInvariant(), "canary-event-1", Token));
        factory.FailCreate = _ => new InvalidOperationException("injected");
        await RowsAsync(reader.ReadRowAsync(Scope, "canary-event-1", Token));
        factory.FailCreate = null;
        await host.ExecuteAsync("ALTER TABLE web3_audit_events RENAME TO elsewhere", Token);
        await EventsAsync(reader.ReadEventAsync(Scope, "canary-event-1", Token));
        Assert.AreEqual(0, reader.InFlightReads);
        return outcomes;
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ALoggerThatIsAbsentDisabledOrThrowing_ChangesNoRead()
    {
        CapturingLogger enabled = new();
        CapturingLogger disabled = new() { MinimumLevel = LogLevel.Error };

        List<string> without = await ScenarioAsync(null);

        CollectionAssert.AreEqual(without, await ScenarioAsync(enabled));
        CollectionAssert.AreEqual(without, await ScenarioAsync(disabled));
        CollectionAssert.AreEqual(without, await ScenarioAsync(new CapturingLogger { ThrowOnLog = new InvalidOperationException() }));
        CollectionAssert.AreEqual(without, await ScenarioAsync(new CapturingLogger { ThrowOnIsEnabled = new InvalidOperationException() }));
        CollectionAssert.IsSubsetOf(new[] { 3000, 3001, 3002 }, enabled.Entries.Select(e => e.Id.Id).Distinct().ToArray());
        Assert.IsEmpty(disabled.Entries);
    }
}
