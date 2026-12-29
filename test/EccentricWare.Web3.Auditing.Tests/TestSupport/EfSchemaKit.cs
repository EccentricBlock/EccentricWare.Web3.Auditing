using System.Text;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>A PostgreSQL host's context for the migration tests: the audit table only. Its migration and snapshot are beside the tests.</summary>
internal sealed class PostgresMigrationContext(DbContextOptions<PostgresMigrationContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.AddWeb3Auditing();
    }
}

/// <summary>A PostgreSQL host whose model puts its tables in a schema chosen at run time with <c>HasDefaultSchema</c>.</summary>
internal sealed class SchemaContext(DbContextOptions<SchemaContext> options, string? schema) : DbContext(options)
{
    private readonly string? _schema = schema;

    public static SchemaContext Create(string connectionString, string? schema) => new(
        new DbContextOptionsBuilder<SchemaContext>().UseNpgsql(connectionString).ReplaceService<IModelCacheKeyFactory, PerSchema>().Options,
        schema);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.HasDefaultSchema(_schema);
        modelBuilder.AddWeb3Auditing();
    }

    // EF Core caches one model per context type unless it is told that the schema makes another model.
    private sealed class PerSchema : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => (context.GetType(), ((SchemaContext)context)._schema, designTime);
    }
}

/// <summary>One more way a host maps the audit entity, applied after <c>AddWeb3Auditing</c>.</summary>
internal interface IAuditMapping
{
    static abstract void Map(EntityTypeBuilder<Web3AuditRecord> record);
}

/// <summary>A scope column declared as bytes by its provider type alone, so that no converter shows on the property itself.</summary>
internal sealed class ScopeAsBytes : IAuditMapping
{
    public static void Map(EntityTypeBuilder<Web3AuditRecord> record) => record.Property(r => r.Scope).HasConversion<byte[]>();
}

/// <summary>
/// A context type for each <see cref="IAuditMapping"/>, so that a test needs no <c>ReplaceService</c>: each replaced service costs EF
/// Core an internal service provider, and it refuses to build more than twenty in a process.
/// </summary>
internal sealed class MappedContext<TMapping>(DbContextOptions<MappedContext<TMapping>> options) : DbContext(options)
    where TMapping : IAuditMapping
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.AddWeb3Auditing();
        TMapping.Map(modelBuilder.Entity<Web3AuditRecord>());
    }
}

internal sealed class MappedFactory<TMapping>(Action<DbContextOptionsBuilder<MappedContext<TMapping>>> provider) : IDbContextFactory<MappedContext<TMapping>>
    where TMapping : IAuditMapping
{
    public MappedContext<TMapping> CreateDbContext()
    {
        DbContextOptionsBuilder<MappedContext<TMapping>> builder = new();
        provider(builder);
        return new(builder.Options);
    }
}

/// <summary>
/// Changes a host's model after its own <c>OnModelCreating</c>, without another context type, so the change is a change to the model
/// only: the migrations and the snapshot stay. Use with <c>ReplaceService</c>.
/// </summary>
internal sealed class ExtraIndexCustomizer(ModelCustomizerDependencies dependencies) : RelationalModelCustomizer(dependencies)
{
    public override void Customize(ModelBuilder modelBuilder, DbContext context)
    {
        base.Customize(modelBuilder, context);
        modelBuilder.Entity<Web3AuditRecord>().HasIndex(nameof(Web3AuditRecord.Producer));
    }
}

/// <summary>Puts every table of a context into the schema <see cref="Schema"/> with <c>HasDefaultSchema</c>.</summary>
internal sealed class DefaultSchemaCustomizer(ModelCustomizerDependencies dependencies) : RelationalModelCustomizer(dependencies)
{
    internal const string Schema = "host_default";

    public override void Customize(ModelBuilder modelBuilder, DbContext context)
    {
        base.Customize(modelBuilder, context);
        modelBuilder.HasDefaultSchema(Schema);
    }
}

/// <summary>Writes the SQL scripts under <c>docs/sql</c> from the package's helper, and applies SQL to a database.</summary>
internal static class AuditSqlScripts
{
    /// <summary>The PostgreSQL major version the Npgsql generator is told to assume, so that its output does not depend on a server.</summary>
    internal const int PostgresMajor = 18;

    /// <summary>Set to 1 to write the scripts and the model snapshots from the code instead of comparing them.</summary>
    internal const string UpdateVariable = "AUDITING_UPDATE_GENERATED";

    internal const string SqlitePath = "docs/sql/sqlite/web3_audit_events.v1.sql";
    internal const string PostgresPath = "docs/sql/postgresql/web3_audit_events.v1.sql";

    public static string Sqlite()
    {
        using AuditTestContext context = new(new DbContextOptionsBuilder<AuditTestContext>().UseSqlite("Data Source=unused.db").Options);
        return Generate(context, "SQLite");
    }

    public static string Postgres()
    {
        DbContextOptions<PostgresMigrationContext> options = new DbContextOptionsBuilder<PostgresMigrationContext>()
            .UseNpgsql(npgsql => npgsql.SetPostgresVersion(PostgresMajor, 0))
            .Options;
        using PostgresMigrationContext context = new(options);
        return Generate(context, "PostgreSQL " + PostgresMajor);
    }

    /// <summary>The SQL a context's own provider generates for the operations, as one text with LF line endings.</summary>
    public static string Sql(DbContext context, IReadOnlyList<Microsoft.EntityFrameworkCore.Migrations.Operations.MigrationOperation> operations)
    {
        IReadOnlyList<MigrationCommand> commands = context.GetService<IMigrationsSqlGenerator>().Generate(operations);
        return string.Join("\n", commands.Select(c => c.CommandText.ReplaceLineEndings("\n").Trim('\n') + "\n"));
    }

    private static string Generate(DbContext context, string target)
    {
        MigrationBuilder builder = new(context.Database.ProviderName);
        builder.CreateWeb3AuditTable();
        StringBuilder script = new();
        script.Append("-- The audit table web3_audit_events, baseline v1, for ").Append(target).Append(".\n");
        script.Append("-- Written from the package's migration helper: do not edit. Run it once, in one transaction, on a database without the table.\n");
        script.Append("-- For a host that does not use EF Core migrations. See docs/migrations.md in the repository.\n\n");
        script.Append(Sql(context, builder.Operations));
        return script.ToString();
    }

    /// <summary>A checked-in file of the repository, or with <see cref="UpdateVariable"/> set, the generated text written over it.</summary>
    public static void CompareOrUpdate(string relativePath, string generated)
    {
        string path = Path.Combine(BuildInputPaths.Root, relativePath);
        if (Rewrites(Environment.GetEnvironmentVariable(UpdateVariable), Environment.GetEnvironmentVariable("GITHUB_ACTIONS")))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, Encoding.UTF8.GetBytes(generated));
            Assert.Inconclusive($"{relativePath} was written. Run again without {UpdateVariable} to compare.");
        }

        Assert.IsTrue(File.Exists(path), relativePath + " is missing");
        CollectionAssert.AreEqual(
            Encoding.UTF8.GetBytes(generated),
            File.ReadAllBytes(path),
            $"{relativePath} differs from what the code generates. Run the test once with {UpdateVariable}=1, then review the difference.{Environment.NewLine}{generated}");
    }

    /// <summary>Whether drift is written over the checked-in file. Never on a CI runner, where it must fail.</summary>
    public static bool Rewrites(string? update, string? githubActions) =>
        string.Equals(update, "1", StringComparison.Ordinal) && !string.Equals(githubActions, "true", StringComparison.Ordinal);

    public static string Read(string relativePath) => File.ReadAllText(Path.Combine(BuildInputPaths.Root, relativePath));

    /// <summary>Runs a script in one transaction, as the scripts ask.</summary>
    public static void ApplyToSqlite(string connectionString, string sql)
    {
        using SqliteConnection connection = new(connectionString);
        connection.Open();
        using SqliteTransaction transaction = connection.BeginTransaction();
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    /// <summary>Runs a script in one transaction, as the scripts ask.</summary>
    public static async Task ApplyToPostgresAsync(string connectionString, string sql, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using NpgsqlCommand command = new(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}

/// <summary>What a database's own catalogue says about the audit table, as lines that two databases can be compared by.</summary>
internal static class AuditCatalogue
{
    /// <summary>
    /// SQLite's columns, in order, and every index with its columns, their collation and direction. SQLite's catalogue holds no column
    /// length, so the lengths are compared on the migration operations and on PostgreSQL.
    /// </summary>
    public static List<string> Sqlite(string connectionString)
    {
        using SqliteConnection connection = new(connectionString);
        connection.Open();
        List<string> lines = [.. Rows(connection, "SELECT 'column', name, type, \"notnull\", pk, hidden, dflt_value FROM pragma_table_xinfo('web3_audit_events') ORDER BY cid")];
        lines.AddRange(Rows(
            connection,
            """
            SELECT 'index', l.name, l."unique", l.origin, l.partial, x.seqno, x.name, x.coll, x."desc"
            FROM pragma_index_list('web3_audit_events') AS l, pragma_index_xinfo(l.name) AS x
            WHERE x.key = 1 ORDER BY l.name, x.seqno
            """));
        return lines;
    }

    private static List<string> Rows(SqliteConnection connection, string sql)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        using SqliteDataReader reader = command.ExecuteReader();
        List<string> rows = [];
        while (reader.Read())
        {
            object[] values = new object[reader.FieldCount];
            reader.GetValues(values);
            rows.Add(string.Join(" | ", values.Select(v => v is DBNull ? "NULL" : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture))));
        }

        return rows;
    }

    /// <summary>
    /// PostgreSQL's tables of that name in every schema (with their persistence), their columns in order with type, length, nullability,
    /// collation and default, every index with its key columns in order, their collation and options, its included columns and
    /// predicate, and every constraint that is not a not-null constraint.
    /// </summary>
    public static async Task<List<string>> PostgresAsync(PostgresScope pg, CancellationToken cancellationToken)
    {
        List<string> lines = [];
        lines.AddRange(await pg.QueryAsync(
            """
            SELECT 'table', n.nspname, c.relpersistence FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relname = 'web3_audit_events' AND c.relkind IN ('r', 'p') ORDER BY n.nspname
            """,
            cancellationToken));
        lines.AddRange(await pg.QueryAsync(
            """
            SELECT 'column', table_schema, column_name, data_type, character_maximum_length, is_nullable, collation_name, column_default
            FROM information_schema.columns WHERE table_name = 'web3_audit_events' ORDER BY table_schema, ordinal_position
            """,
            cancellationToken));
        lines.AddRange(await pg.QueryAsync(
            """
            SELECT 'index', n.nspname, i.relname, x.indisprimary, x.indisunique, x.indisvalid, x.indnkeyatts, x.indnatts, pg_get_expr(x.indpred, x.indrelid),
              (SELECT string_agg(a.attname || ':' || coalesce(l.collname, '-') || ':' || coalesce(x.indoption[k.position - 1]::text, 'include'), ',' ORDER BY k.position)
               FROM unnest(x.indkey) WITH ORDINALITY AS k(attnum, position)
               JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = k.attnum
               LEFT JOIN pg_collation l ON l.oid = x.indcollation[k.position - 1])
            FROM pg_index x
            JOIN pg_class i ON i.oid = x.indexrelid
            JOIN pg_class t ON t.oid = x.indrelid
            JOIN pg_namespace n ON n.oid = t.relnamespace
            WHERE t.relname = 'web3_audit_events' ORDER BY n.nspname, i.relname
            """,
            cancellationToken));
        lines.AddRange(await pg.QueryAsync(
            """
            SELECT 'constraint', n.nspname, k.conname, k.contype FROM pg_constraint k
            JOIN pg_class t ON t.oid = k.conrelid
            JOIN pg_namespace n ON n.oid = t.relnamespace
            WHERE t.relname = 'web3_audit_events' AND k.contype <> 'n' ORDER BY n.nspname, k.conname
            """,
            cancellationToken));
        return lines;
    }

    /// <summary>
    /// The PostgreSQL table as this version defines it, in <paramref name="schema"/>. <paramref name="keyCollation"/> is the collation
    /// of the three key columns: <c>C</c> from the helper, none from the model alone.
    /// </summary>
    public static List<string> ExpectedPostgres(string schema = "public", string? keyCollation = "C")
    {
        string column = keyCollation ?? "NULL";
        string index = keyCollation ?? "default";
        string Column(string name, string type, string length, string nullable, string collation = "NULL") =>
            $"column | {schema} | {name} | {type} | {length} | {nullable} | {collation} | NULL";
        const string Text = "character varying";
        return
        [
            $"table | {schema} | p",
            Column("scope", Text, "64", "NO", column),
            Column("event_id", Text, "64", "NO", column),
            Column("producer", Text, "64", "NO"),
            Column("operation_id", Text, "64", "NO", column),
            Column("item_ordinal", "integer", "NULL", "NO"),
            Column("attempt_id", Text, "64", "NO"),
            Column("kind", Text, "16", "NO"),
            Column("observed_at_ms", "bigint", "NULL", "NO"),
            Column("parent_event_id", Text, "64", "YES"),
            Column("disposition", Text, "16", "YES"),
            Column("outcome", Text, "16", "YES"),
            Column("action_withheld", "boolean", "NULL", "NO"),
            Column("content_fingerprint", "character", "16", "NO"),
            Column("schema_version", "integer", "NULL", "NO"),
            Column("record", "text", "NULL", "NO"),
            $"index | {schema} | ix_web3_audit_events_scope_observed_event | False | False | True | 3 | 3 | NULL | scope:{index}:0,observed_at_ms:-:0,event_id:{index}:0",
            $"index | {schema} | ix_web3_audit_events_scope_operation_item_event | False | False | True | 4 | 4 | NULL | scope:{index}:0,operation_id:{index}:0,item_ordinal:-:0,event_id:{index}:0",
            $"index | {schema} | pk_web3_audit_events | True | True | True | 2 | 2 | NULL | scope:{index}:0,event_id:{index}:0",
            $"constraint | {schema} | pk_web3_audit_events | p",
        ];
    }
}
