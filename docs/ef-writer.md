# EF Core writer

`EfAuditWriter<TContext>` stores each audit event as one row of the table `web3_audit_events`, in its own save on a clean context from the host's `IDbContextFactory<TContext>`, outside any business transaction. It is the one writer in this package that can return COMMITTED, and only when it has established that the save is durable. Where the writer makes no check of its own (PostgreSQL without `StrictDurabilityCheck`, and any provider other than SQLite and PostgreSQL), COMMITTED rests on the host's assertion (`AssertDurableCommit`). Terms are in the [glossary](glossary-and-context.md); the receipt rules are summarised in [Concepts](concepts.md#receipts) and the choice of writer for a route that needs durable evidence is in [Requiring durable evidence](durable-evidence.md).

It reports `Durable` through `IAuditWriter.Durability` and its identity through `IAuditWriter.WriterId` (also public properties on the class). `Durable` is a capability, not a promise about one write: the writer cannot know its provider without creating a context, so it reports the level it can reach and decides COMMITTED per write ([Receipts](#receipts)). A host still gates every action on `receipt.IsCommittedFor(writerId, entry)`.

**SQLite and PostgreSQL 18 are tested.** The tests run against real SQLite files and against PostgreSQL 18.7 in a container, and the two do not behave alike everywhere: read [PostgreSQL](#postgresql) before using it. Every other provider and PostgreSQL version is unverified, and no support for them is claimed ([Other providers](#other-providers), [roadmap R-15](agents/roadmap.md#other-items)).

**This package depends on EF Core.** A host that uses only the JSONL and memory writers still receives `Microsoft.EntityFrameworkCore`, `Microsoft.EntityFrameworkCore.Relational` and `Microsoft.Extensions.Logging.Abstractions` as runtime dependencies, because there is one package and assembly, the EF code included ([Dependencies and Native AOT](#dependencies-and-native-aot)). The code is in the namespace `EccentricWare.Web3.Auditing.EntityFrameworkCore`; no type outside it refers to an EF Core type, and a test enforces that so the code can move to its own package later.

## Quick start

The host owns its context, its model and its migrations. The package defines no `DbContext`, never calls `EnsureCreated` or `Migrate`, and creates nothing by itself. Map the table, write a factory, create the table with the host's own migrations ([Migrations](migrations.md)), then create one writer.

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

The sample needs `using EccentricWare.Web3.Auditing.EntityFrameworkCore;` and `using Microsoft.EntityFrameworkCore;`, and the host references the SQLite provider package itself (this package does not). Take the version for .NET 10, which is the one the tests use:

```bash
dotnet add package Microsoft.EntityFrameworkCore.Sqlite --version 10.0.15
```

Without `--version`, NuGet takes the newest version, which can be for a later .NET and is then refused for a `net10.0` project. **Do not turn on lazy-loading or change-tracking proxies on the context that maps the audit table** ([known limits](#known-limits)). Build the event as in [Getting started](getting-started.md#write-one-event).

<!-- sample: ef-write-and-gate -->
```csharp
public static async Task<bool> RecordDurablyThenMayDispatchAsync(IDbContextFactory<HostDbContext> factory, Web3AuditEvent decision)
{
    // Create the writer once and share it. It is safe to call from many threads; it bounds how many writes wait.
    EfAuditWriter<HostDbContext> writer = new(factory, new EfAuditWriterOptions { WriterId = "ef:main-store" });

    AuditReceipt receipt = await writer.WriteAsync(decision, CancellationToken.None);

    // COMMITTED only when the writer established that a successful save is durable. On a SQLite file that means synchronous is
    // FULL or EXTRA on the writer's own connection, and EXTRA when the journal mode is delete. Anything else is ACCEPTED,
    // FAILED or UNKNOWN: withhold a gated action.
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

`modelBuilder.AddWeb3Auditing()` applies one entity configuration to the table `web3_audit_events`. Use it to generate your migration and keep that migration in the host: the package applies none, and ships a helper and SQL scripts for SQLite and PostgreSQL ([Migrations](migrations.md)). The model's columns use portable scalar types only: no provider-specific column type, no conversion, no JSON column and no JSON query. This table is the single source for the columns, and a test compares every row with the EF Core model.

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
- **Secondary index** `ix_web3_audit_events_scope_observed_event`: (`scope`, `observed_at_ms`, `event_id`), not unique, for a scope's events in time order.
- **Secondary index** `ix_web3_audit_events_scope_operation_item_event`: (`scope`, `operation_id`, `item_ordinal`, `event_id`), not unique, for reconstructing an operation. [The reader](reads.md) pages by these two orders. `observed_at_ms` is the host's own statement, so do not derive causal order from it.
- **Identifiers** are at most 64 UTF-8 bytes, so never more than 64 characters. **`kind`, `disposition` and `outcome`** hold the canonical lower-camel names the record uses (`verification`, `decision`, `outcome`; `allow`, `deny`, `review`, `unknown`, `notRun`; `notDispatched`, `succeeded`, `failed`, `unknown`). `disposition` and `outcome` are null when the event has none.
- **`observed_at_ms`** is UTC epoch milliseconds. **`content_fingerprint`** is the event's `ContentFingerprint` as 16 lower-case hexadecimal characters, zero padded. It is a guard against mix-ups, never proof of identical content.
- **`record`** is the canonical record, exactly the text a JSONL line would carry ([the encoded-size model](encoded-size-model.md)), UTF-8 JSON without the newline. Identity is decided on this column, not on the fingerprint.
- **Collation.** The database must compare `scope` and `event_id` case-sensitively and ordinally. A case-insensitive column can only turn two distinct keys into one primary-key violation, and because the writer compares the stored record, not the key, the second event is reported as `Conflict` (it fails closed). It never reports a silent duplicate. A test pins this on a SQLite `NOCASE` column. On PostgreSQL the migration helper and script give `scope`, `event_id` and `operation_id` the collation `C` ([collation](migrations.md#collation-on-postgresql)).
- **Record column encoding.** The `record` column must store Unicode and compare ordinally and case-sensitively. Identifiers may contain letters outside the Basic Multilingual Plane (supplementary-plane letters). On a column that is not Unicode (`varchar` on SQL Server or PostgreSQL with a single-byte encoding, or MySQL `utf8` without `utf8mb4`), such text is stored as `?` or truncated, the stored record then differs from the event's canonical record, and every retry of that event is reported as `Conflict` although nothing was lost by the caller. Use `nvarchar`, PostgreSQL `text` in a UTF-8 database, or MySQL `utf8mb4`. The same applies to the identifier columns. The default string mapping of the providers is Unicode, so a migration generated from this model is correct; a hand-edited column type is where this goes wrong. Tested on SQLite, whose `TEXT` stores any Unicode text, and on PostgreSQL 18 with `text` in a UTF-8 database: the other providers are not tested.
- **SQLite DDL** that EF Core generates for this model, as observed (`Database.GenerateCreateScript()`): `scope`, `event_id`, `producer`, `operation_id`, `attempt_id`, `kind`, `content_fingerprint` and `record` are `TEXT NOT NULL`; `parent_event_id`, `disposition` and `outcome` are `TEXT NULL`; `item_ordinal`, `observed_at_ms`, `action_withheld` and `schema_version` are `INTEGER NOT NULL`. A test pins these.

### Creating the table with a migration

**Keep model-wide naming rules, conversions and column types away from the audit entity.** The SQL scripts follow nothing in your model. The helper fixes the table, column, key and index names, but takes the column types from the migration's model: check the SQL that your migration generates ([what the helper does not follow](migrations.md#what-the-helper-does-not-follow)).

Call `modelBuilder.AddWeb3Auditing()`, generate a migration with your own tooling, and replace its operations for this table with `migrationBuilder.CreateWeb3AuditTable()` and `DropWeb3AuditTable()` (on PostgreSQL passing the model's schema, if it gives the table one), or run the SQL script for your provider. [Migrations](migrations.md) owns both routes, the PostgreSQL schema option, the collation and what `Down` destroys. The writer never runs a migration: the host applies it **before the first write**. Without the table every write is UNKNOWN ([the resolution rule](#the-one-resolution-rule)), and so it is when the model names a schema the table is not in.

Privacy: the row holds the same fields as the event and nothing more ([Privacy and data handling](privacy-and-data-handling.md#the-ef-core-table)). The database is not encrypted by this package, and anyone who can update the table can change evidence.

### Sensitive data logging

**Do not call `EnableSensitiveDataLogging` on the options of the audit context.** With it on, EF Core writes parameter values into its own log entries and exception messages, and the parameters of an insert are the whole row: the scope, every identifier and the `record`, which repeats the codes and references. A failed save is exactly when EF Core logs them. That copies tenant data out of the table's access controls into your log pipeline, and the package cannot stop it: the entries are EF Core's, not the package's. The same holds for an error's detail if you ask the provider for it (Npgsql's `Include Error Detail`): a PostgreSQL unique violation then names the key values in the exception that EF Core logs. Npgsql also has a switch of its own, `NpgsqlDataSourceBuilder.EnableParameterLogging` (and a parameter-logging argument in its older logging configuration), which puts parameter values into Npgsql's log entries: leave it off for the data source behind the audit context. The package turns none of these on (a scan of its code holds the first), and [its own warnings](logging.md#warnings-from-the-writers-and-the-reader) carry neither values nor messages, whatever the context's settings.

## Options and limits

`EfAuditWriterOptions` has nine settings, all with defaults. The writer reads, validates and copies them once when it is created. This table is the single source for the writer limits, and a test compares every row with the constant in code. The defaults are trial values, not measured requirements.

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
| `CommandTimeout` | `TimeSpan` | `DefaultTimeoutSeconds` seconds | Positive and at most `int.MaxValue` milliseconds. Applied with `Database.SetCommandTimeout`, rounded **up** to whole seconds by the writer (EF Core truncates, and a truncated 200 ms would be 0, which providers read as "no timeout"). The writer also sets it on the raw ADO.NET commands of the SQLite durability check and of the [strict PostgreSQL check](#the-postgresql-check)'s settings read, which `SetCommandTimeout` does not reach (without that, SQLite's own 30 second default would apply; a test holds a rollback-journal database locked and checks the wait). With that check it also bounds the `COMMIT`, which the provider would otherwise time by the connection string's `Command Timeout`. For SQLite it also bounds how long each of those commands, and the save, waits for a database lock. It does not limit the wait for a connection, which the provider's connection timeout and the caller's token do. It does not bound the transaction of a save to which code of yours adds rows ([known limits](#known-limits)). |
| `ResolutionTimeout` | `TimeSpan` | `DefaultTimeoutSeconds` seconds | Positive and at most `int.MaxValue` milliseconds. The time allowed for the one resolution read: it is that read's own cancellation token and its command timeout (rounded up to whole seconds). **Not a hard bound on SQLite:** the token cannot interrupt a SQLite command that has started, and the command timeout is at least one whole second, so a `ResolutionTimeout` of 200 ms can still block the calling thread for up to 1 second (from the code; not measured). |
| `AssertDurableCommit` | `bool` | `false` | For a provider other than SQLite: `true` says the host has verified durable commit settings, so a successful save may be COMMITTED on the host's word. SQLite ignores it: the writer checks its settings itself. So does PostgreSQL with `StrictDurabilityCheck`. |
| `StrictDurabilityCheck` | `bool` | `false` | PostgreSQL only: `true` makes the writer verify durability itself, in an explicit transaction at every write, at three round trips a write instead of one ([The PostgreSQL check](#the-postgresql-check)). It changes nothing for SQLite or another provider. |
| `Logger` | `ILogger?` | `null` | Where the writer warns of UNKNOWN, unverified durability, saturation and FAILED / `StorageUnavailable` ([Logging](logging.md#warnings-from-the-writers-and-the-reader)). `null` logs nothing. |

An impossible setting throws `ArgumentOutOfRangeException` (or `ArgumentException` for the identity) from the constructor, before the factory is used. A null factory or options throws `ArgumentNullException`.

## What a write does

`WriteAsync(entry, cancellationToken)`, in order:

1. A null `entry` throws `ArgumentNullException`. An ambient `System.Transactions` transaction (`Transaction.Current`) throws `InvalidOperationException`: see [Transactions](#transactions). Both are thrown before anything else and before anything is returned.
2. A token that is already cancelled returns `Failed` / `Cancelled`.
3. An event whose canonical size is over `MaxEventBytes` returns `Failed` / `EventTooLarge`.
4. **Admission.** One compare-and-swap on a counter of writes in progress. If `MaxConcurrentWrites` plus `MaxWaitingWrites` writes are already inside, the call returns `Failed` / `Saturated` at once, having created no context and touched no database.
5. The call waits for a slot (`SemaphoreSlim.WaitAsync` with the token). Cancellation while waiting returns `Failed` / `Cancelled`, and the admission slot is returned.
6. A context is created from the factory. A factory that throws gives `Failed` / `StorageUnavailable`. EF Core runs the host's `OnConfiguring` and `OnModelCreating` when the writer first uses the context, not inside the factory: an exception from them that is neither an `InvalidOperationException` nor a `MissingMemberException` is `Failed` / `StorageUnavailable` too (or `Failed` / `Cancelled` if the token was cancelled), with nothing sent and no resolution read. This applies from version 0.2.0: in 0.1.0 any exception from them escapes as it is ([in 0.2.0](compatibility-and-versioning.md#in-020)). A context that already has a transaction is disposed and rejected with `InvalidOperationException`, as is a context with changes that are not saved (from version 0.2.0), a context whose model lacks `Web3AuditRecord` (a missing `AddWeb3Auditing`) and a context with no provider configured. These surface **through the returned `ValueTask`**, not synchronously: see [Transactions](#transactions). The in-memory provider is not rejected here: it fails in the next step, with a receipt.
7. **Before the save**, with the command timeout set: the writer opens the connection, for every provider, with `Database.OpenConnectionAsync`, which EF Core runs through the context's execution strategy, so a host's retrying strategy retries the opening; on SQLite it verifies durability on that connection ([Receipts](#receipts)); the row is built (the same code as staging) and added; the token is checked once more. Any exception here gives `Failed` / `StorageUnavailable` (or `Failed` / `Cancelled` if the token was cancelled). Nothing of the event was sent. That includes a connection that cannot be opened, and a durability `PRAGMA` that waits for another connection's lock for `CommandTimeout` and gives up (in a rollback-journal database an exclusive lock blocks the `journal_mode` read; in WAL mode it normally does not): the receipt is FAILED because no save was attempted, and there is no resolution read. A context that is by now enlisted in a `System.Transactions` transaction is then rejected with `InvalidOperationException` through the returned `ValueTask`, before the save ([Transactions](#transactions)).
8. **The save.** It is `SaveChangesAsync` (the one exception, PostgreSQL with `StrictDurabilityCheck`, is described below). EF Core runs one INSERT as a single atomic statement, with no explicit transaction of its own, and the writer adds none, and reads no row back after a healthy write. The writer sets `Database.AutoTransactionBehavior` to `WhenNeeded` on the context it saves with, so a context that asks for `Always` gets no transaction round this save either: its `BEGIN` on SQLite and its `COMMIT` on PostgreSQL would not be bounded by `CommandTimeout`. This applies from version 0.2.0: in 0.1.0 a context that asks for `Always` can make a write on a locked SQLite file wait 30 seconds, the connection's default, however small `CommandTimeout` is ([in 0.2.0](compatibility-and-versioning.md#in-020)). A context that asks for `Never` is overridden too (from version 0.2.0): a save to which code of yours adds rows is more than one statement, and EF Core runs that one in a transaction ([known limits](#known-limits)). The only reads are the three SQLite commands that verify durability (two `PRAGMA`s and one `SELECT`), made before the save (step 7). A test pins that a healthy write issues one INSERT, no transaction and no SELECT of the row; those three are plain ADO.NET commands that its interceptor does not see, so it does not count them.
   **On PostgreSQL with `StrictDurabilityCheck`** it is one explicit transaction: `BEGIN`, one read of three settings ([When durability is established](#when-durability-is-established)), EF Core's INSERT, `COMMIT`, with no read of the row and none of EF Core's automatic savepoint. With the `COMMIT` the writer sends one `SAVEPOINT` of its own, which costs no round trip: PostgreSQL answers the `COMMIT` of a transaction in which a statement has failed, or that has already ended, without an error, and code of the host's that runs in this transaction (a command or save interceptor) can swallow such a failure. The savepoint is refused there, so the write is resolved by the read instead of reported as stored (tested with a failing statement and with a `ROLLBACK` after the save). Code that undoes the INSERT and leaves a transaction that commits is not seen ([what it does not say](#the-postgresql-check)). The whole block runs through `Database.CreateExecutionStrategy()`, because a strategy that retries (`EnableRetryOnFailure`) refuses a transaction started outside it. A failure that leaves nothing inserted (the transaction cannot start, or the settings read fails, times out or is cancelled) gives `Failed` / `StorageUnavailable` or `Failed` / `Cancelled`, with nothing inserted and no resolution read. Here and in the receipt tables, under a retrying strategy, "before the save began" is judged on the last attempt, as long as no attempt has sent a `COMMIT`: an earlier attempt may have sent the INSERT in a transaction that was never committed, and a later attempt that fails or is cancelled before its own save is still FAILED.
   Success is `Committed` / `Retained` when durability was verified, or asserted where the writer makes no check, otherwise `Accepted` / `Retained`.
9. **Any exception from the save** or, with the strict PostgreSQL check, from the `COMMIT` (a primary-key violation, a timeout, a lost connection, a cancellation after the save began) goes to the one resolution read below. So does, from version 0.2.0, **a save that returns but reports no row written** (`SaveChangesAsync` returned less than one: a `SaveChangesInterceptor` of the host's suppressed it with `SuppressWithResult(0)` or took the audit row out of it, or the context's own `SaveChangesAsync` did not call the base). With the strict check the transaction is committed first, so that a row the host's code did store in it is there to be read. The writer believes the number and reads no row back after a save that reports one ([known limits](#known-limits)); 0.1.0 does not look at it ([in 0.2.0](compatibility-and-versioning.md#in-020)). Before that read the writer closes the connection it opened and disposes the save's context, which rolls back a transaction that was not committed, so the read does not need a second connection from the pool.

## Receipts

The receipt is built from the event ([Concepts](concepts.md#receipts)). This table is the single source for when this writer returns each pair, and a test checks that every pair is coherent. COMMITTED appears only when durability is established.

| Status | Reason | Stored by this append? | When |
| --- | --- | --- | --- |
| COMMITTED | `Retained` | Yes | The save succeeded and durability is verified, or asserted where the writer makes no check. |
| COMMITTED | `DuplicateRetry` | Already stored, possibly by this append | The save failed or reported no row written, and the resolution read found an identical record, and durability is verified, or asserted where the writer makes no check. |
| ACCEPTED | `Retained` | Yes | The save succeeded but durability is not verified. |
| ACCEPTED | `DuplicateRetry` | Already stored, possibly by this append | As the COMMITTED retry, but durability is neither verified nor asserted. |
| FAILED | `Cancelled` | No | The token was cancelled before the save began (before dispatch). |
| FAILED | `Conflict` | No | The resolution read found a different record under the key. |
| FAILED | `EventTooLarge` | No | The canonical size is over `MaxEventBytes`. |
| FAILED | `Saturated` | No | The admission limit was reached. Retry later with backoff. |
| FAILED | `StorageUnavailable` | No | Something failed before the save began: the factory, the context's `OnConfiguring` or `OnModelCreating`, the connection, the durability check, or with the strict PostgreSQL check the start of the transaction. |
| UNKNOWN | `None` | Maybe | The save, or with the strict PostgreSQL check its `COMMIT`, failed, or the save reported no row written, and the resolution read found no row, or failed. |

`DuplicateRetry` means that the resolution read found the identical row, not that an earlier call stored it: when the acknowledgement of this call's own save is lost, or a `SaveChangesAsync` of the context's own stores the row and reports none, even the first and only write of an event can answer `DuplicateRetry`.

What each outcome means for the caller is in [Errors and outcomes](errors-and-outcomes.md#receipt-outcomes-from-the-ef-core-writer).

### When durability is established

| Provider | A successful save is COMMITTED when | Otherwise |
| --- | --- | --- |
| SQLite | All four hold **on the connection the save uses**: `PRAGMA synchronous` is 2 (`FULL`) or 3 (`EXTRA`), and in `delete` mode only 3; `PRAGMA journal_mode` is `delete`, `truncate`, `persist` or `wal`; the main database is a file (`pragma_database_list` gives a file path); and the audit table is in that main database, with no `TEMP` table or view of the same name. | ACCEPTED: `synchronous` of 0 (`OFF`) or 1 (`NORMAL`); `synchronous` of `FULL` with a `delete` journal; a `journal_mode` of `memory`, `off` or any value not listed; an in-memory database, which is never durable; or an audit table that is only in an attached database, or that a `TEMP` table or view of the same name shadows. `AssertDurableCommit` cannot override this. |
| PostgreSQL with `StrictDurabilityCheck` | All three hold **in the transaction that saves**: `synchronous_commit` is `on`, `local`, `remote_write` or `remote_apply`; `fsync` is `on`; and `full_page_writes` is `on`. | ACCEPTED: `synchronous_commit` of `off`; `fsync` or `full_page_writes` of `off`; or a value not listed, or none. `AssertDurableCommit` is ignored. |
| PostgreSQL by default, and any other provider | `AssertDurableCommit` is `true`: the host asserts it has verified durable commit settings. The writer does not check them. | ACCEPTED. |

**The rule other pages quote:** a SQLite write is COMMITTED only when, on the connection the save uses, `PRAGMA synchronous` is FULL or EXTRA, `PRAGMA journal_mode` is DELETE, TRUNCATE, PERSIST or WAL, the main database is a file, and the audit table is in that database, not an attached one and not shadowed by a TEMP table or view; with a DELETE journal `synchronous` must be EXTRA. A PostgreSQL write with `StrictDurabilityCheck` is COMMITTED only when, in the transaction that saves, `synchronous_commit` is `on`, `local`, `remote_write` or `remote_apply` and `fsync` and `full_page_writes` are `on`. Otherwise either is ACCEPTED. A PostgreSQL write without `StrictDurabilityCheck` (the default) is COMMITTED only on the host's `AssertDurableCommit`, which the writer does not verify.

The SQLite check makes three reads through plain `DbConnection` commands on the connection the context opened, which is the connection the save then uses (a test sets `synchronous=OFF` on that connection only and sees ACCEPTED, and another sets `journal_mode=MEMORY` on that connection only and sees ACCEPTED). The journal mode matters because `synchronous=FULL` protects nothing if the rollback journal is kept in memory (`MEMORY`) or switched off (`OFF`): a crash or power loss during a commit can corrupt the database, so a successful save cannot be called durable. SQLite returns the mode in lower case and the writer compares without regard to case; a value it does not recognise is not durable, so a mode added by a later SQLite version gives ACCEPTED until the writer is taught it. The mode is read at each write on the writer's own connection, like `synchronous`. In `wal` mode `synchronous=FULL` syncs the write-ahead log at each commit, which is what makes the commit durable; `synchronous=NORMAL` in WAL does not, and stays ACCEPTED (tested for both `delete` and `wal`). In `delete` mode the commit is the removal of the journal file, and SQLite syncs the directory after it only at `synchronous=EXTRA` (and never on Windows, [known limits](#known-limits)): with `FULL`, depending on the file system, a power loss or operating system crash just after the commit can bring the journal back, and the next opening then rolls that transaction back, so the writer answers ACCEPTED. `truncate` and `persist` keep the journal file: `truncate` empties it, `persist` overwrites its header, and SQLite syncs the file after either at `FULL`, so the writer accepts `FULL` there. **SQLite's documentation does not promise that.** It says that `FULL` [is not necessarily durable in rollback mode](https://www.sqlite.org/pragma.html#pragma_synchronous), and `truncate` and `persist` are rollback modes too. COMMITTED at `FULL` in these two modes rests on SQLite's source (3.53.3) and a system call trace on ext4; no power cut was tried. A host that wants a guarantee SQLite documents uses `wal`, where it calls `FULL` durable. EF Core's `EnsureCreated` switches a new SQLite file to `wal` (tested), so a file created that way needs no change; [a database that is in `delete` mode](#getting-committed-on-a-database-in-delete-mode) does. The SQLite provider package is not referenced: the writer recognises SQLite by `Database.ProviderName`. See SQLite's [`synchronous`](https://www.sqlite.org/pragma.html#pragma_synchronous) documentation for what each level survives. The check is made at each write, so a connection with another setting is noticed.

**The audit table must be in the main database.** `PRAGMA synchronous` and `PRAGMA journal_mode` are read for `main`, the database that the connection opened. EF Core's INSERT names the table without a schema, and SQLite looks such a name up in `temp`, then in `main`, then in each attached database ([SQLite: naming database objects](https://www.sqlite.org/lang_naming.html)). So the third read asks, in one statement, for the main database's file, and gets it only if `main` has a table or view with the name that the model maps `Web3AuditRecord` to and `temp` has none. A table that is only in an attached database, or that a `TEMP` table or view of the same name shadows, gives ACCEPTED, and so does a retry, whatever that database's own settings (tested with an attached file at `EXTRA` in WAL and at `OFF`, an attached in-memory database, a `TEMP` table and a `TEMP` view). This applies from version 0.2.0: 0.1.0 reads main's settings and answers COMMITTED without looking where the table is ([in 0.2.0](compatibility-and-versioning.md#in-020)). A host that wants the audit table in a file of its own opens the audit context on that file instead of attaching it.

### Getting COMMITTED on a database in `delete` mode

`delete` is SQLite's default. A database has it when it existed before the audit table was added (also when `CreateWeb3AuditTable` added the table in a migration), or was built with the [SQL script](sql/sqlite/web3_audit_events.v1.sql) or by plain ADO.NET, unless something switched it. An empty file counts as an existing database: if something opens a connection that creates the file before `Migrate` or `EnsureCreated` runs, EF Core does not switch it. From version 0.2.0 a write to a database in `delete` mode is ACCEPTED at the default `synchronous` (`FULL`): 0.1.0 answers COMMITTED there ([in 0.2.0](compatibility-and-versioning.md#in-020)). Do one of two things (on Windows the first, [known limits](#known-limits)):

- **Switch the database to `wal`, once.** The mode stays in the database file, so no connection has to set it again. Run it when nothing else is using the database, and check the mode it returns: `PRAGMA journal_mode=WAL` may throw (for example while another connection holds a lock) or return the old mode, and in neither case was the database switched. WAL does not work over a network file system and keeps `-wal` and `-shm` files beside the database ([SQLite: write-ahead logging](https://www.sqlite.org/wal.html)).
- **Or keep `delete` and set `synchronous=EXTRA` on every connection of the audit context**, which adds a directory sync to each commit (except on Windows; no figure for it is recorded). The setting belongs to a connection, so an interceptor sets it at every opening. EF Core calls it only for a connection that EF Core opens: a host that passes `UseSqlite` a connection it opened itself sets the `PRAGMA` on that connection.

<!-- sample: ef-sqlite-committed -->
```csharp
// synchronous belongs to one connection and Microsoft.Data.Sqlite has no connection string keyword for it, so a host that keeps the
// delete journal sets it at every opening: AddInterceptors(new SynchronousExtraInterceptor()) on the audit context's options.
public sealed class SynchronousExtraInterceptor : DbConnectionInterceptor
{
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using DbCommand command = SynchronousExtra(connection);
        command.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        using DbCommand command = SynchronousExtra(connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static DbCommand SynchronousExtra(DbConnection connection)
    {
        DbCommand command = connection.CreateCommand();
        command.CommandText = "PRAGMA synchronous=EXTRA";
        command.CommandTimeout = 5; // seconds: the writer's CommandTimeout does not reach this command
        return command;
    }
}

// The alternative: the database file keeps the WAL journal mode, so it is set once and not at every opening.
public static async Task<string?> SwitchToWriteAheadLoggingAsync(string connectionString)
{
    await using SqliteConnection connection = new(connectionString);
    await connection.OpenAsync();
    await using SqliteCommand command = connection.CreateCommand();
    command.CommandText = "PRAGMA journal_mode=WAL";
    return (string?)await command.ExecuteScalarAsync(); // "wal" when it took effect; it can also throw
}
```

### The PostgreSQL check

**The check is opt-in: set `EfAuditWriterOptions.StrictDurabilityCheck`.** Without it, the default, the writer reads no server setting and opens no transaction of its own: a write is one `INSERT`, one round trip, and its receipt is ACCEPTED, or COMMITTED when the host set `AssertDurableCommit`, on the host's word alone. A route that must not act on the host's word turns the check on. Everything else in this section describes the writer with the check on.

The writer recognises PostgreSQL by the exact provider name `Npgsql.EntityFrameworkCore.PostgreSQL`, without referencing the package. In the saving transaction, before the INSERT, it runs one statement:

```text
SELECT pg_catalog.current_setting('synchronous_commit', true),
       pg_catalog.current_setting('fsync', true),
       pg_catalog.current_setting('full_page_writes', true)
```

It reads them at **every** write and keeps nothing: `fsync` and `full_page_writes` can be reloaded while the server runs, and `synchronous_commit` can differ by server, database, role, connection string and transaction ([PostgreSQL: write-ahead log settings](https://www.postgresql.org/docs/18/runtime-config-wal.html)). A test reloads each of the three between two writes on one connection and sees the receipt change. A value the writer does not list, or NULL, is ACCEPTED. A read that fails is `Failed` / `StorageUnavailable` with nothing inserted, so a service that refuses the call stores nothing through this writer. `AssertDurableCommit` changes neither: a server that reports one of the three as not durable is ACCEPTED on every write.

**What COMMITTED says.** When the settings were read, this server was set to flush the transaction's write-ahead log to its own disk before it reported the `COMMIT`, and the `COMMIT` then succeeded (or one resolution read found the identical row, with the limit under [Known limits](#known-limits)).

**What it does not say:**

- **Nothing about a replica.** `local`, `remote_write`, `on` and `remote_apply` differ in what they wait for on a standby, which the writer does not read or test. A failover to a standby that lagged can lose a COMMITTED row.
- **Nothing about hardware or a file system that reports a flush it did not do**, a disk write cache that loses it, or the `wal_sync_method`, which is not read.
- **Nothing about a setting changed after the read.** Someone else can reload `fsync` or `full_page_writes` between the read and the `COMMIT`. Inside the writer's own transaction, a trigger, a rule or a command or save interceptor of the host's can run `SET LOCAL synchronous_commit TO OFF` after the read: a test adds such a trigger and the receipt is still COMMITTED, although the transaction committed with `off`. The same `SET LOCAL` before the read is seen (tested).
- **Nothing about the time when `fsync` or `full_page_writes` was off.** The writer reads the current values, and they do not show that data written while one was off is safe. PostgreSQL's documentation says that turning either off risks data corruption after a system failure, and that for reliable recovery after `fsync` goes from `off` back to `on`, all modified buffers in the kernel must be forced to durable storage (it names `initdb --sync-only`, `sync`, unmounting the file system and a reboot); it says nothing either way about turning `full_page_writes` back on ([PostgreSQL: write-ahead log settings](https://www.postgresql.org/docs/18/runtime-config-wal.html)). The writer checks neither, so a write after a setting is back on can be COMMITTED.
- **Nothing about a commit interceptor of the host's.** A `DbTransactionInterceptor` on the audit context runs between the writer's last statement and the `COMMIT`. One that suppresses the commit, or runs a statement that fails and swallows the error, leaves no row and a COMMITTED receipt (a test shows the second). Register none that does either on this context.
- **Nothing about an INSERT that code of the host's undid without aborting the transaction.** Code that runs in the writer's transaction can end it and begin another (`ROLLBACK; BEGIN`), roll back to a savepoint of its own taken before the INSERT, or delete the row. Nothing has failed, so the `COMMIT` succeeds, and the receipt is COMMITTED with no row (a test shows each of the three, from a save interceptor).
- **Nothing about a save that was suppressed and reported as done.** A `SaveChangesInterceptor` of the host's that suppresses the save with a result of one or more leaves a successful receipt and no row, here and on every other provider, SQLite included ([Known limits](#known-limits)). One that reports no row written is resolved by the read, which finds none: UNKNOWN.
- **Nothing about the table afterwards.** A table altered to `UNLOGGED` is truncated after a crash, and anyone with rights on the table can delete a row. The writer checks neither; never make the audit table unlogged.

### The one resolution rule

When the save, or with the strict PostgreSQL check the `COMMIT`, throws anything, the writer cannot tell from the exception whether the row landed; when the save returns and reports no row written, its return is no evidence that one did. It closes the connection, disposes the save's context and then makes **one** read, on a **fresh** context from the factory, with its own cancellation token that expires after `ResolutionTimeout` (never the caller's token, which may be the reason for the failure) and the same value as its command timeout. The read is `AsNoTracking`, is compiled once for each model the factory's contexts have, and projects only the `record` text for the key (`scope`, `event_id`). It ignores the model's query filters, such as a tenant or soft-delete filter on `Web3AuditRecord`: the INSERT and the primary key take no notice of them, so a filter would hide a stored row from this read and leave every retry UNKNOWN. The [reader](reads.md) instead refuses a model with such a filter. Only the model's filters are ignored: a rule in the database, such as PostgreSQL row-level security or a view mapped in place of the table, still applies, and a row it hides stays UNKNOWN. The filters are ignored from version 0.2.0: 0.1.0 applies them to this read ([in 0.2.0](compatibility-and-versioning.md#in-020)). The read then gives:

| The read finds | Receipt |
| --- | --- |
| A record equal to the `record` of the row this write saved (ordinal string comparison in the process) | `Committed` (or `Accepted` if durability is neither verified nor asserted) with `DuplicateRetry` |
| A different record | `Failed` / `Conflict` |
| No row | `Unknown` |
| An exception (the context could not be created, the read timed out, the connection failed) | `Unknown` |

The row this write saved holds the event's canonical record, unless code of yours rewrote it before the save: the read then compares with the rewritten text, not with the event ([known limits](#known-limits)).

**An absent row is never FAILED**, because the save may still have committed (a timeout after the commit, a lost acknowledgement). One portable rule covers every provider: it does not detect a primary-key violation by provider error code. Records are compared, never fingerprints alone. There is at most one read per write: a failure of the read is not retried.

## Transactions

The writer is independent of the host's business transaction on purpose: a rollback must not discard the evidence that a decision was made. Misconfigurations are rejected **loudly**, with `InvalidOperationException`, before anything is stored, because they are not storage failures. **They surface in two ways:** the ambient-transaction check throws **synchronously** from `WriteAsync`, before anything is returned (so a `try` around the call catches it, and a caller that stores the result never gets one). Every other rejection is thrown inside the write and arrives **through the returned `ValueTask`**, so it is observed at the `await`. Both are tested.

- **An ambient `System.Transactions` transaction** (a `TransactionScope`, including one that flows into an async continuation). The writer checks `Transaction.Current` on the calling thread before anything else. It throws synchronously. To write inside a scope, use `new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled)` around the call, or write after the scope. Use `StageWeb3Audit` when the audit row is meant to be part of the transaction.
- **A context from the factory that already has a transaction** (`Database.CurrentTransaction` is not null), for example a factory that returns a shared, scoped context. The writer disposes it and rejects it. The factory must return a clean context on its own connection for every call. This arrives through the returned `ValueTask`.
- **A context from the factory with changes that are not saved** (`ChangeTracker.HasChanges()`): an entity that is added, modified or deleted, also a changed property that EF Core has not detected yet. The audit save writes whatever the context tracks, so these would be committed with the audit row, outside the host's own save. The writer disposes the context and rejects it before anything is added; the changes are not written. Entities that are only tracked, unchanged, are accepted, and so is a change that nothing detected on a context with `AutoDetectChangesEnabled` off, which the save does not write unless code of yours detects it during the save. A new or pooled context tracks nothing. The check is made when the writer first uses the context: what an interceptor of the host's adds after that, as a `SaveChangesInterceptor` does for an outbox row, is not looked at and is saved with the audit row. This arrives through the returned `ValueTask`. The writer makes this check from version 0.2.0; 0.1.0 commits such changes with the audit row ([in 0.2.0](compatibility-and-versioning.md#in-020)).
- **A context from the factory that is enlisted in a `System.Transactions` transaction** that is not ambient (`Database.EnlistTransaction`, so `Database.GetEnlistedTransaction()` is not null), whether the factory enlisted it or code of the host's did while the connection was opening. A save there would be part of that transaction and be lost with its rollback, so such a write is never COMMITTED: the writer sends no INSERT, disposes the context and throws, with or without `AssertDurableCommit` or `StrictDurabilityCheck`. This arrives through the returned `ValueTask`. The writer looks at what EF Core reports, after it has opened the connection and before the save, so it does not see an enlistment made on the ADO.NET connection itself ([known limits](#known-limits)). The writer makes this check from version 0.2.0; 0.1.0 does not ([in 0.2.0](compatibility-and-versioning.md#in-020)).
- **A context whose model lacks `Web3AuditRecord`** (no `AddWeb3Auditing`) and **a context with no provider configured**. Both arrive through the returned `ValueTask`, neither makes a resolution read, and both are tested.
- **An `InvalidOperationException` or a `MissingMemberException` from the writer's first use of the context**, which runs the host's `OnConfiguring` and `OnModelCreating`, arrives through the returned `ValueTask`. The first is taken for a misconfiguration; the second (`MissingMethodException` is one) is what a [trimmed application with no compiled model](troubleshooting.md#why-does-the-reader-throw-or-the-writer-fail-in-a-trimmed-or-native-aot-application) can raise. Any other exception there is taken for a failure and is a receipt, also when the cause is a mistake that will not go away: with a `Logger` set, [warning 2103](logging.md#warnings-from-the-writers-and-the-reader) names its type. This applies from version 0.2.0: in 0.1.0 every exception from that first use escapes as it is, and none is a receipt ([in 0.2.0](compatibility-and-versioning.md#in-020)).

**The in-memory provider** is not one of these rejections and does not throw. The writer cannot set its command timeout there, so a write that reaches that step returns `Failed` / `StorageUnavailable` (or `Failed` / `Cancelled` if the token was cancelled) and stores nothing, and with a `Logger` set [warning 2103](logging.md#warnings-from-the-writers-and-the-reader) names `InvalidOperationException`. No automated test holds this, because the provider is not referenced. Other providers that are not relational were not run; if one cannot build the model and reports that as an `InvalidOperationException`, the writer lets it through.

## SQLite

- **SQLite is a serial writer**, so `MaxConcurrentWrites` defaults to 1 and the writer does not use `Task.Run`. Several writer instances on one file work: SQLite's own locking serialises them and each command (the durability `PRAGMA`s and the save) waits for the lock up to `CommandTimeout`. A test writes from four writers in one process to one file, in both the delete and the WAL journal modes, and finds every event stored exactly once. Writers in several processes were not tested.
- **Microsoft.EntityFrameworkCore.Sqlite runs async calls synchronously** ([Microsoft.Data.Sqlite async](https://learn.microsoft.com/dotnet/standard/data/sqlite/async)). A call to `WriteAsync` therefore **blocks the calling thread** while the database is busy: up to `CommandTimeout` for each durability `PRAGMA` and for the save, and again up to `ResolutionTimeout` if the save then fails. A cancellation token is not a hard deadline: it is checked when a command starts, not while SQLite waits for a lock. The bound on the wait is `CommandTimeout`, observed: in a WAL database a write blocked by another connection's exclusive lock returned UNKNOWN after about the timeout, and in a rollback-journal database a write blocked at the durability check returned FAILED / `StorageUnavailable` after about the timeout (nothing was stored); both succeeded on a retry once the lock was released. Do not call the writer on a thread you cannot afford to block. When code of yours adds rows to the audit save, the connection string's `Default Timeout` bounds the wait to begin and to commit instead ([known limits](#known-limits)).
- **`synchronous` and `journal_mode`** decide COMMITTED or ACCEPTED ([When durability is established](#when-durability-is-established)). The SQLite default `synchronous` (`FULL`) gives COMMITTED on a file in `wal` mode. With the rollback journal (`delete`, SQLite's default mode) it gives ACCEPTED: [set `synchronous=EXTRA` or switch to `wal`](#getting-committed-on-a-database-in-delete-mode). A host that sets `synchronous` to `NORMAL` or `OFF` for speed, or `journal_mode` to `MEMORY` or `OFF`, gets ACCEPTED receipts and cannot satisfy a route that requires durable evidence.
- **An in-memory database** (`:memory:`, or a shared in-memory cache) gives ACCEPTED, whatever its settings.
- **A pooled or long-lived connection** keeps its `PRAGMA` settings, and the writer reads them on the connection it saves with, so the claim follows the connection actually used.
- Tests create real SQLite files in a temporary directory and delete them, with their `-wal` and `-shm` files, even when a test fails.

## PostgreSQL

The tests run on PostgreSQL 18.7 through `Npgsql.EntityFrameworkCore.PostgreSQL` 10.0.4, in containers: one with `fsync`, `full_page_writes` and `synchronous_commit` on, one with all three off, and one whose settings a test reloads, each read back with `SHOW` ([the PostgreSQL tests](agents/testing-and-measurement.md#postgresql-tests)). The writer's tests run on the table that the [PostgreSQL script](sql/postgresql/web3_audit_events.v1.sql) creates, and further tests apply the [migration helper](migrations.md) with `Migrate`.

What the tests show there:

- **The table** has the columns, lengths, key and indexes of [the schema](#the-schema): a limited string is `character varying`, `content_fingerprint` is `character(16)` and `record` is `text`; `scope`, `event_id` and `operation_id` have the collation `C`. Event IDs that differ only in case are two events. The largest event with four-byte letters is stored exactly in a UTF-8 database.
- **By default a new event is ACCEPTED**, by one `INSERT` with no transaction and no settings read, although this server is durable. It is COMMITTED only when the host sets `AssertDurableCommit`, and then whatever the server's settings are.
- **With `StrictDurabilityCheck` a new event is COMMITTED** on a server and session whose three settings are durable, by one transaction of one settings read and one INSERT, and ACCEPTED otherwise: with `synchronous_commit=off` in the connection string's `Options` or on the role, or on a server with `fsync`, `full_page_writes` and `synchronous_commit` off. `AssertDurableCommit` changes neither.
- **Retries and conflicts** are resolved from a real primary-key violation, also between two writers that insert at once, and four writers that write the same keys store each once.
- **A save that does not end normally** (cancelled, timed out or its backend terminated while the INSERT is in the server, or with the strict check a `COMMIT` that is refused, cancelled or runs past `CommandTimeout`) is resolved by the one read: UNKNOWN when there is no row, `DuplicateRetry` when an identical row was already stored (the tests show the second for a cancellation, a terminated backend and a `COMMIT` whose acknowledgement was lost, not for a timeout). With the strict check a cancellation after the `INSERT` was sent, also before the `COMMIT` is, gives UNKNOWN when there is no row, never FAILED. A write waiting in the server does not hold the calling thread.
- **A connection that cannot be opened is FAILED**, `StorageUnavailable` or, when the caller cancelled, `Cancelled`, with no resolution read: a pool with no free connection, a server that refuses the connection, a database that does not exist, or a token cancelled while the writer waits for a connection.
- **A pooled connection that the server closed while it was idle** (a restart does this) makes the next write UNKNOWN by default. With the strict check the settings read finds it first, so that write is FAILED / `StorageUnavailable` with nothing inserted. Either way the one after it succeeds (tested with a pool of one connection; a pool holding several idle connections was not tested).
- **With `EnableRetryOnFailure`**, a failed opening is retried, and a save that finds its connection closed by the server is retried on a new one (tested with one failed opening, and with a pool of one connection). With the strict check the whole transaction, settings read included, is retried on a transient failure ([A retrying execution strategy](#a-retrying-execution-strategy)).
- **With a pooled context factory** each write returns its connection, also before the resolution read (tested with a pool of one connection), and a context the writer used releases its connection after its next query like any other context (tested on SQLite).

### A retrying execution strategy

This is about the strict check; without it EF Core retries its own save. A strategy that retries runs the whole block again: a new transaction, a new settings read and the INSERT again (the row is still tracked as added). Tests with `EnableRetryOnFailure` show each of these:

- A transient failure at the INSERT, or before the `COMMIT` was sent, stored nothing; the second attempt stores the row and the receipt is COMMITTED / `Retained`.
- A `COMMIT` that succeeded before a transient error: the retried INSERT meets the primary key, which is not retried, and the resolution read finds the identical row, so the receipt is `DuplicateRetry`. It is COMMITTED only if the attempt that sent the first `COMMIT` and the retrying attempt both read durable settings, so a better setting on the second attempt never raises the claim.
- A retried attempt that cannot even start is `Failed` / `StorageUnavailable` only if no earlier attempt sent a `COMMIT`; after one was sent the read decides, and the receipt is never FAILED for an absent row.

**How long a write can take.** `CommandTimeout` does not limit the wait for a connection: the connection string's `Timeout` does (15 s is Npgsql's default), and so does the caller's token. A write that gets no connection returns FAILED when that wait ends. The INSERT is limited by `CommandTimeout`; with the strict check the settings read and the `COMMIT` are too, so a server that stalls at each in turn can hold a write for about three times that. Without the strict check, the `COMMIT` of a save to which code of yours adds rows is limited by the connection string's `Command Timeout` instead ([known limits](#known-limits)). With `EnableRetryOnFailure` the limits apply to each attempt, and the opening and the save are each retried, so the total is longer (not measured). After a save that fails, the resolution read may wait for a connection again, up to `ResolutionTimeout`.

**What the strict check costs.** A write takes three round trips to the server (`BEGIN` with the settings read, the INSERT, the `COMMIT`) where the default takes one; what one machine measured is on [the performance page](performance.md#the-postgresql-durability-check).

Not tested: a pooler other than [the one below](#a-transaction-mode-pooler), a standby, crash recovery, a managed service, a custom execution strategy on PostgreSQL, and any other PostgreSQL or Npgsql version. What one machine measured is on [the performance page](performance.md#reads-and-the-ef-write-on-postgresql); no latency is claimed there.

### A transaction-mode pooler

PgBouncer 1.26.2 with `pool_mode=transaction`, one server connection (`default_pool_size=1`) and `max_prepared_statements=200`, in front of PostgreSQL 18.7, was tried by hand on 28 and 30 December 2026; no automated test covers a pooler. A hundred events were written, written again and read back, with and without the strict check:

| Npgsql connection string | Observed |
| --- | --- |
| Npgsql's defaults | Every write, retry and read succeeded. |
| `Max Auto Prepare=20` | Some writes were UNKNOWN (with the strict check FAILED / `StorageUnavailable`) and some reads `StorageUnavailable`. |
| `Max Auto Prepare=20;No Reset On Close=true` | Every write, retry and read succeeded. |

**If you set `Max Auto Prepare` behind a transaction-mode pooler, set `No Reset On Close=true` as well.** The cause of the failures was not investigated. `No Reset On Close` stops Npgsql from resetting a connection's session state when it goes back to Npgsql's pool, so check that nothing else on that connection string relies on the reset.

With the strict check the settings read and the INSERT are in one transaction, so both reach one server connection. After another client of the pooler had left `SET synchronous_commit TO off` on that connection, the strict writer answered ACCEPTED, and the default writer with `AssertDurableCommit` answered COMMITTED, as it documents: it reads no setting.

## Sizing

The defaults are trial values, not measured requirements ([Options and limits](#options-and-limits)).

- **`MaxConcurrentWrites` is 1** because SQLite is a serial writer: it runs one write transaction at a time, so a second concurrent write only waits for the database lock, and holds a thread while it waits (the provider runs async calls synchronously). Raising it on SQLite adds blocked threads, not throughput. Raise it only for a provider that writes concurrently, after measuring ([roadmap R-15](agents/roadmap.md#other-items)).
- **`MaxWaitingWrites` against the number of callers.** At most `MaxConcurrentWrites` plus `MaxWaitingWrites` writes are inside the writer; the next returns `Saturated` at once, without touching the database. Each waiting write holds a caller's task (on SQLite, the running one holds a thread). Choose `MaxWaitingWrites` for the largest burst of callers you want to keep waiting, and treat `Saturated` as the signal to back off. A host with more concurrent callers than `1 + MaxWaitingWrites` will see `Saturated` under a burst.
- **`CommandTimeout` against how long a thread can block.** On SQLite a write that cannot get the lock blocks its calling thread for up to `CommandTimeout`, and a failed save then blocks it for up to `ResolutionTimeout` again, so one write can hold a thread for about the sum (5 s plus 5 s by default), and a queue of waiting writes multiplies that. A lock that is released while the durability check waits for it can let the check pass and then block the save as well (from the code; not measured), so the worst case is each wait in turn: the durability check, the save and the resolution read, about 15 s at the defaults. Size the thread pool and the timeouts together, and keep both timeouts at least one second, because they are rounded up to whole seconds.
- **SQLite is a serial writer**, and each COMMITTED write waits for the file system's sync. The cost is measured on one machine only ([performance](performance.md#the-jsonl-and-ef-core-writers)); a slow disk lengthens every write and, through the queue, every caller.

## Other providers

Only SQLite and [PostgreSQL 18](#postgresql) are tested. The code recognises those two by provider name. It checks SQLite's settings at every write, and PostgreSQL's when `StrictDurabilityCheck` is set; it treats every other provider, and PostgreSQL without that option, as unverified: the writer returns ACCEPTED unless the host sets `AssertDurableCommit`. The assertion is the host's, for example after checking the provider's equivalent of `synchronous_commit` and `fsync`. The "another provider" branch is tested against the real SQLite provider presented under another provider name, which proves the branch and nothing about any other database. A database that speaks PostgreSQL's protocol and is reached through the Npgsql provider gets the PostgreSQL check when it is turned on, whose answers then mean what that database means by them; none was tested. What remains of the PostgreSQL verification is [roadmap R-15](agents/roadmap.md#other-items). Hosts that support both providers keep one migration per provider.

## Dependencies and Native AOT

- **Packages.** The package depends on `Microsoft.EntityFrameworkCore`, `Microsoft.EntityFrameworkCore.Relational` and `Microsoft.Extensions.Logging.Abstractions`, all as minimum versions (10.0.15) with no upper bound, and on nothing else at run time. EF Core already brings the third, which the package's logging types use. **A host that only uses the JSONL and memory writers still receives all three packages and their dependencies**, because one package and one assembly were decided ([decision log](agents/decision-log.md#decided-by-the-maintainer-second-increment)); splitting the EF code into its own package is [roadmap R-16](agents/roadmap.md#other-items). The SQLite provider is test-only: a host that wants SQLite references `Microsoft.EntityFrameworkCore.Sqlite` itself.
- **Trimming and Native AOT.** EF Core is not trim or Native AOT safe, and this package says so rather than claiming otherwise. The five annotated EF entry points (the `EfAuditWriter<TContext>` and `EfAuditReader<TContext>` constructors, `AddWeb3Auditing`, `StageWeb3Audit` and `CreateWeb3AuditTable`) carry `RequiresUnreferencedCode` and `RequiresDynamicCode`, so a consumer of them gets a warning. The JSONL and memory writers and the event types are not annotated, and the package still builds with `IsAotCompatible` and warnings as errors. What was verified by publishing, and its limits, is in [Compatibility and versioning](compatibility-and-versioning.md#trimming-and-native-aot).

## Known limits

- **It blocks the calling thread on SQLite**, as above.
- **`CommandTimeout` does not bound the transaction of a save to which your code adds rows.** A `SaveChangesInterceptor` or a `SaveChangesAsync` override on the audit context that adds rows, as an outbox does, makes the save more than one statement, and EF Core then puts it in a transaction of its own. The rows are stored with the audit row or not at all, and `CommandTimeout` still bounds each `INSERT`, but the provider times the `BEGIN` and `COMMIT` on SQLite and the `COMMIT` on PostgreSQL by the connection string: `Default Timeout` for SQLite and `Command Timeout` for Npgsql, each 30 seconds unless set, and 0 meaning no limit. With a `CommandTimeout` of one second, a SQLite write whose `BEGIN` or `COMMIT` another connection held up waited the 30 seconds, keeping its write slot, and a PostgreSQL `COMMIT` ran on past the second (both tried; tests hold that the connection string's timeout ends each). **Set that timeout on the audit context's connection string to the longest wait you accept.** With `StrictDurabilityCheck` on PostgreSQL the writer times the `COMMIT` itself (tested). The writer leaves the rest to the provider: with the transaction turned off, the audit row and your rows could be stored one without the other (on SQLite, and on PostgreSQL once the rows need more than one batch), and SQLite's provider does not act on a cancellation token while it waits for a lock. `shortcut: a transaction that EF Core starts is timed by the connection string, upgrade when EF Core applies the command timeout to it`.
- **COMMITTED rests on the provider's own commit.** For SQLite the writer checks `synchronous`, that the journal mode is one of `delete`, `truncate`, `persist` or `wal` (and in `delete` mode that `synchronous` is `EXTRA`), that the database is a file and that the audit table is in it. A model that splits `Web3AuditRecord` over more than one table (`SplitToTable`) has only the table it names looked up (not tested). It still does not check the file system, the disk's write cache or a network file system (SQLite's own documentation [warns against using a database over a network file system](https://www.sqlite.org/useovernet.html)). For PostgreSQL the limits of the strict check are under [The PostgreSQL check](#the-postgresql-check); without it, COMMITTED there is the host's assertion and nothing more.
- **On Windows `EXTRA` adds nothing to a `delete` journal.** SQLite's Windows file layer ignores the request to sync the directory and syncs none at any `synchronous` level (from SQLite's source; not tested). A `delete` journal with `synchronous=EXTRA` there is COMMITTED with no more protection against a power loss than with `FULL`. Prefer `wal` on Windows ([how](#getting-committed-on-a-database-in-delete-mode)).
- **An interceptor of the host's can make a receipt claim a row that is not there.** The writer takes a save that returns and reports a row written as a row stored. The number is EF Core's report of what it saved, not the database's count of rows, and the writer does not read the row back, so what reports a row it did not write leaves no row and a successful receipt, COMMITTED where durability is verified or asserted: a `SaveChangesInterceptor` that suppresses the save with `SuppressWithResult(1)` or any larger number (tested on SQLite), and likewise a `SaveChangesAsync` of the context's own, or a `SavedChangesAsync` result, that reports one. The number counts every entry the save wrote, so an interceptor that takes the audit row out of the save and adds one of its own is not seen either (those three are not tested). A save that reports no row written is seen, from version 0.2.0: it is UNKNOWN unless the read finds the row (tested on SQLite, and on PostgreSQL for a suppressed save and an override); 0.1.0 answers COMMITTED or ACCEPTED with no row. A `DbCommandInterceptor` that suppresses the `INSERT` and answers for it does the same on SQLite (tested with an empty result); on PostgreSQL the provider rejected such a stand-in result and the receipt was UNKNOWN (tested). One that deletes the row after the save does it on both (tested); with the strict PostgreSQL check, so does code that undoes the INSERT in the writer's transaction without aborting it ([what it does not say](#the-postgresql-check), tested). With the strict PostgreSQL check a commit interceptor is a third way ([what it does not say](#the-postgresql-check)). The writer detects none of these: register no interceptor that suppresses a save, a command, a commit or a concurrency exception, or that undoes or deletes the row, on the audit context. A trigger or rule of the database's that drops the `INSERT` without an error is not seen where EF Core does not notice it. On SQLite a `BEFORE INSERT` trigger with `RAISE(IGNORE)` leaves no row and a successful receipt (tested). On PostgreSQL EF Core raises a concurrency error for a trigger that returns NULL or a `DO INSTEAD NOTHING` rule, and the receipt is UNKNOWN, unless a `SaveChangesInterceptor` suppresses that error in `ThrowingConcurrencyExceptionAsync`: then the receipt is successful with no row (tested with the strict check). On SQLite a trigger of the host's on the table can delete or move the row after the INSERT too: the writer looks up the table and not its triggers (tested with a `TEMP` trigger that moves the row to an attached database).
- **An interceptor that rewrites the row changes what is stored and what a retry is compared with.** A `SaveChangesInterceptor` that changes the audit row before it is saved, to redact it for example, stores something other than the event, and the receipt is successful all the same. When a later save of the same key fails, the resolution read compares the stored record with the new row as the interceptor rewrote it, not with the event. So a *different* event under the same scope and event ID whose rewritten record is the same as the stored one is answered `DuplicateRetry`, COMMITTED where durability is verified or asserted, instead of `Conflict` (tested on SQLite). A [validated read](reads.md#rows-and-validated-events) of a row whose record or columns are not what the package writes is `CorruptRecord`. Register no interceptor that changes a `Web3AuditRecord`. `shortcut: the comparison is with the row as saved, so that the retry of an event stays a duplicate under a rewriting host, upgrade when a host needs a rewritten row reported as a conflict`.
- **A transaction begun in plain SQL and left open leaves no row.** A connection interceptor or a factory that runs `BEGIN` on the audit context's connection, for example to `SET LOCAL` a tenant, and no `COMMIT`, opens a transaction that EF Core does not know of. The INSERT joins it and nothing commits it: the receipt is COMMITTED or ACCEPTED and no row is stored, on SQLite and on PostgreSQL without the strict check (tested on both). With `StrictDurabilityCheck`, the PostgreSQL write is FAILED / `StorageUnavailable` (tested). On SQLite with its connection pool on, the pooled connection can keep the transaction, and later writes then fail at the interceptor's own `BEGIN` (tried). Commit what you begin, or set session values with statements that need no transaction.
- **An enlistment made on the ADO.NET connection is not seen.** A factory that enlists the connection that `context.Database.GetDbConnection()` returns in a `System.Transactions` transaction (`DbConnection.EnlistTransaction`), instead of through `Database.EnlistTransaction`, is not rejected: EF Core reports no enlistment, and ADO.NET has no way to ask a connection for one. On PostgreSQL without the strict check the write succeeds and a rollback of that transaction removes the row: with `AssertDurableCommit` the receipt is COMMITTED and no row is left (tested). With `StrictDurabilityCheck` the write is FAILED / `StorageUnavailable` (tested). Microsoft.Data.Sqlite refuses to enlist. Give the writer a connection that nothing has enlisted.
- **No EF Core proxies on a context that maps the audit table.** `UseLazyLoadingProxies()` and `UseChangeTrackingProxies()` refuse a sealed entity type, and `Web3AuditRecord` is sealed, so the model cannot be built: every write through such a context throws `InvalidOperationException` (tried by hand with each on 30 December 2026), and `StageWeb3Audit` cannot be used on the proxy context. Give the writer and the reader a context of their own, without proxies, over the same database.
- **A duplicate COMMITTED receipt vouches for the settings of the connection that wrote this attempt, not for the connection that stored the row.** After a save that failed or reported no row written, the resolution read finds an identical row and the writer returns COMMITTED / `DuplicateRetry` if durability was verified on this writer's own connection. If another writer stored that row with settings that do not give COMMITTED (`synchronous` below FULL (OFF or NORMAL), or `FULL` with a `delete` journal), it may not survive a power loss. Run every writer on one database with the same verified settings. An independent review probe showed it (a writer on `synchronous=OFF` stored the row, then a default writer returned COMMITTED / `DuplicateRetry`); the probe is not kept as a test. On PostgreSQL with the strict check the same holds for a row that another session stored with `synchronous_commit=off`: it is visible before it is flushed, and PostgreSQL puts that window at no more than three times `wal_writer_delay` ([asynchronous commit](https://www.postgresql.org/docs/18/wal-async-commit.html)); not tested. `shortcut: the resolution read does not know which connection stored the row, upgrade when a host mixes synchronous settings on one database`.
- **A retry after UNKNOWN cannot create a second row.** The same event again is stored, recognised as an identical duplicate or reported as a conflict, once the database answers. While the cause persists (a lock that is not released, in a WAL database; a missing table; a lost connection) the retry can be UNKNOWN again (in a rollback-journal database an exclusive lock that is not released gives FAILED / `StorageUnavailable` at the durability check). A host may act only on a COMMITTED receipt. Keep the event and send the same object again ([Retrying safely](memory-writer.md#retrying-safely)).
- **A missing audit table is UNKNOWN on every write, not a loud error.** The save fails, and so does the one resolution read (it needs the same table), so the receipt is UNKNOWN each time and nothing says why. The host must create the table before the first write ([migration](#creating-the-table-with-a-migration)). A test pins it. A model that maps the table to another PostgreSQL schema than the one it was created in behaves the same way ([Migrations](migrations.md#a-postgresql-schema-other-than-the-default)).
- **Cost figures are limited.** A COMMITTED write on a SQLite file with `synchronous=FULL` was measured on one shared virtual machine, with noisy results: see [performance](performance.md#the-jsonl-and-ef-core-writers). On PostgreSQL the allocation and round trips of a write were measured and its rate, alone and beside readers, observed on one busy virtual machine; no write latency is claimed there ([reads and the EF write on PostgreSQL](performance.md#reads-and-the-ef-write-on-postgresql)). Nothing is claimed for another provider, disk or operating system.
- **No statistics type yet.** The writer counts nothing for a host. An EF statistics type is [roadmap R-18](agents/roadmap.md#other-items).
- **The writer reads nothing back for a host.** [Reading the audit table](reads.md) is a separate class, which the host scopes through its own authorisation.

## What it does not do

- It does not run migrations, define a context or call `EnsureCreated`, `Migrate` or `EnsureDeleted`. The [migration helper](migrations.md) only adds operations to a migration the host runs.
- It does not retry a failed save itself (a host's execution strategy may), queue, batch or run a background thread. A failed write is reported once, after at most one resolution read.
- It does not delete, redact, encrypt or sign. There is no tamper evidence: anyone who can update the table can change a row.
- It does not enlist in an ambient transaction or a business transaction.
- It does not verify the durability of any provider other than SQLite and, when asked (`StrictDurabilityCheck`), PostgreSQL, and it changes no server setting.

Next: [Errors and outcomes](errors-and-outcomes.md), [Requiring durable evidence](durable-evidence.md), [Troubleshooting](troubleshooting.md#ef-core-writer).
