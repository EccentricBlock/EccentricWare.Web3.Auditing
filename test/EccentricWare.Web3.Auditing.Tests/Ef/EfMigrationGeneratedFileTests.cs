using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations.Design;
using Microsoft.EntityFrameworkCore.Sqlite.Design.Internal;
using Microsoft.Extensions.DependencyInjection;
using Npgsql.EntityFrameworkCore.PostgreSQL.Design.Internal;
using AuditSchemaDbContext = EccentricWare.Web3.Auditing.Tests.Documentation.EfMigrationSample.AuditSchemaDbContext;
using HostDbContext = EccentricWare.Web3.Auditing.Tests.Documentation.DocSamples.HostDbContext;

#pragma warning disable EF1001 // The providers' design-time services are public types in Internal namespaces; only tests use them.

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// The checked-in files that are written from code: the SQL scripts under <c>docs/sql</c> (from the package's migration helper through
/// each provider's SQL generator) and the model snapshots of the migration tests (from each context's model, as
/// <c>dotnet ef migrations add</c> writes them). Each is compared byte for byte; <c>AUDITING_UPDATE_GENERATED=1</c> writes them instead.
/// </summary>
[TestClass]
public sealed class EfMigrationGeneratedFileTests
{
    private const string SnapshotFolder = "test/EccentricWare.Web3.Auditing.Tests/Ef/Snapshots/";

    private static string Snapshot(DbContext context, IDesignTimeServices providerServices)
    {
        ServiceCollection services = new();
        services.AddEntityFrameworkDesignTimeServices();
        services.AddDbContextDesignTimeServices(context);
        providerServices.ConfigureDesignTimeServices(services);
        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();
        IMigrationsCodeGenerator generator = scope.ServiceProvider.GetServices<IMigrationsCodeGenerator>().Single();
        Type contextType = context.GetType();
        return generator.GenerateSnapshot(
            "EccentricWare.Web3.Auditing.Tests.Ef.Snapshots",
            contextType,
            contextType.Name + "ModelSnapshot",
            context.GetService<IDesignTimeModel>().Model).ReplaceLineEndings("\n");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheSqliteScript_IsExactlyWhatTheHelperGenerates() =>
        AuditSqlScripts.CompareOrUpdate(AuditSqlScripts.SqlitePath, AuditSqlScripts.Sqlite());

    [TestMethod]
    [Timeout(60_000)]
    public void ThePostgresScript_IsExactlyWhatTheHelperGenerates() =>
        AuditSqlScripts.CompareOrUpdate(AuditSqlScripts.PostgresPath, AuditSqlScripts.Postgres());

    [TestMethod]
    [Timeout(60_000)]
    [DataRow(AuditSqlScripts.SqlitePath)]
    [DataRow(AuditSqlScripts.PostgresPath)]
    public void AScript_CreatesOnly_NothingConditionally_AndDropsGrantsOrChangesNothing(string path)
    {
        string script = AuditSqlScripts.Read(path);
        string[] statements = [.. script.Split('\n').Where(l => !l.StartsWith("--", StringComparison.Ordinal))];
        string sql = string.Join(' ', statements);

        foreach (string forbidden in new[] { "IF NOT EXISTS", "IF EXISTS", "OR REPLACE", "DROP", "ALTER", "GRANT", "REVOKE", "ROLE", "EXTENSION", "CREATE SCHEMA", "search_path", "CASCADE", "BEGIN", "COMMIT", "UNLOGGED", "INSERT" })
        {
            Assert.DoesNotContain(forbidden, sql, StringComparison.OrdinalIgnoreCase, $"{path} contains {forbidden}");
        }

        Assert.AreEqual(3, statements.Count(l => l.StartsWith("CREATE ", StringComparison.Ordinal)), "one table and two indexes");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheSqliteScript_ThatFailsAtItsLastStatement_LeavesNoTableBehind()
    {
        using TempDirectory directory = new();
        string connectionString = new SqliteConnectionStringBuilder { DataSource = directory.Combine("twice.db"), Pooling = false }.ToString();
        // An index of the script's last name already exists, on another table, so everything before the last statement succeeds.
        AuditSqlScripts.ApplyToSqlite(connectionString, "CREATE TABLE other (x TEXT); CREATE INDEX ix_web3_audit_events_scope_observed_event ON other (x)");

        SqliteException error = Assert.ThrowsExactly<SqliteException>(() => AuditSqlScripts.ApplyToSqlite(connectionString, AuditSqlScripts.Read(AuditSqlScripts.SqlitePath)));

        Assert.Contains("already exists", error.Message);
        using SqliteConnection connection = new(connectionString);
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE tbl_name = 'web3_audit_events'";
        Assert.AreEqual(0L, command.ExecuteScalar(), "the transaction took the table and its first index back");
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow("1", null, true)]
    [DataRow("1", "true", false)]
    [DataRow(null, null, false)]
    public void CheckedInFiles_AreRewrittenOnlyOnRequest_AndNeverOnACiRunner(string? update, string? githubActions, bool rewrites) =>
        Assert.AreEqual(rewrites, AuditSqlScripts.Rewrites(update, githubActions));

    [TestMethod]
    [Timeout(60_000)]
    public void TheHostSnapshot_IsExactlyWhatTheToolingWritesFromTheModel()
    {
        using HostDbContext context = new(new DbContextOptionsBuilder<HostDbContext>().UseSqlite("Data Source=unused.db").Options);
        AuditSqlScripts.CompareOrUpdate(SnapshotFolder + "HostDbContextModelSnapshot.cs", Snapshot(context, new SqliteDesignTimeServices()));
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ThePostgresSnapshot_IsExactlyWhatTheToolingWritesFromTheModel()
    {
        using PostgresMigrationContext context = new(new DbContextOptionsBuilder<PostgresMigrationContext>().UseNpgsql(o => o.SetPostgresVersion(AuditSqlScripts.PostgresMajor, 0)).Options);
        AuditSqlScripts.CompareOrUpdate(SnapshotFolder + "PostgresMigrationContextModelSnapshot.cs", Snapshot(context, new NpgsqlDesignTimeServices()));
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheSchemaHostSnapshot_IsExactlyWhatTheToolingWritesFromTheModel()
    {
        using AuditSchemaDbContext context = new(new DbContextOptionsBuilder<AuditSchemaDbContext>().UseNpgsql(o => o.SetPostgresVersion(AuditSqlScripts.PostgresMajor, 0)).Options);
        AuditSqlScripts.CompareOrUpdate(SnapshotFolder + "AuditSchemaDbContextModelSnapshot.cs", Snapshot(context, new NpgsqlDesignTimeServices()));
    }
}
