using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace EccentricWare.Web3.Auditing.Tests.Diagnostics;

/// <summary>
/// What the EF writer logs, on SQLite files: an UNKNOWN receipt, a write stored without verified durability, a saturated
/// refusal and a database that cannot be used before the save. Nothing else logs, no entry holds anything of an event or a message, and no logger changes a receipt.
/// </summary>
[TestClass]
public sealed class EfWriterDiagnosticsTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);

    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Token => TestContext.CancellationToken;

    private static EfAuditWriter<AuditTestContext> Writer(TestContextFactory factory, ILogger? logger, ManualClock? clock = null, int maxWaitingWrites = 32, int? maxEventBytes = null) =>
        new(factory, new EfAuditWriterOptions
        {
            WriterId = "ef:diag",
            Logger = logger,
            TimeProvider = clock ?? new ManualClock(Start),
            MaxWaitingWrites = maxWaitingWrites,
            MaxEventBytes = maxEventBytes ?? EfAuditWriterOptions.DefaultMaxEventBytes,
        });

    // An insert that never reaches the database: the save fails and the resolution read finds nothing.
    private static CommandScript FailingInsert(Exception? failure = null) => new()
    {
        OnExecuting = (text, _) => text.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
            ? throw failure ?? new IOException("injected: canary-message Key (scope, event_id)=(canary-scope-7f3a)")
            : Task.CompletedTask,
    };

    private static string[] Secrets(SqliteFile file) => [file.Path, Path.GetDirectoryName(file.Path)!, file.ConnectionString, "audit.db"];

    [TestMethod]
    [Timeout(60_000)]
    public async Task HealthyAndRefusedWrites_LogNothing()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        CapturingLogger log = new();
        EfAuditWriter<AuditTestContext> writer = Writer(file.NewFactory(), log, maxEventBytes: OutcomeBattery.RecommendedMaxEventBytes);

        IReadOnlyList<BatteryStep> steps = await OutcomeBattery.RunAsync(writer);

        Assert.IsTrue(steps.Any(s => s.Receipt.Reason == AuditReceiptReason.Conflict) && steps.Any(s => s.Receipt.Reason == AuditReceiptReason.EventTooLarge));
        Assert.IsEmpty(log.Entries, "committed, duplicate, conflict, cancelled and oversized are the writer working");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ASaveThatFailsAndFindsNoRow_IsAWarning_WithTheExceptionsTypeOnly()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        CapturingLogger log = new();
        EfAuditWriter<AuditTestContext> writer = Writer(file.NewFactory(b => b.AddInterceptors(FailingInsert())), log);

        AuditReceipt receipt = await writer.WriteAsync(DiagnosticAssertions.Canary(), Token);

        Assert.AreEqual(AuditReceiptStatus.Unknown, receipt.Status);
        CapturedEntry entry = Assert.ContainsSingle(log.Entries);
        Assert.AreEqual((2100, "EfWriterUnknown"), (entry.Id.Id, entry.Id.Name));
        CollectionAssert.AreEqual(new[] { "WriterId", "ExceptionType", "ErrorCode", "SqlState", "ResolutionExceptionType", "Suppressed" }, entry.Fields);
        Assert.AreEqual("ef:diag", entry["WriterId"]);
        Assert.AreEqual("IOException", entry["ExceptionType"]);
        Assert.IsNull(entry["ResolutionExceptionType"]);
        Assert.IsNull(entry["SqlState"]);
        DiagnosticAssertions.CarriesNothing(entry, Secrets(file));
    }

    // Nothing was thrown, so the entry has no type to name: its text says what that means.
    [TestMethod]
    [Timeout(60_000)]
    public async Task ASaveThatReportsNoRowWritten_IsAWarning_WithNoException()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        CapturingLogger log = new();
        EfAuditWriter<ReportsNoRowContext> writer = new(
            new ReportsNoRowFactory(new DbContextOptionsBuilder<ReportsNoRowContext>().UseSqlite(file.ConnectionString).Options, stores: false),
            new EfAuditWriterOptions { Logger = log, WriterId = "ef:diag" });

        AuditReceipt receipt = await writer.WriteAsync(DiagnosticAssertions.Canary(), Token);

        Assert.AreEqual(AuditReceiptStatus.Unknown, receipt.Status);
        CapturedEntry entry = Assert.ContainsSingle(log.Entries);
        Assert.AreEqual((2100, "EfWriterUnknown"), (entry.Id.Id, entry.Id.Name));
        Assert.IsNull(entry["ExceptionType"]);
        Assert.IsNull(entry["ResolutionExceptionType"]);
        Assert.Contains("reported no row written", entry.Message);
        DiagnosticAssertions.CarriesNothing(entry, Secrets(file));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ADatabaseError_IsDescribedByItsTypeAndCode_AndAFailedResolutionReadByItsType()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        CapturingLogger log = new();
        TestContextFactory factory = file.NewFactory();
        EfAuditWriter<AuditTestContext> writer = Writer(factory, log);
        Web3AuditEvent entry = DiagnosticAssertions.Canary();
        Assert.AreEqual(AuditReceiptStatus.Committed, (await writer.WriteAsync(entry, Token)).Status);

        // The same key again: a real primary key violation, and then no context for the resolution read.
        int created = factory.Creates;
        factory.FailCreate = number => number == created + 2 ? new TimeoutException("injected: canary-message " + file.ConnectionString) : null;
        AuditReceipt receipt = await writer.WriteAsync(entry, Token);

        Assert.AreEqual(AuditReceiptStatus.Unknown, receipt.Status);
        CapturedEntry logged = Assert.ContainsSingle(log.Entries);
        Assert.AreEqual("SqliteException", logged["ExceptionType"]);
        Assert.IsNotNull(logged["ErrorCode"]);
        Assert.AreEqual("TimeoutException", logged["ResolutionExceptionType"]);
        DiagnosticAssertions.CarriesNothing(logged, [.. Secrets(file), "UNIQUE", "constraint"]);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AMissingTable_IsOneWarningAMinute_WithTheSuppressedCount()
    {
        using SqliteFile file = new();
        CapturingLogger log = new();
        ManualClock clock = new(Start);
        EfAuditWriter<AuditTestContext> writer = Writer(file.NewFactory(), log, clock);
        const int Failures = 50;

        for (int i = 0; i < Failures; i++)
        {
            Assert.AreEqual(AuditReceiptStatus.Unknown, (await writer.WriteAsync(TestEvents.Numbered(i), Token)).Status);
        }

        Assert.ContainsSingle(log.Entries);
        Assert.AreEqual("SqliteException", log.Entries[0]["ResolutionExceptionType"]);
        clock.Advance(TimeSpan.FromMinutes(1));
        _ = await writer.WriteAsync(TestEvents.Numbered(Failures), Token);

        Assert.HasCount(2, log.Entries);
        Assert.AreEqual((long)Failures - 1, log.Entries[1]["Suppressed"]);
        DiagnosticAssertions.CarriesNothing(log.Entries[0], [.. Secrets(file), "no such table", "evt-"]);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AWriteStoredWithoutVerifiedDurability_IsAWarning_AfterItsPlaceIsGivenBack()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        CapturingLogger log = new();
        ManualClock clock = new(Start);
        EfAuditWriter<AuditTestContext> writer = Writer(file.NewFactory(b => b.AddInterceptors(new PragmaInterceptor("synchronous=OFF"))), log, clock);
        List<int> inFlight = [];
        log.OnLog = () => inFlight.Add(writer.InFlightWrites);
        Web3AuditEvent entry = DiagnosticAssertions.Canary();

        // A new row, and then the same event again, which the resolution read answers.
        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), Outcome(await writer.WriteAsync(entry, Token)));
        CapturedEntry first = Assert.ContainsSingle(log.Entries);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry), Outcome(await writer.WriteAsync(entry, Token)));

        Assert.HasCount(2, log.Entries);
        Assert.AreEqual((2101, "EfWriterNotVerified"), (first.Id.Id, first.Id.Name));
        CollectionAssert.AreEqual(new[] { "WriterId", "ProviderName", "Suppressed" }, first.Fields);
        Assert.AreEqual("Microsoft.EntityFrameworkCore.Sqlite", first["ProviderName"]);
        CollectionAssert.AreEqual(new[] { 0, 0 }, inFlight);
        DiagnosticAssertions.CarriesNothing(first, Secrets(file));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ASaturatedRefusal_IsOneWarningAMinute_HoweverManyThereAre()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        CapturingLogger log = new();
        ManualClock clock = new(Start);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CommandScript hold = new()
        {
            OnExecuting = async (text, token) =>
            {
                if (text.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase))
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(token);
                }
            },
        };
        EfAuditWriter<AuditTestContext> writer = Writer(file.NewFactory(b => b.AddInterceptors(hold)), log, clock, maxWaitingWrites: 0);
        Task<AuditReceipt> held = writer.WriteAsync(TestEvents.Numbered(1), Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(Token);
            const int Refused = 10_000;
            for (int i = 0; i < Refused; i++)
            {
                Assert.AreEqual(AuditReceiptReason.Saturated, (await writer.WriteAsync(DiagnosticAssertions.Canary(), Token)).Reason);
            }

            CapturedEntry entry = Assert.ContainsSingle(log.Entries);
            Assert.AreEqual((2102, "EfWriterSaturated"), (entry.Id.Id, entry.Id.Name));
            CollectionAssert.AreEqual(new[] { "WriterId", "Suppressed" }, entry.Fields);
            DiagnosticAssertions.CarriesNothing(entry, Secrets(file));

            clock.Advance(TimeSpan.FromMinutes(1));
            _ = await writer.WriteAsync(TestEvents.Numbered(2), Token);
            Assert.HasCount(2, log.Entries);
            Assert.AreEqual((long)Refused - 1, log.Entries[1]["Suppressed"]);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.AreEqual(AuditReceiptStatus.Committed, (await held).Status);
    }

    private static (AuditReceiptStatus, AuditReceiptReason) Outcome(AuditReceipt receipt) => (receipt.Status, receipt.Reason);

    private static readonly (AuditReceiptStatus, AuditReceiptReason) Unavailable = (AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable);

    // A database file in a directory that does not exist: SQLite cannot open it.
    private static string UnopenableConnectionString(TempDirectory directory) =>
        new SqliteConnectionStringBuilder { DataSource = directory.Combine(Path.Combine("canary-missing", "audit.db")), Pooling = false }.ToString();

    private static TestContextFactory SqliteFactory(string connectionString, Action<DbContextOptionsBuilder<AuditTestContext>>? configure = null) => new(builder =>
    {
        builder.UseSqlite(connectionString);
        configure?.Invoke(builder);
    });

    [TestMethod]
    [Timeout(60_000)]
    public async Task ADatabaseThatCannotBeOpened_IsOneStorageWarningAMinute_WithTheSuppressedCount()
    {
        using TempDirectory directory = new();
        string connectionString = UnopenableConnectionString(directory);
        CapturingLogger log = new();
        ManualClock clock = new(Start);
        EfAuditWriter<AuditTestContext> writer = Writer(SqliteFactory(connectionString), log, clock);
        const int Failures = 50;

        for (int i = 0; i < Failures; i++)
        {
            Assert.AreEqual(Unavailable, Outcome(await writer.WriteAsync(DiagnosticAssertions.Canary(), Token)));
        }

        CapturedEntry entry = Assert.ContainsSingle(log.Entries);
        Assert.AreEqual((2103, "EfWriterUnavailable"), (entry.Id.Id, entry.Id.Name));
        CollectionAssert.AreEqual(new[] { "WriterId", "ExceptionType", "ErrorCode", "SqlState", "Suppressed" }, entry.Fields);
        Assert.AreEqual("ef:diag", entry["WriterId"]);
        Assert.AreEqual("SqliteException", entry["ExceptionType"]);
        Assert.IsNotNull(entry["ErrorCode"]);
        Assert.IsNull(entry["SqlState"]);
        Assert.AreEqual(0L, entry["Suppressed"]);
        DiagnosticAssertions.CarriesNothing(entry, directory.Path, connectionString, "audit.db", "unable to open", "SQLite Error");

        clock.Advance(TimeSpan.FromMinutes(1));
        _ = await writer.WriteAsync(DiagnosticAssertions.Canary(), Token);

        Assert.HasCount(2, log.Entries);
        Assert.AreEqual((long)Failures - 1, log.Entries[1]["Suppressed"]);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AFactoryThatCannotCreateAContext_IsAStorageWarning_WithTheExceptionsTypeOnly()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        CapturingLogger log = new();
        TestContextFactory factory = file.NewFactory();
        factory.FailCreate = _ => new TimeoutException("injected: canary-message " + file.ConnectionString);
        EfAuditWriter<AuditTestContext> writer = Writer(factory, log);

        Assert.AreEqual(Unavailable, Outcome(await writer.WriteAsync(DiagnosticAssertions.Canary(), Token)));

        CapturedEntry entry = Assert.ContainsSingle(log.Entries);
        Assert.AreEqual(2103, entry.Id.Id);
        Assert.AreEqual("TimeoutException", entry["ExceptionType"]);
        Assert.IsNull(entry["ErrorCode"]);
        DiagnosticAssertions.CarriesNothing(entry, Secrets(file));
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow("while the context is created")]
    [DataRow("while the connection is opened")]
    public async Task AWriteTheCallerCancelsBeforeTheSave_IsNotAStorageWarning(string when)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        CapturingLogger log = new();
        using CancellationTokenSource caller = new();
        TestContextFactory factory = file.NewFactory();
        if (when == "while the context is created")
        {
            factory.FailCreate = _ =>
            {
                caller.Cancel();
                return new OperationCanceledException(caller.Token);
            };
        }
        else
        {
            factory.OnCreated = _ => caller.Cancel();
        }

        EfAuditWriter<AuditTestContext> writer = Writer(factory, log);

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), caller.Token);

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled), Outcome(receipt));
        Assert.IsEmpty(log.Entries);

        // Nothing of the cancelled write is left for the next warning to report.
        factory.OnCreated = null;
        factory.FailCreate = _ => new TimeoutException("injected");
        Assert.AreEqual(Unavailable, Outcome(await writer.WriteAsync(TestEvents.Numbered(2), Token)));
        Assert.AreEqual("TimeoutException", Assert.ContainsSingle(log.Entries)["ExceptionType"]);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AStorageRefusal_HasItsOwnLimit_SoAnUnknownWriteOfTheSameMinuteDoesNotHideIt()
    {
        using SqliteFile file = new();
        CapturingLogger log = new();
        TestContextFactory factory = file.NewFactory();
        EfAuditWriter<AuditTestContext> writer = Writer(factory, log);

        // No table: UNKNOWN. Then no context at all.
        Assert.AreEqual(AuditReceiptStatus.Unknown, (await writer.WriteAsync(TestEvents.Numbered(1), Token)).Status);
        factory.FailCreate = _ => new TimeoutException("injected");
        Assert.AreEqual(Unavailable, Outcome(await writer.WriteAsync(TestEvents.Numbered(2), Token)));

        CollectionAssert.AreEqual(new[] { 2100, 2103 }, log.Entries.Select(e => e.Id.Id).ToArray());
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ADisabledLogger_IsSilentAndAddsNothingToAStorageRefusal()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        Web3AuditEvent refused = TestEvents.Numbered(1);
        _ = refused.ContentFingerprint;
        InvalidOperationException failure = new("injected");
        CapturingLogger silent = new() { MinimumLevel = LogLevel.Error };
        TestContextFactory factory = file.NewFactory();
        factory.FailCreate = _ => failure;
        Assert.AreEqual(Unavailable, Outcome(await Writer(factory, silent).WriteAsync(refused, Token)));
        Assert.IsEmpty(silent.Entries);

        // The factory throws before the first await, so the write completes on the calling thread, where it is measured: with no
        // logger, a disabled one and an enabled one within its minute.
        EfAuditWriter<AuditTestContext>[] writers = [Writer(factory, null), Writer(factory, new DiscardingLogger(enabled: false)), Writer(factory, new DiscardingLogger())];
        foreach (EfAuditWriter<AuditTestContext> writer in writers)
        {
            _ = await writer.WriteAsync(refused, Token);
        }

        long[] bytes = Allocations.SmallestBatches([.. writers.Select(writer => new Action<int>(_ => GC.KeepAlive(writer.WriteAsync(refused, CancellationToken.None).ResultBlocking())))]);

        // No more, not the same: the path throws, and the JIT can make the first writer measured allocate 24 bytes more for a while.
        Assert.AreNotEqual(0L, bytes[0]);
        Assert.IsLessThanOrEqualTo(bytes[0], bytes[1], "a disabled logger");
        Assert.IsLessThanOrEqualTo(bytes[0], bytes[2], "an enabled one, within its minute");
    }

    // Every outcome the writer can reach that logs, and the ones beside them.
    private async Task<List<string>> ScenarioAsync(ILogger? logger)
    {
        List<string> outcomes = [];
        foreach (Action<DbContextOptionsBuilder<AuditTestContext>> configure in new Action<DbContextOptionsBuilder<AuditTestContext>>[]
        {
            _ => { },
            b => b.AddInterceptors(new PragmaInterceptor("synchronous=OFF")),
            b => b.ReplaceService<IDatabaseProvider, RenamedProvider>(),
            b => b.AddInterceptors(FailingInsert()),
        })
        {
            using SqliteFile file = new SqliteFile().CreateSchema();
            EfAuditWriter<AuditTestContext> writer = Writer(file.NewFactory(configure), logger, maxEventBytes: OutcomeBattery.RecommendedMaxEventBytes);
            outcomes.AddRange((await OutcomeBattery.RunAsync(writer)).Select(step => $"{step.Receipt.Status}/{step.Receipt.Reason}"));
        }

        using SqliteFile missing = new();
        outcomes.Add(Outcome(await Writer(missing.NewFactory(), logger).WriteAsync(TestEvents.Numbered(1), Token)).ToString());
        using TempDirectory directory = new();
        outcomes.Add(Outcome(await Writer(SqliteFactory(UnopenableConnectionString(directory)), logger).WriteAsync(TestEvents.Numbered(1), Token)).ToString());
        return outcomes;
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ALoggerThatIsAbsentDisabledOrThrowing_ChangesNoReceipt()
    {
        CapturingLogger enabled = new();
        CapturingLogger disabled = new() { MinimumLevel = LogLevel.Error };

        List<string> without = await ScenarioAsync(null);

        CollectionAssert.Contains(without, "Unknown/None");
        CollectionAssert.Contains(without, "Accepted/DuplicateRetry");
        CollectionAssert.Contains(without, "Failed/Conflict");
        Assert.AreEqual(Unavailable.ToString(), without[^1]);
        CollectionAssert.AreEqual(without, await ScenarioAsync(enabled));
        CollectionAssert.AreEqual(without, await ScenarioAsync(disabled));
        CollectionAssert.AreEqual(without, await ScenarioAsync(new CapturingLogger { ThrowOnLog = new InvalidOperationException() }));
        CollectionAssert.AreEqual(without, await ScenarioAsync(new CapturingLogger { ThrowOnIsEnabled = new InvalidOperationException() }));
        Assert.IsNotEmpty(enabled.Entries);
        Assert.IsEmpty(disabled.Entries);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ADisabledLogger_AddsNothingToASaturatedRefusal_WhichReachesTheLogCall()
    {
        // One insert is held in the database, so every further write is refused as saturated, which the writer warns of.
        using SqliteFile file = new SqliteFile().CreateSchema();
        Web3AuditEvent refused = TestEvents.Numbered(2);
        _ = refused.ContentFingerprint;
        List<long> bytes = [];
        foreach (ILogger? logger in new ILogger?[] { null, new DiscardingLogger(enabled: false), new DiscardingLogger() })
        {
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            EfAuditWriter<AuditTestContext> writer = Writer(file.NewFactory(b => b.AddInterceptors(Held(entered, release))), logger, maxWaitingWrites: 0);
            Task<AuditReceipt> held = writer.WriteAsync(TestEvents.Numbered(100 + bytes.Count), Token).AsTask();
            try
            {
                await entered.Task.WaitAsync(Token);
                Assert.AreEqual(AuditReceiptReason.Saturated, (await writer.WriteAsync(refused, Token)).Reason);

                bytes.Add(Allocations.SmallestBatch(_ => GC.KeepAlive(writer.WriteAsync(refused, CancellationToken.None).ResultBlocking())));
            }
            finally
            {
                release.TrySetResult();
            }

            _ = await held;
        }

        Assert.AreNotEqual(0L, bytes[0]);
        Assert.AreEqual(bytes[0], bytes[1], "a disabled logger");
        Assert.AreEqual(bytes[0], bytes[2], "an enabled one, within its minute");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheSavesException_IsKeptOnlyWhileWarningsAreEnabled()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        CapturingLogger log = new() { MinimumLevel = LogLevel.Error };
        CommandScript script = FailingInsert();

        // Disabled while the save fails, and enabled by the time of the resolution read: the entry is written, and it can only
        // name the save's exception if the writer had kept it, which costs an allocation, while nothing wanted it.
        script.OnExecuted = (_, _) =>
        {
            log.MinimumLevel = LogLevel.Trace;
            return Task.CompletedTask;
        };
        EfAuditWriter<AuditTestContext> writer = Writer(file.NewFactory(b => b.AddInterceptors(script)), log);

        Assert.AreEqual(AuditReceiptStatus.Unknown, (await writer.WriteAsync(TestEvents.Numbered(1), Token)).Status);

        Assert.IsNull(Assert.ContainsSingle(log.Entries)["ExceptionType"]);
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow("a save that fails and finds no row")]
    [DataRow("a resolution read that fails")]
    [DataRow("a write whose durability is not verified")]
    [DataRow("a file that is not a database")]
    public async Task ALoggerStuckOnAWarning_HoldsNoPlaceOrConnectionOfTheWriter(string warning)
    {
        using SqliteFile file = new();
        if (warning == "a file that is not a database")
        {
            // It opens, and fails at the durability check, with the connection open.
            File.WriteAllText(file.Path, new string('x', 4096));
        }
        else
        {
            file.CreateSchema();
        }

        OpenConnections connections = new();
        int inserts = 0;
        int selects = 0;
        CommandScript script = new()
        {
            OnExecuting = (text, _) =>
                (text.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase) && warning != "a write whose durability is not verified" && ++inserts == 1)
                || (text.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) && warning == "a resolution read that fails" && ++selects == 1)
                    ? throw new IOException("injected")
                    : Task.CompletedTask,
        };
        DbConnectionInterceptor[] interceptors = warning == "a write whose durability is not verified"
            ? [connections, new PragmaInterceptor("synchronous=OFF")]
            : [connections];
        CapturingLogger log = new();
        EfAuditWriter<AuditTestContext> writer = Writer(file.NewFactory(b => b.AddInterceptors(script).AddInterceptors(interceptors)), log, maxWaitingWrites: 0);
        using StuckSink sink = new(log);

        Task<AuditReceipt> first = Task.Run(() => writer.WriteAsync(TestEvents.Numbered(1), Token).AsTask());
        try
        {
            await sink.Entered.WaitAsync(Token);

            Assert.AreEqual(0, writer.InFlightWrites);
            Assert.AreEqual(0, connections.Open);
            AuditReceipt second = await writer.WriteAsync(TestEvents.Numbered(2), Token);
            Assert.AreEqual(warning == "a file that is not a database" ? AuditReceiptReason.StorageUnavailable : AuditReceiptReason.Retained, second.Reason);
            Assert.AreEqual(0, connections.Open);
        }
        finally
        {
            sink.Release();
        }

        _ = await first;
        if (warning == "a file that is not a database")
        {
            Assert.AreEqual(2103, Assert.ContainsSingle(log.Entries).Id.Id);
        }
    }

    private static CommandScript Held(TaskCompletionSource entered, TaskCompletionSource release) => new()
    {
        OnExecuting = async (text, token) =>
        {
            if (text.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase))
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }
        },
    };
}
