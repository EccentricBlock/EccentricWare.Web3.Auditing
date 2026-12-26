# EF Core writer

`EfAuditWriter<TContext>` stores each audit event as one row of the table `web3_audit_events`, in its own save on a clean context from the host's `IDbContextFactory<TContext>`, outside any business transaction. It is the one writer in this package that can return COMMITTED, and only when it has established that the save is durable. Terms are in the [glossary](glossary-and-context.md); the receipt rules are summarised in [Concepts](concepts.md#receipts) and the choice of writer for a route that needs durable evidence is in [Requiring durable evidence](durable-evidence.md).

It reports `Durable` through `IAuditWriter.Durability` and its identity through `IAuditWriter.WriterId` (also public properties on the class). `Durable` is a capability, not a promise about one write: the writer cannot know its provider without creating a context, so it reports the level it can reach and decides COMMITTED per write ([Receipts](#receipts)). A host still gates every action on `receipt.IsCommittedFor(writerId, entry)`.

**SQLite and PostgreSQL 18 are tested.** The tests run against real SQLite files and against PostgreSQL 18.7 in a container, and the two do not behave alike everywhere: read [PostgreSQL](#postgresql) before using it. Every other provider and PostgreSQL version is unverified, and no support for them is claimed ([Other providers](#other-providers), [roadmap R-15](agents/roadmap.md#other-items)).

**This package depends on EF Core.** A host that uses only the JSONL and memory writers still receives `Microsoft.EntityFrameworkCore`, `Microsoft.EntityFrameworkCore.Relational` and `Microsoft.Extensions.Logging.Abstractions` as runtime dependencies, because there is one package and assembly, the EF code included ([Dependencies and Native AOT](#dependencies-and-native-aot)). The code is in the namespace `EccentricWare.Web3.Auditing.EntityFrameworkCore`; no type outside it refers to an EF Core type, and a test enforces that so the code can move to its own package later.

## Quick start

The host owns its context, its model and its migrations. The package defines no `DbContext`, never calls `EnsureCreated` or `Migrate`, and never creates a schema. Map the table, write a factory, create the schema with the host's own migrations, then create one writer.

<!-- sample: ef-context-and-factory -->
```csharp
// The host owns its context, its model and its migrations. The package defines no context.
public sealed class HostDbContext(DbContextOptions<HostDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.AddWeb3Auditing(); // maps web3_audit_events; it creates nothing
    }
}

// The writer asks the factory for a clean context on its own connection for every write.
public sealed class HostDbContextFactory(string connectionString) : IDbContextFactory<HostDbContext>
{
    public HostDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<HostDbContext>().UseSqlite(connectionString).Options);
}
```

The sample needs `using EccentricWare.Web3.Auditing.EntityFrameworkCore;` and `using Microsoft.EntityFrameworkCore;`, and the host references the SQLite provider package itself (this package does not). Build the event as in [Getting started](getting-started.md#write-one-event).

<!-- sample: ef-write-and-gate -->
```csharp
public static async Task<bool> RecordDurablyThenMayDispatchAsync(IDbContextFactory<HostDbContext> factory, Web3AuditEvent decision)
{
    // Create the writer once and share it. It is safe to call from many threads; it bounds how many writes wait.
    EfAuditWriter<HostDbContext> writer = new(factory, new EfAuditWriterOptions { WriterId = "ef:main-store" });

    AuditReceipt receipt = await writer.WriteAsync(decision, CancellationToken.None);

    // COMMITTED only when the writer established that a successful save is durable. On a SQLite file that means synchronous is
    // FULL or EXTRA on the writer's own connection. Anything else is ACCEPTED, FAILED or UNKNOWN: withhold a gated action.
    return receipt.IsCommittedFor("ef:main-store", decision);
}
```

## Staging and the independent writer

There are two ways to put an event in the table. They are different guarantees.

| | `db.StageWeb3Audit(entry)` | `EfAuditWriter<TContext>` |
| --- | --- | --- |
| What it does | Builds the row and tracks it as an added entity on the host's context. | Builds the row, saves it on its own clean context and connection, and reads it back if the save is uncertain. |
| Saved when | The host calls `SaveChanges`, in the host's transaction. | Immediately, in its own save. |
| An outer rollback | Discards the row. | Does not affect it: the write is independent. |
| Receipt | **None.** Staging returns nothing. | One receipt for the exact event. |
| Evidence | Never COMMITTED evidence: it is only as durable as the host's transaction and says nothing about the event. | COMMITTED when durability is established. |
| Per-event limit | None. A limit belongs to a writer. | `MaxEventBytes`. |

<!-- sample: ef-stage -->
```csharp
public static async Task SaveBusinessChangesWithTheAuditRowAsync(HostDbContext db, Web3AuditEvent decision)
{
    // ... the host's own changes on db ...

    db.StageWeb3Audit(decision); // tracks one row. Nothing is saved, and there is no receipt.

    // The audit row commits or rolls back with the business changes. This is not independent, durable evidence.
    await db.SaveChangesAsync();
}
```

Staging the same scope and event ID twice on one context throws `InvalidOperationException` (EF Core's identity check; a test pins it). Discard that context rather than saving it. A model that never called `AddWeb3Auditing` throws `InvalidOperationException` as well.

## The schema

`modelBuilder.AddWeb3Auditing()` applies one entity configuration to the table `web3_audit_events`. Use it to generate your provider's migration (for example with the provider's `dotnet ef migrations` tooling), and keep the migration in the host: this package owns no migrations and never touches the schema. The columns use portable scalar types only: no provider-specific column type, no conversion, no JSON column and no JSON query. This table is the single source for the schema, and a test compares every row with the EF Core model.

| Column | Property | Type | Nullable | Length |
| --- | --- | --- | --- | --- |
| `scope` | `Scope` | `string` | no | 64 |
| `event_id` | `EventId` | `string` | no | 64 |
| `producer` | `Producer` | `string` | no | 64 |
| `operation_id` | `OperationId` | `string` | no | 64 |
| `item_ordinal` | `ItemOrdinal` | `int` | no | n/a |
| `attempt_id` | `AttemptId` | `string` | no | 64 |
| `kind` | `Kind` | `string` | no | 16 |
| `observed_at_ms` | `ObservedAtUnixMilliseconds` | `long` | no | n/a |
| `parent_event_id` | `ParentEventId` | `string` | yes | 64 |
| `disposition` | `Disposition` | `string` | yes | 16 |
| `outcome` | `Outcome` | `string` | yes | 16 |
| `action_withheld` | `ActionWithheld` | `bool` | no | n/a |
| `content_fingerprint` | `ContentFingerprint` | `string` | no | 16 (fixed) |
| `schema_version` | `SchemaVersion` | `int` | no | n/a |
| `record` | `Record` | `string` | no | unbounded |

- **Primary key** `pk_web3_audit_events`: (`scope`, `event_id`), in that order. This is the audit key.
- **One secondary index** `ix_web3_audit_events_scope_operation_item`: (`scope`, `operation_id`, `item_ordinal`), not unique, for reconstructing an operation. **There is no time index.** Browsing or purging by time would need a scoped time index, which is deferred ([roadmap R-17](agents/roadmap.md#other-items)). Do not derive causal order from `observed_at_ms`.
- **Identifiers** are at most 64 UTF-8 bytes, so never more than 64 characters. **`kind`, `disposition` and `outcome`** hold the canonical lower-camel names the record uses (`verification`, `decision`, `outcome`; `allow`, `deny`, `review`, `unknown`, `notRun`; `notDispatched`, `succeeded`, `failed`, `unknown`). `disposition` and `outcome` are null when the event has none.
- **`observed_at_ms`** is UTC epoch milliseconds. **`content_fingerprint`** is the event's `ContentFingerprint` as 16 lower-case hexadecimal characters, zero padded. It is a guard against mix-ups, never proof of identical content.
- **`record`** is the canonical record, exactly the text a JSONL line would carry ([the encoded-size model](encoded-size-model.md)), UTF-8 JSON without the newline. Identity is decided on this column, not on the fingerprint.
- **Collation.** The database must compare `scope` and `event_id` case-sensitively and ordinally. A case-insensitive column can only turn two distinct keys into one primary-key violation, and because the writer compares the stored record, not the key, the second event is reported as `Conflict` (it fails closed). It never reports a silent duplicate. A test pins this on a SQLite `NOCASE` column.
- **Record column encoding.** The `record` column must store Unicode and compare ordinally and case-sensitively. Identifiers may contain letters outside the Basic Multilingual Plane (supplementary-plane letters). On a column that is not Unicode (`varchar` on SQL Server or PostgreSQL with a single-byte encoding, or MySQL `utf8` without `utf8mb4`), such text is stored as `?` or truncated, the stored record then differs from the event's canonical record, and every retry of that event is reported as `Conflict` although nothing was lost by the caller. Use `nvarchar`, PostgreSQL `text` in a UTF-8 database, or MySQL `utf8mb4`. The same applies to the identifier columns. The default string mapping of the providers is Unicode, so a migration generated from this model is correct; a hand-edited column type is where this goes wrong. Tested on SQLite, whose `TEXT` stores any Unicode text, and on PostgreSQL 18 with `text` in a UTF-8 database: the other providers are not tested.
- **SQLite DDL** that EF Core generates for this model, as observed (`Database.GenerateCreateScript()`): `scope`, `event_id`, `producer`, `operation_id`, `attempt_id`, `kind`, `content_fingerprint` and `record` are `TEXT NOT NULL`; `parent_event_id`, `disposition` and `outcome` are `TEXT NULL`; `item_ordinal`, `observed_at_ms`, `action_withheld` and `schema_version` are `INTEGER NOT NULL`. A test pins these.

### Creating the table with a migration

The host generates its migration from its own context, for example with `dotnet ef migrations add`, and the tooling also writes the model snapshot. This is the table as a migration, built from the package's model (the same names, types, lengths, key and index as the tables above). It is a hand-written illustration of what the tooling produces for the SQLite provider, not generated output, and tests check it: the code below is compared with the compiled sample, and the SQL that SQLite's migration generator produces for it is applied to a new database and compared, object for object, with the schema that `EnsureCreated` produces from the model. That comparison covers names, nullability, the key and the index, but **not** `maxLength` or `fixedLength`, because SQLite's DDL drops column lengths (every string column is `TEXT`); the lengths in the sample are copied by hand from the model, and your provider's generated migration is where they matter. Your provider's tooling may add provider-specific column types and annotations; keep its output.

<!-- migration-sample: ef-migration -->
```cs
[DbContext(typeof(HostDbContext))]
[Migration("20260101000000_AddWeb3AuditEvents")]
public sealed class AddWeb3AuditEvents : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "web3_audit_events",
            columns: table => new
            {
                scope = table.Column<string>(maxLength: 64, nullable: false),
                event_id = table.Column<string>(maxLength: 64, nullable: false),
                producer = table.Column<string>(maxLength: 64, nullable: false),
                operation_id = table.Column<string>(maxLength: 64, nullable: false),
                item_ordinal = table.Column<int>(nullable: false),
                attempt_id = table.Column<string>(maxLength: 64, nullable: false),
                kind = table.Column<string>(maxLength: 16, nullable: false),
                observed_at_ms = table.Column<long>(nullable: false),
                parent_event_id = table.Column<string>(maxLength: 64, nullable: true),
                disposition = table.Column<string>(maxLength: 16, nullable: true),
                outcome = table.Column<string>(maxLength: 16, nullable: true),
                action_withheld = table.Column<bool>(nullable: false),
                content_fingerprint = table.Column<string>(maxLength: 16, fixedLength: true, nullable: false),
                schema_version = table.Column<int>(nullable: false),
                record = table.Column<string>(nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_web3_audit_events", x => new { x.scope, x.event_id });
            });

        migrationBuilder.CreateIndex(
            name: "ix_web3_audit_events_scope_operation_item",
            table: "web3_audit_events",
            columns: new[] { "scope", "operation_id", "item_ordinal" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "web3_audit_events");
    }
}
```

The sample needs `using Microsoft.EntityFrameworkCore.Infrastructure;` and `using Microsoft.EntityFrameworkCore.Migrations;`. The writer never runs it: the host applies its migrations (`dotnet ef database update`, a migration bundle or `Database.Migrate()` at start-up) **before the first write**. Without the table every write is UNKNOWN ([the resolution rule](#the-one-resolution-rule)).

**What a package upgrade means for the table.** The package never migrates, never reads the table's schema and never alters it. This version (0.1.0) has one table definition. A later version that changed the model would say so in its release notes, and the host would add a new migration of its own with its tooling; the package would not apply it. The `schema_version` column holds the schema version of the canonical record ([the encoded-size model](encoded-size-model.md)), which is 1; it describes the row's `record`, not the table. Nothing in the package reads it, and nothing drives migrations from it.

Privacy: the row holds the same fields as the event and nothing more ([Privacy and data handling](privacy-and-data-handling.md#the-ef-core-table)). The database is not encrypted by this package, and anyone who can update the table can change evidence.

## Options and limits

`EfAuditWriterOptions` has seven settings, all with defaults. The writer reads, validates and copies them once when it is created. This table is the single source for the writer limits, and a test compares every row with the constant in code. The defaults are trial values, not measured requirements.

| Limit | Value | Constant |
| --- | ---: | --- |
| Default per-event limit, in canonical encoded bytes (4 KiB) | 4,096 | `EfAuditWriterOptions.DefaultMaxEventBytes` |
| Default number of writes that may use the database at once | 1 | `EfAuditWriterOptions.DefaultMaxConcurrentWrites` |
| Default number of writes that may wait behind the running ones | 32 | `EfAuditWriterOptions.DefaultMaxWaitingWrites` |
| Default command timeout and resolution timeout, in seconds | 5 | `EfAuditWriterOptions.DefaultTimeoutSeconds` |
| Smallest accepted per-event limit: the size of the smallest valid event | 128 | `MemoryAuditWriterOptions.MinimumEventBytes` |

A test also compares this table with the options type: every setting is listed, with its type and its default.

| Setting | Type | Default | Rule |
| --- | --- | --- | --- |
| `WriterId` | `string?` | `null` | An identifier. `null` generates `ef:` plus a new GUID per writer. Two writers should never share an identity: see [Concepts](concepts.md#receipts-are-only-as-trustworthy-as-their-source). |
| `MaxEventBytes` | `int` | `DefaultMaxEventBytes` | Not below the smallest valid event. A larger event returns `EventTooLarge` before the database is touched. |
| `MaxConcurrentWrites` | `int` | `DefaultMaxConcurrentWrites` | Positive. Leave it at 1 for SQLite, which writes one transaction at a time ([sizing](#sizing)). |
| `MaxWaitingWrites` | `int` | `DefaultMaxWaitingWrites` | Not negative. Zero means no write waits. A write beyond `MaxConcurrentWrites` plus this returns `Saturated`. |
| `CommandTimeout` | `TimeSpan` | `DefaultTimeoutSeconds` seconds | Positive and at most `int.MaxValue` milliseconds. Applied with `Database.SetCommandTimeout`, rounded **up** to whole seconds by the writer (EF Core truncates, and a truncated 200 ms would be 0, which providers read as "no timeout"). The writer also sets it on the raw ADO.NET commands of the SQLite durability check, which `SetCommandTimeout` does not reach (without that, SQLite's own 30 second default would apply; a test holds a rollback-journal database locked and checks the wait). For SQLite it also bounds how long each of those commands, and the save, waits for a database lock. It does not limit the wait for a connection, which the provider's connection timeout and the caller's token do. |
| `ResolutionTimeout` | `TimeSpan` | `DefaultTimeoutSeconds` seconds | Positive and at most `int.MaxValue` milliseconds. The time allowed for the one resolution read: it is that read's own cancellation token and its command timeout (rounded up to whole seconds). **Not a hard bound on SQLite:** the token cannot interrupt a SQLite command that has started, and the command timeout is at least one whole second, so a `ResolutionTimeout` of 200 ms can still block the calling thread for up to 1 second (from the code; not measured). |
| `AssertDurableCommit` | `bool` | `false` | For a provider other than SQLite: `true` says the host has verified durable commit settings, so a successful save may be COMMITTED. SQLite ignores it. |

An impossible setting throws `ArgumentOutOfRangeException` (or `ArgumentException` for the identity) from the constructor, before the factory is used. A null factory or options throws `ArgumentNullException`.

## What a write does

`WriteAsync(entry, cancellationToken)`, in order:

1. A null `entry` throws `ArgumentNullException`. An ambient `System.Transactions` transaction (`Transaction.Current`) throws `InvalidOperationException`: see [Transactions](#transactions). Both are thrown before anything else and before anything is returned.
2. A token that is already cancelled returns `Failed` / `Cancelled`.
3. An event whose canonical size is over `MaxEventBytes` returns `Failed` / `EventTooLarge`.
4. **Admission.** One compare-and-swap on a counter of writes in progress. If `MaxConcurrentWrites` plus `MaxWaitingWrites` writes are already inside, the call returns `Failed` / `Saturated` at once, having created no context and touched no database.
5. The call waits for a slot (`SemaphoreSlim.WaitAsync` with the token). Cancellation while waiting returns `Failed` / `Cancelled`, and the admission slot is returned.
6. A context is created from the factory. A factory that throws gives `Failed` / `StorageUnavailable`. A context that already has a transaction is disposed and rejected with `InvalidOperationException`, as is a context whose model lacks `Web3AuditRecord` (a missing `AddWeb3Auditing`), a context with no provider configured, and a context whose provider does not support transactions (a non-relational provider such as the in-memory provider may throw from `Database.CurrentTransaction`; untested here, because the in-memory provider is not referenced). These surface **through the returned `ValueTask`**, not synchronously: see [Transactions](#transactions).
7. **Before the save**, with the command timeout set: the writer opens the connection, for every provider, with `Database.OpenConnectionAsync`, which EF Core runs through the context's execution strategy, so a host's retrying strategy retries the opening; on SQLite it verifies durability on that connection ([Receipts](#receipts)); the row is built (the same code as staging) and added; the token is checked once more. Any exception here gives `Failed` / `StorageUnavailable` (or `Failed` / `Cancelled` if the token was cancelled). Nothing was sent. That includes a connection that cannot be opened, and a durability `PRAGMA` that waits for another connection's lock for `CommandTimeout` and gives up (in a rollback-journal database an exclusive lock blocks the `journal_mode` read; in WAL mode it normally does not): the receipt is FAILED because no save was attempted, and there is no resolution read.
8. `SaveChangesAsync`. EF Core runs one INSERT as a single atomic statement, with no explicit transaction of its own, and the writer adds none, and reads no row back after a healthy write. The only reads are the SQLite `PRAGMA` commands that verify durability, made before the save (step 7). A test pins that a healthy write issues one INSERT, no transaction and no SELECT of the row; the PRAGMA reads are plain ADO.NET commands that its interceptor does not see, so it does not count them. Success is `Committed` / `Retained` when durability was verified, otherwise `Accepted` / `Retained`.
9. **Any exception from the save** (a primary-key violation, a timeout, a lost connection, a cancellation after the save began) goes to the one resolution read below. The writer first closes the connection it opened and disposes the save's context, so the read does not need a second connection from the pool.

## Receipts

The receipt is built from the event ([Concepts](concepts.md#receipts)). This table is the single source for when this writer returns each pair, and a test checks that every pair is coherent. COMMITTED appears only when durability is established.

| Status | Reason | Stored by this append? | When |
| --- | --- | --- | --- |
| COMMITTED | `Retained` | Yes | The save succeeded and durability is verified. |
| COMMITTED | `DuplicateRetry` | Already stored | The save failed, and the resolution read found an identical record, and durability is verified. |
| ACCEPTED | `Retained` | Yes | The save succeeded but durability is not verified. |
| ACCEPTED | `DuplicateRetry` | Already stored | As the COMMITTED retry, but durability is not verified. |
| FAILED | `Cancelled` | No | The token was cancelled before the save began (before dispatch). |
| FAILED | `Conflict` | No | The resolution read found a different record under the key. |
| FAILED | `EventTooLarge` | No | The canonical size is over `MaxEventBytes`. |
| FAILED | `Saturated` | No | The admission limit was reached. Retry later with backoff. |
| FAILED | `StorageUnavailable` | No | Something failed before the save began: the factory, the connection, the durability check. |
| UNKNOWN | `None` | Maybe | The save failed and the resolution read found no row, or failed. |

What each outcome means for the caller is in [Errors and outcomes](errors-and-outcomes.md#receipt-outcomes-from-the-ef-core-writer).

### When durability is established

| Provider | A successful save is COMMITTED when | Otherwise |
| --- | --- | --- |
| SQLite | All three hold **on the connection the save uses**: `PRAGMA synchronous` is 2 (`FULL`) or 3 (`EXTRA`); `PRAGMA journal_mode` is `delete`, `truncate`, `persist` or `wal`; and the main database is a file (`PRAGMA database_list` shows a file path). | ACCEPTED: `synchronous` of 0 (`OFF`) or 1 (`NORMAL`); a `journal_mode` of `memory`, `off` or any value not listed; or an in-memory database, which is never durable. `AssertDurableCommit` cannot override this. |
| Any other provider | `AssertDurableCommit` is `true`: the host asserts it has verified durable commit settings. The writer cannot check them. | ACCEPTED. |

**The rule other pages quote:** a SQLite write is COMMITTED only when, on the connection the save uses, `PRAGMA synchronous` is FULL or EXTRA, `PRAGMA journal_mode` is DELETE, TRUNCATE, PERSIST or WAL, and the main database is a file. Otherwise it is ACCEPTED.

The SQLite check reads the three PRAGMAs through plain `DbConnection` commands on the connection the context opened, which is the connection the save then uses (a test sets `synchronous=OFF` on that connection only and sees ACCEPTED, and another sets `journal_mode=MEMORY` on that connection only and sees ACCEPTED). The journal mode matters because `synchronous=FULL` protects nothing if the rollback journal is kept in memory (`MEMORY`) or switched off (`OFF`): a crash or power loss during a commit can corrupt the database, so a successful save cannot be called durable. SQLite returns the mode in lower case and the writer compares without regard to case; a value it does not recognise is not durable, so a mode added by a later SQLite version gives ACCEPTED until the writer is taught it. The mode is read at each write on the writer's own connection, like `synchronous`. In `wal` mode `synchronous=FULL` syncs the write-ahead log at each commit, which is what makes the commit durable; `synchronous=NORMAL` in WAL does not, and stays ACCEPTED (tested for both `delete` and `wal`). EF Core's `EnsureCreated` switches a new SQLite file to `wal` (tested), so a file created that way starts in a safe mode. The SQLite provider package is not referenced: the writer recognises SQLite by `Database.ProviderName`. See SQLite's [`synchronous`](https://www.sqlite.org/pragma.html#pragma_synchronous) documentation for what each level survives. The check is made at each write, so a connection with another setting is noticed.

### The one resolution rule

When the save throws anything, the writer cannot tell whether the row landed. It closes the connection, disposes the save's context and then makes **one** read, on a **fresh** context from the factory, with its own cancellation token that expires after `ResolutionTimeout` (never the caller's token, which may be the reason for the failure) and the same value as its command timeout. The read is `AsNoTracking` and projects only the `record` text for the key (`scope`, `event_id`). Then:

| The read finds | Receipt |
| --- | --- |
| A record equal to this event's canonical record (ordinal string comparison in the process) | `Committed` (or `Accepted` if not verified) with `DuplicateRetry` |
| A different record | `Failed` / `Conflict` |
| No row | `Unknown` |
| An exception (the context could not be created, the read timed out, the connection failed) | `Unknown` |

**An absent row is never FAILED**, because the failed save may still have committed (a timeout after the commit, a lost acknowledgement). One portable rule covers every provider: it does not detect a primary-key violation by provider error code. Records are compared, never fingerprints alone. There is at most one read per write: a failure of the read is not retried.

## Transactions

The writer is independent of the host's business transaction on purpose: a rollback must not discard the evidence that a decision was made. Misconfigurations are rejected **loudly**, with `InvalidOperationException`, before anything is stored, because they are not storage failures. **Two surface differently:** the ambient-transaction check throws **synchronously** from `WriteAsync`, before anything is returned (so a `try` around the call catches it, and a caller that stores the result never gets one). Every other rejection is thrown inside the write and arrives **through the returned `ValueTask`**, so it is observed at the `await`. Both are tested.

- **An ambient `System.Transactions` transaction** (a `TransactionScope`, including one that flows into an async continuation). The writer checks `Transaction.Current` on the calling thread before anything else. It throws synchronously. To write inside a scope, use `new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled)` around the call, or write after the scope. Use `StageWeb3Audit` when the audit row is meant to be part of the transaction.
- **A context from the factory that already has a transaction** (`Database.CurrentTransaction` is not null), for example a factory that returns a shared, scoped context. The writer disposes it and rejects it. The factory must return a clean context on its own connection for every call. This arrives through the returned `ValueTask`.
- **A context whose model lacks `Web3AuditRecord`** (no `AddWeb3Auditing`), **a context with no provider configured**, and **a provider that does not support transactions** (a non-relational provider such as the in-memory provider may throw `InvalidOperationException` from `CurrentTransaction`; untested, because the provider is not referenced). All arrive through the returned `ValueTask`, and none makes a resolution read. The missing-model and no-provider cases are tested; the in-memory case is not.

## SQLite

- **SQLite is a serial writer**, so `MaxConcurrentWrites` defaults to 1 and the writer does not use `Task.Run`. Several writer instances on one file work: SQLite's own locking serialises them and each command (the durability `PRAGMA`s and the save) waits for the lock up to `CommandTimeout`. A test writes from four writers in one process to one file, in both the delete and the WAL journal modes, and finds every event stored exactly once. Writers in several processes were not tested.
- **Microsoft.EntityFrameworkCore.Sqlite runs async calls synchronously** ([Microsoft.Data.Sqlite async](https://learn.microsoft.com/dotnet/standard/data/sqlite/async)). A call to `WriteAsync` therefore **blocks the calling thread** while the database is busy: up to `CommandTimeout` for each durability `PRAGMA` and for the save, and again up to `ResolutionTimeout` if the save then fails. A cancellation token is not a hard deadline: it is checked when a command starts, not while SQLite waits for a lock. The bound on the wait is `CommandTimeout`, observed: in a WAL database a write blocked by another connection's exclusive lock returned UNKNOWN after about the timeout, and in a rollback-journal database a write blocked at the durability check returned FAILED / `StorageUnavailable` after about the timeout (nothing was stored); both succeeded on a retry once the lock was released. Do not call the writer on a thread you cannot afford to block.
- **`synchronous` and `journal_mode`** decide COMMITTED or ACCEPTED ([When durability is established](#when-durability-is-established)). The SQLite default `synchronous` (`FULL`) with a rollback journal (`delete`) or `wal` gives COMMITTED on a file. A host that sets `synchronous` to `NORMAL` or `OFF` for speed, or `journal_mode` to `MEMORY` or `OFF`, gets ACCEPTED receipts and cannot satisfy a route that requires durable evidence.
- **An in-memory database** (`:memory:`, or a shared in-memory cache) gives ACCEPTED, whatever its settings.
- **A pooled or long-lived connection** keeps its `PRAGMA` settings, and the writer reads them on the connection it saves with, so the claim follows the connection actually used.
- Tests create real SQLite files in a temporary directory and delete them, with their `-wal` and `-shm` files, even when a test fails.

## PostgreSQL

The tests run on PostgreSQL 18.7 through `Npgsql.EntityFrameworkCore.PostgreSQL` 10.0.4, in a container started with `fsync`, `full_page_writes` and `synchronous_commit` on and read back with `SHOW` ([the PostgreSQL tests](agents/testing-and-measurement.md#postgresql-tests)). Test code creates the table from the package's model with `EnsureCreated`: **no PostgreSQL migration has been generated or applied**, and the [migration sample](#creating-the-table-with-a-migration) is SQLite's.

What the tests show there:

- **The table** has the columns, lengths, key and index of [the schema](#the-schema): a limited string is `character varying`, `content_fingerprint` is `character(16)` and `record` is `text`. Event IDs that differ only in case are two events under the image's `en_US.utf8` collation. The largest event with four-byte letters is stored exactly in a UTF-8 database.
- **A new event is ACCEPTED**, by one `INSERT` with no transaction and no read, although this server is durable: the writer reads no server setting. It is COMMITTED only when the host sets `AssertDurableCommit`.
- **Retries and conflicts** are resolved from a real primary-key violation, also between two writers that insert at once, and four writers that write the same keys store each once.
- **A save that does not end normally** (cancelled, timed out or its backend terminated while the statement is in the server) is resolved by the one read: UNKNOWN when there is no row, `DuplicateRetry` when an identical row was already stored (the tests show the second for a cancellation and a terminated backend, not for a timeout). A write waiting in the server does not hold the calling thread.
- **A connection that cannot be opened is FAILED**, `StorageUnavailable` or, when the caller cancelled, `Cancelled`, with no resolution read: a pool with no free connection, a server that refuses the connection, a database that does not exist, or a token cancelled while the writer waits for a connection.
- **A pooled connection that the server closed while it was idle** (a restart does this) makes the next write UNKNOWN, and the one after it succeeds (tested with a pool of one connection; a pool holding several idle connections was not tested).
- **With `EnableRetryOnFailure`**, a failed opening is retried, and a save that finds its connection closed by the server is retried on a new one (tested with one failed opening, and with a pool of one connection).
- **With a pooled context factory** each write returns its connection, also before the resolution read (tested with a pool of one connection), and a context the writer used releases its connection after its next query like any other context (tested on SQLite).

**How long a write can take.** `CommandTimeout` does not limit the wait for a connection: the connection string's `Timeout` does (15 s is Npgsql's default), and so does the caller's token. A write that gets no connection returns FAILED when that wait ends. With `EnableRetryOnFailure` the limit applies to each attempt, and the opening and the save are each retried, so the total is longer (not measured). After a save that fails, the resolution read may wait for a connection again, up to `ResolutionTimeout`.

Not tested: a transaction-mode pooler such as PgBouncer, a standby, crash recovery, a retrying execution strategy beyond those two retries, and any other PostgreSQL or Npgsql version. No PostgreSQL performance is claimed.

## Sizing

The defaults are trial values, not measured requirements ([Options and limits](#options-and-limits)).

- **`MaxConcurrentWrites` is 1** because SQLite is a serial writer: it runs one write transaction at a time, so a second concurrent write only waits for the database lock, and holds a thread while it waits (the provider runs async calls synchronously). Raising it on SQLite adds blocked threads, not throughput. Raise it only for a provider that writes concurrently, after measuring ([roadmap R-15](agents/roadmap.md#other-items)).
- **`MaxWaitingWrites` against the number of callers.** At most `MaxConcurrentWrites` plus `MaxWaitingWrites` writes are inside the writer; the next returns `Saturated` at once, without touching the database. Each waiting write holds a caller's task (on SQLite, the running one holds a thread). Choose `MaxWaitingWrites` for the largest burst of callers you want to keep waiting, and treat `Saturated` as the signal to back off. A host with more concurrent callers than `1 + MaxWaitingWrites` will see `Saturated` under a burst.
- **`CommandTimeout` against how long a thread can block.** On SQLite a write that cannot get the lock blocks its calling thread for up to `CommandTimeout`, and a failed save then blocks it for up to `ResolutionTimeout` again, so one write can hold a thread for about the sum (5 s plus 5 s by default), and a queue of waiting writes multiplies that. A lock that is released while the durability check waits for it can let the check pass and then block the save as well (from the code; not measured), so the worst case is each wait in turn: the durability check, the save and the resolution read, about 15 s at the defaults. Size the thread pool and the timeouts together, and keep both timeouts at least one second, because they are rounded up to whole seconds.
- **SQLite is a serial writer**, and each COMMITTED write waits for the file system's sync. The cost is measured on one machine only ([performance](performance.md#the-jsonl-and-ef-core-writers)); a slow disk lengthens every write and, through the queue, every caller.

## Other providers

Only SQLite and [PostgreSQL 18](#postgresql) are tested. The code recognises SQLite by name and treats every other provider, PostgreSQL included, as unverified: the writer returns ACCEPTED unless the host sets `AssertDurableCommit`. The assertion is the host's, for example after checking the provider's equivalent of `synchronous_commit` and `fsync`. The "another provider" branch is tested against the real SQLite provider presented under another provider name, which proves the branch and nothing about any other database. What remains of the PostgreSQL verification is [roadmap R-15](agents/roadmap.md#other-items). Hosts that support both providers keep one migration per provider.

## Dependencies and Native AOT

- **Packages.** The package depends on `Microsoft.EntityFrameworkCore`, `Microsoft.EntityFrameworkCore.Relational` and `Microsoft.Extensions.Logging.Abstractions`, all as minimum versions (10.0.15) with no upper bound, and on nothing else at run time. EF Core already brings the third, and no type in the package uses it. **A host that only uses the JSONL and memory writers still receives all three packages and their dependencies**, because one package and one assembly were decided ([decision log](agents/decision-log.md#decided-by-the-maintainer-second-increment)); splitting the EF code into its own package is [roadmap R-16](agents/roadmap.md#other-items). The SQLite provider is test-only: a host that wants SQLite references `Microsoft.EntityFrameworkCore.Sqlite` itself.
- **Trimming and Native AOT.** EF Core is not trim or Native AOT safe, and this package says so rather than claiming otherwise. The three EF entry points (the `EfAuditWriter<TContext>` constructor, `AddWeb3Auditing` and `StageWeb3Audit`) carry `RequiresUnreferencedCode` and `RequiresDynamicCode`, so a consumer of them gets a warning. The JSONL and memory writers and the event types are not annotated, and the package still builds with `IsAotCompatible` and warnings as errors. What was verified by publishing, and its limits, is in [Compatibility and versioning](compatibility-and-versioning.md#trimming-and-native-aot).

## Known limits

- **It blocks the calling thread on SQLite**, as above.
- **COMMITTED rests on the provider's own commit.** For SQLite the writer checks `synchronous`, that the journal mode is one of `delete`, `truncate`, `persist` or `wal`, and that the database is a file. It still does not check the file system, the disk's write cache or a network file system (SQLite's own documentation [warns against using a database over a network file system](https://www.sqlite.org/useovernet.html)).
- **A duplicate COMMITTED receipt vouches for the settings of the connection that wrote this attempt, not for the connection that stored the row.** After a failed save, the resolution read finds an identical row and the writer returns COMMITTED / `DuplicateRetry` if durability was verified on this writer's own connection. If another writer stored that row with `synchronous` below FULL (OFF or NORMAL), it may not have reached disk. Run every writer on one database with the same verified settings. An independent review probe showed it (a writer on `synchronous=OFF` stored the row, then a default writer returned COMMITTED / `DuplicateRetry`); the probe is not kept as a test. `shortcut: the resolution read does not know which connection stored the row, upgrade when a host mixes synchronous settings on one database`.
- **A retry after UNKNOWN cannot create a second row.** The same event again is stored, recognised as an identical duplicate or reported as a conflict, once the database answers. While the cause persists (a lock that is not released, in a WAL database; a missing table; a lost connection) the retry can be UNKNOWN again (in a rollback-journal database a lock that is not released gives FAILED / `StorageUnavailable` at the durability check). A host may act only on a COMMITTED receipt. Keep the event and send the same object again ([Retrying safely](memory-writer.md#retrying-safely)).
- **A missing audit table is UNKNOWN on every write, not a loud error.** The save fails, and so does the one resolution read (it needs the same table), so the receipt is UNKNOWN each time and nothing says why. The host must create the schema with its migrations before the first write ([migration](#creating-the-table-with-a-migration)). A test pins it.
- **Cost is measured on SQLite only.** A COMMITTED write on a SQLite file with `synchronous=FULL` was measured on one shared virtual machine, with noisy results: see [performance](performance.md#the-jsonl-and-ef-core-writers). Nothing is claimed for another provider, disk or operating system. PostgreSQL was timed only in exploratory runs ([decision log](agents/decision-log.md#reads-migrations-postgresql-verification-and-logging-third-increment-proposal)).
- **No statistics type yet.** The writer counts nothing for a host. An EF statistics type is [roadmap R-18](agents/roadmap.md#other-items).
- **No read or query API.** A host reads the table itself, and scopes every read through its own authorisation.

## What it does not do

- It does not create a schema, run migrations, define a context or call `EnsureCreated`, `Migrate` or `EnsureDeleted`.
- It does not retry a failed save, queue, batch or run a background thread. A failed write is reported once, after at most one resolution read.
- It does not delete, redact, encrypt or sign. There is no tamper evidence: anyone who can update the table can change a row.
- It does not enlist in an ambient transaction or a business transaction.
- It does not verify the durability of any provider other than SQLite: on PostgreSQL it reads no server setting.

Next: [Errors and outcomes](errors-and-outcomes.md), [Requiring durable evidence](durable-evidence.md), [Troubleshooting](troubleshooting.md#ef-core-writer).
