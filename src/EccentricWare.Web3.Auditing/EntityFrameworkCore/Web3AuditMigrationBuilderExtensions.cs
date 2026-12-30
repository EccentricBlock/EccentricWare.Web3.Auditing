using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore.Migrations;
using Table = EccentricWare.Web3.Auditing.EntityFrameworkCore.Web3AuditRecordConfiguration;

namespace EccentricWare.Web3.Auditing.EntityFrameworkCore;

/// <summary>Creates and drops the audit table from a host's own migration.</summary>
/// <remarks>
/// <para>
/// The host keeps its <c>DbContext</c>, its model (<see cref="Web3AuditModelBuilderExtensions.AddWeb3Auditing"/>) and its migration
/// history. It lets <c>dotnet ef migrations add</c> write the migration and the model snapshot, then replaces the scaffolded table and
/// index operations in <c>Up</c> and <c>Down</c> with these calls. The package applies no migration.
/// </para>
/// <para>
/// SQLite and PostgreSQL are supported, recognised by the exact provider name (<see cref="MigrationBuilder.ActiveProvider"/>). Any
/// other provider, or none, is refused: keep the scaffolded operations there.
/// </para>
/// </remarks>
public static class Web3AuditMigrationBuilderExtensions
{
    private const string SqliteProviderName = "Microsoft.EntityFrameworkCore.Sqlite";
    private const string PostgreSqlProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";

    // PostgreSQL's identifier limit: a longer name is silently cut.
    private const int MaxSchemaLength = 63;

    /// <summary>
    /// Adds the operations that create <c>web3_audit_events</c> with its primary key and its two indexes. They describe the table that
    /// <see cref="Web3AuditModelBuilderExtensions.AddWeb3Auditing"/> maps. The table, column, key and index names are fixed, so a naming
    /// rule that a host applies to its whole model does not reach them. No column type is stated: EF Core takes each column's type from
    /// the model of the migration where the table and column names match, so a conversion or column type that a host sets for its whole
    /// model changes the table. Check the SQL that the migration generates. On PostgreSQL the columns <c>scope</c>, <c>event_id</c> and
    /// <c>operation_id</c> are also given <c>COLLATE "C"</c>, which the model does not carry. This is the baseline definition of version
    /// 0.1.0. A migration that a host has applied must not change with the package, so a later change of the table is meant to come as a
    /// separate step.
    /// </summary>
    /// <param name="migrationBuilder">The builder of the host's migration.</param>
    /// <param name="schema">
    /// The PostgreSQL schema to create the table in, or <see langword="null"/> for the connection's default. A schema is created if it
    /// does not exist. It must match <c>[a-z_][a-z0-9_]{0,62}</c> in full. The host's model must map the table to the same schema:
    /// nothing detects a difference, and the writer then writes to the model's table (where there is none, every write is UNKNOWN).
    /// SQLite has no schemas, so any value is refused there.
    /// </param>
    /// <returns><paramref name="migrationBuilder"/>, for chaining.</returns>
    /// <remarks>
    /// The table must not exist: nothing is created conditionally, so an existing table makes the migration fail. A later migration of
    /// the host that alters one of the three collated columns must state the collation again, or PostgreSQL resets it to the default.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="migrationBuilder"/> is <see langword="null"/>.</exception>
    /// <exception cref="NotSupportedException">The active provider is neither SQLite nor PostgreSQL, or there is none.</exception>
    /// <exception cref="ArgumentException"><paramref name="schema"/> is not a valid schema name, or is given for SQLite.</exception>
    // EF Core's CreateTable reads the column names from the properties of an anonymous type by reflection, which it does not annotate.
    // Published with Native AOT the names are lost without an error (seen by publishing), so the caller is warned here.
    [RequiresUnreferencedCode("EF Core's CreateTable is not trim safe: column names are read by reflection. Apply migrations from an untrimmed build.")]
    [RequiresDynamicCode("EF Core migrations are not Native AOT safe. Apply migrations from a build that is not compiled ahead of time.")]
    public static MigrationBuilder CreateWeb3AuditTable(this MigrationBuilder migrationBuilder, string? schema = null)
    {
        // Everything is checked before the first operation is added.
        string? keyCollation = IsPostgreSql(migrationBuilder, schema) ? "C" : null;
        if (schema is not null)
        {
            migrationBuilder.EnsureSchema(schema);
        }

        // shortcut: the names and lengths are the model's own constants, so this always creates the current table. When a second
        // table definition exists, freeze this one as literals, because a host's applied migration must not change with the package.
        migrationBuilder.CreateTable(
            name: Table.TableName,
            schema: schema,
            columns: table => new
            {
                scope = table.Column<string>(maxLength: Table.IdentifierLength, nullable: false, collation: keyCollation),
                event_id = table.Column<string>(maxLength: Table.IdentifierLength, nullable: false, collation: keyCollation),
                producer = table.Column<string>(maxLength: Table.IdentifierLength, nullable: false),
                operation_id = table.Column<string>(maxLength: Table.IdentifierLength, nullable: false, collation: keyCollation),
                item_ordinal = table.Column<int>(nullable: false),
                attempt_id = table.Column<string>(maxLength: Table.IdentifierLength, nullable: false),
                kind = table.Column<string>(maxLength: Table.NameLength, nullable: false),
                observed_at_ms = table.Column<long>(nullable: false),
                parent_event_id = table.Column<string>(maxLength: Table.IdentifierLength, nullable: true),
                disposition = table.Column<string>(maxLength: Table.NameLength, nullable: true),
                outcome = table.Column<string>(maxLength: Table.NameLength, nullable: true),
                action_withheld = table.Column<bool>(nullable: false),
                content_fingerprint = table.Column<string>(maxLength: Table.FingerprintLength, fixedLength: true, nullable: false),
                schema_version = table.Column<int>(nullable: false),
                record = table.Column<string>(nullable: false),
            },
            constraints: table => table.PrimaryKey(Table.KeyName, x => new { x.scope, x.event_id }));

        migrationBuilder.CreateIndex(
            name: Table.OperationIndexName,
            table: Table.TableName,
            columns: ["scope", "operation_id", "item_ordinal", "event_id"],
            schema: schema);
        migrationBuilder.CreateIndex(
            name: Table.TimeIndexName,
            table: Table.TableName,
            columns: ["scope", "observed_at_ms", "event_id"],
            schema: schema);
        return migrationBuilder;
    }

    /// <summary>
    /// Adds the operation that drops <c>web3_audit_events</c>, for a migration's <c>Down</c>. <b>It destroys the audit evidence in the
    /// table</b>: copy what must be kept before reverting such a migration. A schema is not dropped.
    /// </summary>
    /// <param name="migrationBuilder">The builder of the host's migration.</param>
    /// <param name="schema">The value that was given to <see cref="CreateWeb3AuditTable"/>.</param>
    /// <returns><paramref name="migrationBuilder"/>, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="migrationBuilder"/> is <see langword="null"/>.</exception>
    /// <exception cref="NotSupportedException">The active provider is neither SQLite nor PostgreSQL, or there is none.</exception>
    /// <exception cref="ArgumentException"><paramref name="schema"/> is not a valid schema name, or is given for SQLite.</exception>
    public static MigrationBuilder DropWeb3AuditTable(this MigrationBuilder migrationBuilder, string? schema = null)
    {
        IsPostgreSql(migrationBuilder, schema);
        migrationBuilder.DropTable(name: Table.TableName, schema: schema);
        return migrationBuilder;
    }

    // Refuses a builder or a schema that nothing may be built from, and says which of the two supported providers is active.
    private static bool IsPostgreSql(MigrationBuilder migrationBuilder, string? schema)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        bool postgres = string.Equals(migrationBuilder.ActiveProvider, PostgreSqlProviderName, StringComparison.Ordinal);
        if (!postgres && !string.Equals(migrationBuilder.ActiveProvider, SqliteProviderName, StringComparison.Ordinal))
        {
            throw new NotSupportedException(
                $"The audit table helper supports the providers {SqliteProviderName} and {PostgreSqlProviderName} only. For another provider, keep the migration operations scaffolded from the model.");
        }

        if (schema is null)
        {
            return postgres;
        }

        if (!IsSchemaName(schema))
        {
            throw new ArgumentException($"A schema name is 1 to {MaxSchemaLength} of a to z, 0 to 9 and _, and does not start with a digit.", nameof(schema));
        }

        return postgres ? true : throw new ArgumentException("SQLite has no schemas: pass null.", nameof(schema));
    }

    private static bool IsSchemaName(string schema)
    {
        if (schema.Length is 0 or > MaxSchemaLength || char.IsAsciiDigit(schema[0]))
        {
            return false;
        }

        foreach (char c in schema)
        {
            if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '_')
            {
                return false;
            }
        }

        return true;
    }
}
