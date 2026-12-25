using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using HostDbContext = EccentricWare.Web3.Auditing.Tests.Documentation.DocSamples.HostDbContext;

namespace EccentricWare.Web3.Auditing.Tests.Documentation;

/// <summary>
/// The sample migration in docs/ef-writer.md is hand-written, so these tests tie it to the model: the SQL SQLite's migration generator
/// produces for it must build the same schema, object for object, as <c>EnsureCreated</c> builds from the model, and a writer must work on it.
/// <para>
/// Limit: SQLite's DDL has no column lengths (every string column is plain <c>TEXT</c>), so comparing SQLite DDL cannot see a wrong
/// <c>maxLength</c> or <c>fixedLength</c> in the sample. The names, nullability, key and index are checked; the lengths are not.
/// The lengths in the sample are copied by hand from the model, and the page says so.
/// </para>
/// </summary>
[TestClass]
public sealed class EfMigrationSampleTests
{
    private static DbContextOptions<HostDbContext> Options(string connectionString) => new DbContextOptionsBuilder<HostDbContext>().UseSqlite(connectionString).Options;

    private static string ConnectionStringFor(TempDirectory directory, string name) => new SqliteConnectionStringBuilder { DataSource = directory.Combine(name), Pooling = false }.ToString();

    private static void ApplyTheMigration(string connectionString, Func<EfMigrationSample.AddWeb3AuditEvents, IReadOnlyList<MigrationOperation>> operations)
    {
        using HostDbContext context = new(Options(connectionString));
        IMigrationsSqlGenerator generator = context.GetService<IMigrationsSqlGenerator>();
        IReadOnlyList<MigrationCommand> commands = generator.Generate(operations(new EfMigrationSample.AddWeb3AuditEvents()), context.GetService<IDesignTimeModel>().Model);
        Assert.IsNotEmpty(commands);
        using SqliteConnection connection = new(connectionString);
        connection.Open();
        foreach (MigrationCommand command in commands)
        {
            using SqliteCommand run = connection.CreateCommand();
            run.CommandText = command.CommandText;
            run.ExecuteNonQuery();
        }
    }

    // Every table and index, as SQLite stores its definition, with the whitespace collapsed.
    private static List<string> Objects(string connectionString)
    {
        using SqliteConnection connection = new(connectionString);
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT type || ' ' || name || ': ' || sql FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' ORDER BY type, name";
        using SqliteDataReader reader = command.ExecuteReader();
        List<string> objects = [];
        while (reader.Read())
        {
            objects.Add(System.Text.RegularExpressions.Regex.Replace(reader.GetString(0), @"\s+", " "));
        }

        return objects;
    }

    [TestMethod]
    public void TheMigrationSample_BuildsTheSameSqliteSchemaAsEnsureCreatedFromTheModel()
    {
        using TempDirectory directory = new();
        string migrated = ConnectionStringFor(directory, "migrated.db");
        string created = ConnectionStringFor(directory, "created.db");

        ApplyTheMigration(migrated, m => m.UpOperations);
        using (HostDbContext context = new(Options(created)))
        {
            context.Database.EnsureCreated();
        }

        // SQLite stores no lengths, so this equality does not prove the sample's maxLength and fixedLength values (see the class comment).
        List<string> expected = Objects(created);
        Assert.HasCount(2, expected, "the model has one table and one index");
        CollectionAssert.AreEqual(expected, Objects(migrated));
        SqliteConnection.ClearAllPools();
    }

    [TestMethod]
    public void TheMigrationSamplesDownMethod_DropsTheTableAndItsIndex()
    {
        using TempDirectory directory = new();
        string connectionString = ConnectionStringFor(directory, "down.db");
        ApplyTheMigration(connectionString, m => m.UpOperations);

        ApplyTheMigration(connectionString, m => m.DownOperations);

        Assert.IsEmpty(Objects(connectionString));
        SqliteConnection.ClearAllPools();
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AWriter_StoresAndCommitsAnEvent_OnADatabaseCreatedByTheMigrationSample()
    {
        using TempDirectory directory = new();
        string connectionString = ConnectionStringFor(directory, "writer.db");
        ApplyTheMigration(connectionString, m => m.UpOperations);
        EfAuditWriter<HostDbContext> writer = new(new MigratedFactory(connectionString), new EfAuditWriterOptions());
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason));
        SqliteConnection.ClearAllPools();
    }

    private sealed class MigratedFactory(string connectionString) : IDbContextFactory<HostDbContext>
    {
        public HostDbContext CreateDbContext() => new(Options(connectionString));
    }
}
