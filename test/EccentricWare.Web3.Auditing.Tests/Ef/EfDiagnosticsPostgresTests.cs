using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// The diagnostics against PostgreSQL, whose errors can carry stored values: a unique violation puts the key values in
/// <see cref="PostgresException.Detail"/> when the connection asks for error detail.
/// </summary>
[TestClass]
[TestCategory("Postgres")]
public sealed class EfDiagnosticsPostgresTests
{
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Token => TestContext.CancellationToken;

    // Keeps the exception of each failed save, to show what the writer had in its hands.
    private sealed class SaveFailures : SaveChangesInterceptor
    {
        public List<Exception> Caught { get; } = [];

        public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            Caught.Add(eventData.Exception);
            return Task.CompletedTask;
        }
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task AfterARealUniqueViolation_NoEntryOfTheWriter_CarriesAKeyValueFromTheErrorsDetail()
    {
        await using PostgresScope pg = await PostgresFixture.Durable.ScopeAsync(GetType(), Token);
        string connectionString = new NpgsqlConnectionStringBuilder(pg.ConnectionString) { IncludeErrorDetail = true }.ConnectionString;
        SaveFailures failures = new();
        TestContextFactory factory = PostgresScope.NewFactory(connectionString, b => b.AddInterceptors(failures).EnableSensitiveDataLogging());
        CapturingLogger log = new();
        EfAuditWriter<AuditTestContext> writer = new(factory, new EfAuditWriterOptions { Logger = log });
        Web3AuditEvent entry = TestEvents.Decision("canary-event-7f3a", pg.Scope);
        Assert.AreEqual(AuditReceiptStatus.Accepted, (await writer.WriteAsync(entry, Token)).Status);

        // The same key again, and no context for the resolution read, so that the receipt is UNKNOWN and is logged.
        int created = factory.Creates;
        factory.FailCreate = number => number == created + 2 ? new TimeoutException("injected") : null;
        AuditReceipt receipt = await writer.WriteAsync(entry, Token);

        Assert.AreEqual(AuditReceiptStatus.Unknown, receipt.Status);
        PostgresException violation = (PostgresException)Assert.ContainsSingle(failures.Caught).InnerException!;
        Assert.AreEqual("23505", violation.SqlState);
        Assert.Contains(pg.Scope, violation.Detail!, "the error the writer caught holds the key values, or this test proves nothing");
        Assert.Contains("canary-event-7f3a", violation.Detail!);

        CapturedEntry unknown = Assert.ContainsSingle(log.Entries.Where(e => e.Id.Id == 2100).ToList());
        Assert.AreEqual("PostgresException", unknown["ExceptionType"]);
        Assert.AreEqual("23505", unknown["SqlState"]);
        Assert.HasCount(2, log.Entries, "and the first write's unverified durability");
        foreach (CapturedEntry logged in log.Entries)
        {
            DiagnosticAssertions.CarriesNothing(logged, pg.Scope, "canary-event", "Key (", "duplicate key", "Host=", "Username=", connectionString);
        }
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task ADatabaseThatDoesNotExist_IsOneStorageWarning_WithItsSqlState_AndNothingOfTheServer()
    {
        await using PostgresScope pg = await PostgresFixture.Durable.EmptyScopeAsync(Token);
        string connectionString = new NpgsqlConnectionStringBuilder(pg.ConnectionString) { Database = "canary_no_such_database", Pooling = false }.ConnectionString;
        CapturingLogger log = new();
        EfAuditWriter<AuditTestContext> writer = new(PostgresScope.NewFactory(connectionString), new EfAuditWriterOptions { Logger = log });

        for (int i = 0; i < 3; i++)
        {
            AuditReceipt receipt = await writer.WriteAsync(TestEvents.Decision("canary-event-7f3a", pg.Scope), Token);
            Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable), (receipt.Status, receipt.Reason));
        }

        CapturedEntry entry = Assert.ContainsSingle(log.Entries);
        Assert.AreEqual(2103, entry.Id.Id);
        Assert.AreEqual("PostgresException", entry["ExceptionType"]);
        Assert.AreEqual("3D000", entry["SqlState"]);
        DiagnosticAssertions.CarriesNothing(entry, pg.Scope, "canary", "does not exist", "Host=", "Username=", connectionString);
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task ARowOfAnotherScopeThatPostgresMatched_IsAnIntegrityWarning_NamingItsProvider()
    {
        PostgresScope pg = await PostgresFixture.Durable.EmptyScopeAsync(Token);
        await using PostgresReadHost host = new(pg, pg.ConnectionString);
        await host.ExecuteAsync("CREATE COLLATION audit_loose (provider = icu, locale = 'und-u-ks-level1', deterministic = false)", Token);
        string script = AuditSqlScripts.Read(AuditSqlScripts.PostgresPath).Replace("COLLATE \"C\"", "COLLATE audit_loose", StringComparison.Ordinal);
        await AuditSqlScripts.ApplyToPostgresAsync(pg.ConnectionString, script, Token);
        await host.SeedAsync([ReadEvents.Decision(pg.Scope + "-canary", "evt-1", at: 1)], Token);
        CapturingLogger log = new();

        // A clock that stands still, so that no slow read is logged beside it.
        EfAuditReader<AuditTestContext> reader = new(host.NewFactory(), new EfAuditReaderOptions { Logger = log, TimeProvider = new ManualClock(DateTimeOffset.UnixEpoch) });

        using (AuditRowPage page = await reader.ReadRowAsync(pg.Scope + "-CANARY", "evt-1", Token))
        {
            Assert.AreEqual(AuditReadStatus.IntegrityViolation, page.Status);
        }

        CapturedEntry entry = Assert.ContainsSingle(log.Entries);
        Assert.AreEqual(3001, entry.Id.Id);
        Assert.AreEqual("Point", entry["Query"]);
        Assert.AreEqual("Npgsql.EntityFrameworkCore.PostgreSQL", entry["ProviderName"]);
        DiagnosticAssertions.CarriesNothing(entry, pg.Scope, "canary", "CANARY", "evt-1", "Host=", "Username=", pg.ConnectionString);
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task AReadOfAMissingTable_IsLoggedWithItsSqlState_AndNothingOfTheServer()
    {
        await using PostgresScope pg = await PostgresFixture.Durable.EmptyScopeAsync(Token);
        CapturingLogger log = new();

        // A clock that stands still, so that no slow read is logged beside it.
        EfAuditReader<AuditTestContext> reader = new(pg.NewFactory(), new EfAuditReaderOptions { Logger = log, TimeProvider = new ManualClock(DateTimeOffset.UnixEpoch) });

        using (AuditRowPage page = await reader.ReadRowAsync(pg.Scope, "evt-1", Token))
        {
            Assert.AreEqual(AuditReadStatus.StorageUnavailable, page.Status);
        }

        CapturedEntry entry = Assert.ContainsSingle(log.Entries);
        Assert.AreEqual("PostgresException", entry["ExceptionType"]);
        Assert.AreEqual("42P01", entry["SqlState"]);
        DiagnosticAssertions.CarriesNothing(entry, pg.Scope, "does not exist", "Host=", "Username=", pg.ConnectionString);
    }
}
