# Migrations

How a host creates the audit table `web3_audit_events`. The package ships a `MigrationBuilder` helper and SQL scripts for SQLite and PostgreSQL. It defines no `DbContext`, applies no migration and never calls `EnsureCreated`, `Migrate` or `EnsureDeleted`: the host owns its context, its migration history and the moment the table is created. The columns, key and indexes are listed once, in [the schema](ef-writer.md#the-schema). The table must exist **before the first write**: without it every write is UNKNOWN ([the resolution rule](ef-writer.md#the-one-resolution-rule)). On SQLite, adding the table to a database that already exists leaves its journal mode as it was, and in `delete` mode, SQLite's default, a write is ACCEPTED at the default `synchronous`, not COMMITTED ([getting COMMITTED](ef-writer.md#getting-committed-on-a-database-in-delete-mode)).

## Choose one route per database

| Route | For | What records that it ran |
| --- | --- | --- |
| [EF Core migrations with the helper](#with-ef-core-migrations) | A host that uses EF Core migrations. | EF Core's history table. |
| [A SQL script](#with-a-sql-script) | A host that manages its schema without them. | Whatever the host uses; the scripts record nothing. |

Do not mix them. A script leaves no row in `__EFMigrationsHistory`, so a later `Migrate` tries to create the table again and fails because it exists.

## With EF Core migrations

1. Call `modelBuilder.AddWeb3Auditing()` in `OnModelCreating` ([quick start](ef-writer.md#quick-start)).
2. Generate the migration from your own context, for example with `dotnet ef migrations add AddWeb3AuditEvents`. The tooling writes the migration and the model snapshot.
3. In the migration, replace the `CreateTable` and `CreateIndex` operations for `web3_audit_events` in `Up`, and its `DropTable` in `Down`, with the two helper calls. **On PostgreSQL, if the scaffolded operations carry `schema:`, pass the same value to both calls; on SQLite pass none** ([A PostgreSQL schema other than the default](#a-postgresql-schema-other-than-the-default)); without it the table is created in the default schema, where the writer does not look. Keep the operations for your other tables, and keep the snapshot as generated: it describes the model, so the helper never makes it stale.
4. Apply your migrations before the first write (`dotnet ef database update`, a migration bundle or `Database.Migrate()`).

<!-- migration-sample: ef-migration -->
```cs
// `dotnet ef migrations add` writes the migration (its attributes in a .Designer.cs file) and the model snapshot.
// Only the two method bodies are replaced.
[DbContext(typeof(HostDbContext))]
[Migration("20260101000000_AddWeb3AuditEvents")]
public sealed class AddWeb3AuditEvents : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.CreateWeb3AuditTable();

    // Dropping the table destroys the audit evidence in it.
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropWeb3AuditTable();
}
```

The sample needs `using EccentricWare.Web3.Auditing.EntityFrameworkCore;`, `using Microsoft.EntityFrameworkCore.Infrastructure;` and `using Microsoft.EntityFrameworkCore.Migrations;`.

Tests apply this class with `Database.Migrate()` to a real SQLite file, and the same two calls to PostgreSQL 18, then check that `HasPendingModelChanges()` is false, that adding an index to the model makes it true, and that migrating down drops the table. The snapshots they use are written by EF Core's design-time code generator, the one `dotnet ef` uses; the `dotnet ef` command line itself was not run.

**What the helper does.** `CreateWeb3AuditTable` creates the table that `AddWeb3Auditing` maps, with its primary key and its two indexes. The table, column, key and index names are the package's own; the column types come from the migration's model ([what the helper does not follow](#what-the-helper-does-not-follow)). On PostgreSQL it also gives `scope`, `event_id` and `operation_id` the collation `"C"`, which the model does not carry ([collation](#collation-on-postgresql)). It recognises the provider by its exact name, `Microsoft.EntityFrameworkCore.Sqlite` or `Npgsql.EntityFrameworkCore.PostgreSQL`, and throws `NotSupportedException` for any other, or none, before adding anything. **For another provider keep the scaffolded operations.** Nothing is created conditionally (no `IF NOT EXISTS` for the table), so a table that already exists makes the migration fail instead of being taken for the right one.

**Trimming.** EF Core reads the column names of a `CreateTable` by reflection, so `CreateWeb3AuditTable` carries `RequiresUnreferencedCode` and `RequiresDynamicCode`. A migrations project built with the trim or AOT analysers gets IL2026 and IL3050 at the call. Apply migrations from a build that is neither trimmed nor compiled ahead of time ([compatibility](compatibility-and-versioning.md#trimming-and-native-aot)).

### What the helper does not follow

Configuration that you apply to the whole model also reaches `Web3AuditRecord`: a naming loop that runs after `AddWeb3Auditing`, or a conversion or column type set for every property of a CLR type in `ConfigureConventions`. The two routes differ in how much of it they follow:

- **The [SQL scripts](#with-a-sql-script) follow nothing in your model.** They create the names and types listed in [the schema](ef-writer.md#the-schema).
- **The helper fixes the table, column, key and index names, but not the column types.** It states no type, so EF Core takes each column's type from the model of the migration (the one its `.Designer.cs` file records) where the table and column names match.

Nothing reports a difference: `HasPendingModelChanges()` is false, because the snapshot comes from the model too.

| Model-wide configuration | What happens |
| --- | --- |
| A naming loop, with either route | The table keeps the package's names. Where it lacks a name that EF Core sends, the save fails and so does the read that follows: every write is UNKNOWN and nothing is stored (tested on SQLite). |
| `Properties<bool>().HaveConversion<int>()`, with a script's table | `action_withheld` is `boolean` on PostgreSQL, which refuses an integer: every write is UNKNOWN and nothing is stored (tested). |
| The same conversion, with the helper's table | `action_withheld` is `integer`, so writes succeed and nothing shows until a read: the reader refuses a model with a value converter and throws `InvalidOperationException` (from version 0.2.0; 0.1.0 accepts the model and its reads can fail) (tested on PostgreSQL). |
| `Properties<string>().HaveColumnType("varchar(200)")`, with the helper's table | Every string column is `varchar(200)`, `record` included. On PostgreSQL a write whose record is longer than that is UNKNOWN and nothing is stored (tested). |

**The audit entity must reach the database with the listed names and types.** Run a naming loop before `AddWeb3Auditing` or skip `Web3AuditRecord` in it, or keep the audit table in a context of its own without the convention and generate its migration from that context. Before you apply a migration, check the SQL it generates (`dotnet ef migrations script` prints it) against [the schema](ef-writer.md#the-schema). After it, write one event under a scope that you keep for tests, check that the receipt is COMMITTED or ACCEPTED, and read the event back.

## A PostgreSQL schema other than the default

Both helper methods take `schema`. Leave it `null` for the connection's default schema. Otherwise it must match `[a-z_][a-z0-9_]{0,62}` in full (lower case, at most 63 characters); any other value throws `ArgumentException` before any operation is added. With a schema, the helper first adds `EnsureSchema`, so the role that migrates needs the right to create a schema if it does not exist. `DropWeb3AuditTable` drops the table and leaves the schema.

**The model must name the same schema**, because the writer takes the table's name from the model. Either put the audit table alone in it, with `ToTable` after `AddWeb3Auditing` as below, or move every table of the context with `modelBuilder.HasDefaultSchema("audit_log")`. Both are tested with the writer, its duplicate retry and its conflict.

<!-- migration-sample: ef-migration-schema -->
```cs
// A PostgreSQL host that keeps the audit table in the schema "audit_log". The model and the migration must name the same schema.
public sealed class AuditSchemaDbContext(DbContextOptions<AuditSchemaDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.AddWeb3Auditing();
        modelBuilder.Entity<Web3AuditRecord>().ToTable("web3_audit_events", "audit_log"); // the audit table only
    }
}

[DbContext(typeof(AuditSchemaDbContext))]
[Migration("20260101000000_AddWeb3AuditEvents")]
public sealed class AddWeb3AuditEventsInItsSchema : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.CreateWeb3AuditTable(schema: "audit_log");

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropWeb3AuditTable(schema: "audit_log");
}
```

**Nothing detects a disagreement.** The snapshot comes from the model, so `HasPendingModelChanges()` is false whatever schema the helper was given, and the writer does not look. If the model's table does not exist, every write is UNKNOWN and nothing is stored (tested in both directions). If a table of the same name does exist there, the writes go to it. After a migration, write one event to a test scope and check where the row is.

**Do not name the schema after a database role.** PostgreSQL's default `search_path` is `"$user", public`, so a schema named like the connecting role captures every table that no schema qualifies. A model with no schema then writes there, and EF Core's own history table is looked for there after it was created in `public`, so a second `Migrate` fails because the audit table exists (both tested). The same rule means that a `null` schema can resolve differently for the role that migrates and the role that writes: keep their `search_path` alike.

**SQLite has no schemas.** A `schema` other than `null` throws `ArgumentException` there. EF Core ignores a model's schema on SQLite, so a model shared with PostgreSQL still works, with `null` given to the helper.

## With a SQL script

| Provider | Script |
| --- | --- |
| SQLite | [`sql/sqlite/web3_audit_events.v1.sql`](sql/sqlite/web3_audit_events.v1.sql) |
| PostgreSQL | [`sql/postgresql/web3_audit_events.v1.sql`](sql/postgresql/web3_audit_events.v1.sql) |

The scripts are in the repository, not in the NuGet package. Each is what the helper generates through that provider's migration SQL generator (the PostgreSQL one told to assume version 18), and a test fails when a script differs by a byte. They create the table and its two indexes and nothing else: no schema, role or grant, nothing conditional and nothing dropped. **Run a script once, in one transaction**, because it holds none. For PostgreSQL:

```bash
psql --single-transaction --set ON_ERROR_STOP=1 --dbname "$DATABASE" --file web3_audit_events.v1.sql
```

A test runs this form with the `psql` of the PostgreSQL 18.7 image, and checks that a failure part way leaves nothing behind. For SQLite, run the file between `BEGIN;` and `COMMIT;` and stop at the first error; tests run it in one transaction through `Microsoft.Data.Sqlite`, not through the `sqlite3` command line.

The scripts name no schema: PostgreSQL creates the table in the first schema of the session's `search_path`. For a named schema use the helper.

The SQLite script sets no journal mode, so a database that it builds is in `delete` mode, SQLite's default, unless something switches it, and from version 0.2.0 a write there is ACCEPTED at the default `synchronous` (0.1.0 answers COMMITTED). Before the first write that must be COMMITTED, do one of the two things in [getting COMMITTED](ef-writer.md#getting-committed-on-a-database-in-delete-mode).

## Who runs it, and what the writer may do

Creating the table needs a role that may run DDL. The writer should not use that role: it needs `INSERT` and `SELECT` on the table, and nothing else there (`SELECT` is for [the resolution read](ef-writer.md#the-one-resolution-rule); without it every duplicate would be UNKNOWN). The package recommends such a role and does not create it. A test writes, retries and conflicts as a PostgreSQL role with exactly those two rights, which is refused `UPDATE`, `DELETE` and `TRUNCATE`. A named schema also needs `USAGE` on the schema, which the test does not cover.

## Collation on PostgreSQL

The helper and the PostgreSQL script create `scope`, `event_id` and `operation_id` with `COLLATE "C"`. `C` compares the bytes of the stored UTF-8 text, so:

- **The order of these columns, and of their indexes, does not depend on the database's locale or on the C library's collation version.** Under a `libc` locale, an upgrade of that library can change the order an index was built with ([ALTER COLLATION](https://www.postgresql.org/docs/18/sql-altercollation.html)).
- **It is not .NET's order.** UTF-8 byte order is code point order; `StringComparer.Ordinal` compares UTF-16 units, so letters outside the Basic Multilingual Plane sort differently from letters in U+E000 to U+FFFF. Do not compare a database order with an order computed in .NET or with the order of JSONL lines.
- **Equality is unchanged** (PostgreSQL's deterministic collations compare bytes for equality), so the writer's rules do not depend on it.
- **The model does not carry it.** A later migration of yours that alters one of these three columns resets the collation to the default unless it states `collation: "C"` (tested).

The database must be UTF-8 ([the schema](ef-writer.md#the-schema)). A table that EF Core creates from the model alone, without the helper, has the database's default collation.

## Changing and removing the table

- **`Down` destroys evidence.** `DropWeb3AuditTable` drops the table with every row in it. Copy what you must keep before reverting that migration, and do not let the writer's role own the table or its schema.
- **One definition.** Versions 0.1.0 and 0.2.0 have the same one table definition, the `v1` of the script names. The package never reads or alters your table. A later version that changed the model would say so in its release notes, and you would add a migration of your own. The `schema_version` column is the version of the canonical record ([the encoded-size model](encoded-size-model.md)), 1, not of the table.

## Growth and retention

The table only grows: each event is a row and the package deletes nothing. Retention and purge are not provided, because deleting evidence is the host's policy decision ([deferred features](deferred-and-compatibility.md)). Two points before you build one:

- **Do not partition the table by time.** PostgreSQL requires every partition key column in the primary key ([partitioning](https://www.postgresql.org/docs/18/ddl-partitioning.html)), so `observed_at_ms` would join the key, two writes of one (scope, event ID) with different times would no longer collide, and the writer would report neither the conflict nor the duplicate.
- A large `DELETE` leaves dead rows for vacuum to reclaim, and takes the evidence with it for good.

Each index costs space and write work. The [size per million rows](performance.md#size-per-million-rows-on-postgresql) and the [write cost of this index set](performance.md#client-cpu-throughput-cold-reads-and-index-cost), as measured on one machine, are on the performance page.

Next: [EF Core writer](ef-writer.md), [Requiring durable evidence](durable-evidence.md), [Troubleshooting](troubleshooting.md#ef-core-writer).
