using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using HostDbContext = EccentricWare.Web3.Auditing.Tests.Documentation.DocSamples.HostDbContext;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// The operations <c>CreateWeb3AuditTable</c> and <c>DropWeb3AuditTable</c> add to a migration, without a database: that they describe
/// what the model describes, which providers and schema names they accept, and that a refused call adds nothing.
/// </summary>
[TestClass]
public sealed class EfMigrationBuilderTests
{
    private const string Sqlite = "Microsoft.EntityFrameworkCore.Sqlite";
    private const string Postgres = "Npgsql.EntityFrameworkCore.PostgreSQL";

    private static List<MigrationOperation> Create(string provider, string? schema = null)
    {
        MigrationBuilder builder = new(provider);
        Assert.AreSame(builder, builder.CreateWeb3AuditTable(schema));
        return builder.Operations;
    }

    // ---- the table ----

    private static string Describe(MigrationOperation operation) => operation switch
    {
        EnsureSchemaOperation ensure => $"schema {ensure.Name}",
        CreateTableOperation table => $"table {table.Schema}.{table.Name} key {table.PrimaryKey!.Name} {table.PrimaryKey.Schema}.{table.PrimaryKey.Table} ({string.Join(',', table.PrimaryKey.Columns)})"
            + $" checks {table.CheckConstraints.Count} uniques {table.UniqueConstraints.Count} foreign keys {table.ForeignKeys.Count} columns "
            + string.Join("; ", table.Columns.Select(Describe)),
        CreateIndexOperation index => $"index {index.Name} on {index.Schema}.{index.Table} ({string.Join(',', index.Columns)}) unique {index.IsUnique} descending {(index.IsDescending is null ? "none" : "set")} filter {index.Filter ?? "none"}",
        DropTableOperation drop => $"drop {drop.Schema}.{drop.Name}",
        _ => "unexpected " + operation.GetType().Name,
    };

    // Everything about a column that changes the table, apart from the collation, which is compared on its own.
    private static string Describe(AddColumnOperation column) =>
        $"{column.Name} {column.ClrType.Name} nullable {column.IsNullable} length {column.MaxLength} fixed {column.IsFixedLength == true} type {column.ColumnType ?? "default"}"
        + $" default {column.DefaultValue ?? column.DefaultValueSql ?? "none"} computed {column.ComputedColumnSql ?? "none"} unicode {column.IsUnicode?.ToString() ?? "default"}";

    // What EF Core itself would create for a context whose model holds the audit table only. The store type it states is left out: it
    // is what the provider derives from the CLR type and length, and the catalogue tests compare the result in the database.
    private static List<string> FromModel(DbContext context)
    {
        IReadOnlyList<MigrationOperation> operations = context.GetService<IMigrationsModelDiffer>()
            .GetDifferences(null, context.GetService<IDesignTimeModel>().Model.GetRelationalModel());
        foreach (AddColumnOperation column in operations.OfType<CreateTableOperation>().SelectMany(t => t.Columns))
        {
            column.ColumnType = null;
        }

        return [.. operations.Select(Describe)];
    }

    private static void AssertSameAsModel(List<string> model, IReadOnlyList<MigrationOperation> helper)
    {
        // The indexes are independent of each other, so their order is not part of the comparison.
        CollectionAssert.AreEquivalent(model, helper.Select(Describe).ToArray(), string.Join(Environment.NewLine, helper.Select(Describe)));
        Assert.AreEqual(model[0], Describe(helper[0]), "the schema or the table comes first");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void OnSqlite_TheOperationsAreThoseTheModelDescribes()
    {
        using HostDbContext context = new(new DbContextOptionsBuilder<HostDbContext>().UseSqlite("Data Source=unused.db").Options);
        List<string> model = FromModel(context);

        Assert.HasCount(3, model);
        AssertSameAsModel(model, Create(Sqlite));
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow(false)]
    [DataRow(true)]
    public void OnPostgreSql_TheOperationsAreThoseTheModelDescribes_AndOnlyThreeKeyColumnsHaveACollation(bool withSchema)
    {
        string? schema = null;
        DbContextOptionsBuilder<PostgresMigrationContext> options = new DbContextOptionsBuilder<PostgresMigrationContext>().UseNpgsql(o => o.SetPostgresVersion(AuditSqlScripts.PostgresMajor, 0));
        if (withSchema)
        {
            options.ReplaceService<IModelCustomizer, DefaultSchemaCustomizer>();
            schema = DefaultSchemaCustomizer.Schema;
        }

        using PostgresMigrationContext context = new(options.Options);

        IReadOnlyList<MigrationOperation> helper = Create(Postgres, schema);

        AssertSameAsModel(FromModel(context), helper);
        CreateTableOperation table = Assert.ContainsSingle(helper.OfType<CreateTableOperation>());
        CollectionAssert.AreEqual(
            new[] { "scope C", "event_id C", "operation_id C" },
            table.Columns.Where(c => c.Collation is not null).Select(c => $"{c.Name} {c.Collation}").ToArray());
    }

    [TestMethod]
    [Timeout(60_000)]
    public void OnSqlite_NoColumnHasACollation_BecauseSqliteHasNoCollationC() =>
        Assert.IsEmpty(Create(Sqlite).OfType<CreateTableOperation>().Single().Columns.Where(c => c.Collation is not null).ToArray());

    [TestMethod]
    [Timeout(60_000)]
    [DataRow(Sqlite, null)]
    [DataRow(Postgres, null)]
    [DataRow(Postgres, "audit")]
    public void TheHelperAddsNoRawSql_AndNothingThatIsNotOneOfTheExpectedOperations(string provider, string? schema)
    {
        MigrationBuilder builder = new(provider);
        builder.CreateWeb3AuditTable(schema);
        builder.DropWeb3AuditTable(schema);

        // A SqlOperation would need the schema delimited by the package: there is none, and this test is what says so.
        Type[] expected = schema is null
            ? [typeof(CreateTableOperation), typeof(CreateIndexOperation), typeof(CreateIndexOperation), typeof(DropTableOperation)]
            : [typeof(EnsureSchemaOperation), typeof(CreateTableOperation), typeof(CreateIndexOperation), typeof(CreateIndexOperation), typeof(DropTableOperation)];
        CollectionAssert.AreEqual(expected, builder.Operations.Select(o => o.GetType()).ToArray());
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow(Sqlite, null)]
    [DataRow(Postgres, null)]
    [DataRow(Postgres, "audit")]
    public void Drop_DropsOnlyTheAuditTable_InTheGivenSchema_AndIsMarkedDestructive(string provider, string? schema)
    {
        MigrationBuilder builder = new(provider);

        Assert.AreSame(builder, builder.DropWeb3AuditTable(schema));

        DropTableOperation drop = Assert.IsInstanceOfType<DropTableOperation>(Assert.ContainsSingle(builder.Operations));
        Assert.AreEqual(("web3_audit_events", schema), (drop.Name, drop.Schema));
        Assert.IsTrue(drop.IsDestructiveChange);
    }

    // ---- the provider ----

    [TestMethod]
    [Timeout(60_000)]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("Microsoft.EntityFrameworkCore.SqlServer")]
    [DataRow("Pomelo.EntityFrameworkCore.MySql")]
    [DataRow("Test.NotSqlite")]
    [DataRow("microsoft.entityframeworkcore.sqlite")]
    [DataRow("npgsql.entityframeworkcore.postgresql")]
    [DataRow("Microsoft.EntityFrameworkCore.Sqlite.Core")]
    [DataRow("Npgsql.EntityFrameworkCore.PostgreSQL.Fork")]
    [DataRow("Npgsql")]
    [DataRow("Sqlite")]
    public void AnyOtherProvider_OrNone_IsRefused_AndNothingIsAdded(string? provider)
    {
        foreach (string? schema in new[] { null, "audit", "Not Valid" })
        {
            MigrationBuilder builder = new(provider);

            Assert.ThrowsExactly<NotSupportedException>(() => builder.CreateWeb3AuditTable(schema));
            Assert.ThrowsExactly<NotSupportedException>(() => builder.DropWeb3AuditTable(schema));
            Assert.IsEmpty(builder.Operations);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ANullBuilder_IsRejected()
    {
        Assert.AreEqual("migrationBuilder", Assert.ThrowsExactly<ArgumentNullException>(() => Web3AuditMigrationBuilderExtensions.CreateWeb3AuditTable(null!)).ParamName);
        Assert.AreEqual("migrationBuilder", Assert.ThrowsExactly<ArgumentNullException>(() => Web3AuditMigrationBuilderExtensions.DropWeb3AuditTable(null!, "audit")).ParamName);
    }

    // ---- the schema ----

    private const string Sixty = "abcdefghijklmnopqrstuvwxyz_0123456789_abcdefghijklmnopqrstuv";

    [TestMethod]
    [Timeout(60_000)]
    [DataRow("a")]
    [DataRow("z")]
    [DataRow("_")]
    [DataRow("_1")]
    [DataRow("a0")]
    [DataRow("z9")]
    [DataRow("public")]
    [DataRow("order")]
    [DataRow(Sixty + "xyz")]
    public void AValidSchemaName_IsPassedToEveryOperation(string schema)
    {
        Assert.AreEqual(60, Sixty.Length, "the boundary rows are 63 and 64 characters");
        Assert.IsLessThanOrEqualTo(63, schema.Length);
        MigrationBuilder builder = new(Postgres);

        builder.CreateWeb3AuditTable(schema);
        builder.DropWeb3AuditTable(schema);

        Assert.AreEqual(schema, Assert.ContainsSingle(builder.Operations.OfType<EnsureSchemaOperation>()).Name);
        CreateTableOperation table = Assert.ContainsSingle(builder.Operations.OfType<CreateTableOperation>());
        Assert.AreEqual((schema, schema), (table.Schema, table.PrimaryKey!.Schema));
        Assert.IsTrue(table.Columns.All(c => c.Schema == schema));
        CollectionAssert.AreEqual(new[] { schema, schema }, builder.Operations.OfType<CreateIndexOperation>().Select(i => i.Schema).ToArray());
        Assert.AreEqual(schema, Assert.ContainsSingle(builder.Operations.OfType<DropTableOperation>()).Schema);
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow("")]
    [DataRow(" ")]
    [DataRow("1a")]
    [DataRow("9")]
    [DataRow("A")]
    [DataRow("aUdit")]
    [DataRow("a-b")]
    [DataRow("a b")]
    [DataRow("a.b")]
    [DataRow("a$")]
    [DataRow("a`")]
    [DataRow("a{")]
    [DataRow("a/")]
    [DataRow("a:")]
    [DataRow("a\"")]
    [DataRow("a\"; DROP TABLE web3_audit_events; --")]
    [DataRow("a'")]
    [DataRow("a;")]
    [DataRow("a]")]
    [DataRow("audit\n")]
    [DataRow("\naudit")]
    [DataRow("audit\0")]
    [DataRow("\u00e9")]
    [DataRow("a\u00e9")]
    [DataRow("\uff41")]
    [DataRow("a\u0661")]
    [DataRow(Sixty + "wxyz")]
    public void AnInvalidSchemaName_IsRefusedBeforeAnythingIsAdded_AndIsNotEchoed(string schema)
    {
        foreach (string provider in new[] { Postgres, Sqlite })
        {
            MigrationBuilder builder = new(provider);

            foreach (Action call in new Action[] { () => builder.CreateWeb3AuditTable(schema), () => builder.DropWeb3AuditTable(schema) })
            {
                ArgumentException error = Assert.ThrowsExactly<ArgumentException>(call);
                Assert.AreEqual("schema", error.ParamName);
                Assert.StartsWith("A schema name is 1 to 63", error.Message);
                if (schema.Length > 2)
                {
                    Assert.DoesNotContain(schema, error.Message);
                }
            }

            Assert.IsEmpty(builder.Operations);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow("audit")]
    [DataRow("public")]
    [DataRow("main")]
    public void Sqlite_HasNoSchemas_SoAnyNameIsRefused_AndNothingIsAdded(string schema)
    {
        MigrationBuilder builder = new(Sqlite);

        ArgumentException created = Assert.ThrowsExactly<ArgumentException>(() => builder.CreateWeb3AuditTable(schema));
        ArgumentException dropped = Assert.ThrowsExactly<ArgumentException>(() => builder.DropWeb3AuditTable(schema));

        Assert.AreEqual(("schema", "schema"), (created.ParamName, dropped.ParamName));
        Assert.StartsWith("SQLite has no schemas", created.Message);
        Assert.IsEmpty(builder.Operations);
    }
}
