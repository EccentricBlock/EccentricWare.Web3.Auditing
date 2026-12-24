# EF Core writer

`EfAuditWriter<TContext>` stores each audit event as one row of the table `web3_audit_events`, in its own save on a clean context from the host's `IDbContextFactory<TContext>`, outside any business transaction. It is the one writer in this package that can return COMMITTED, and only when it has established that the save is durable. Terms are in the [glossary](glossary-and-context.md); the receipt rules are summarised in [Concepts](concepts.md#receipts) and the choice of writer for a route that needs durable evidence is in [Requiring durable evidence](durable-evidence.md).

It reports `Durable` through `IAuditWriter.Durability` and its identity through `IAuditWriter.WriterId` (also public properties on the class). `Durable` is a capability, not a promise about one write: the writer cannot know its provider without creating a context, so it reports the level it can reach and decides COMMITTED per write ([Receipts](#receipts)). A host still gates every action on `receipt.IsCommittedFor(writerId, entry)`.

**Only SQLite is tested.** The tests run against real SQLite files. PostgreSQL and every other provider are unverified, and no support for them is claimed ([Other providers](#other-providers), [roadmap R-15](agents/roadmap.md#other-items)).

**This package depends on EF Core.** A host that uses only the JSONL and memory writers still receives `Microsoft.EntityFrameworkCore` and `Microsoft.EntityFrameworkCore.Relational` as runtime dependencies, because the EF code lives in the same package and assembly ([Dependencies and Native AOT](#dependencies-and-native-aot)). The code is in the namespace `EccentricWare.Web3.Auditing.EntityFrameworkCore`; no type outside it refers to an EF Core type, and a test enforces that so the code can move to its own package later.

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
- **SQLite DDL** that EF Core generates for this model, as observed (`Database.GenerateCreateScript()`): `scope`, `event_id`, `producer`, `operation_id`, `attempt_id`, `kind`, `content_fingerprint` and `record` are `TEXT NOT NULL`; `parent_event_id`, `disposition` and `outcome` are `TEXT NULL`; `item_ordinal`, `observed_at_ms`, `action_withheld` and `schema_version` are `INTEGER NOT NULL`. A test pins these.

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
| `MaxConcurrentWrites` | `int` | `DefaultMaxConcurrentWrites` | Positive. Leave it at 1 for SQLite, which writes one transaction at a time. |
| `MaxWaitingWrites` | `int` | `DefaultMaxWaitingWrites` | Not negative. Zero means no write waits. A write beyond `MaxConcurrentWrites` plus this returns `Saturated`. |
| `CommandTimeout` | `TimeSpan` | `DefaultTimeoutSeconds` seconds | Positive and at most `int.MaxValue` milliseconds. Applied with `Database.SetCommandTimeout`, rounded **up** to whole seconds (EF Core truncates, and a truncated 200 ms would be 0, which providers read as "no timeout"). For SQLite it also bounds how long a command waits for a database lock. |
| `ResolutionTimeout` | `TimeSpan` | `DefaultTimeoutSeconds` seconds | Positive and at most `int.MaxValue` milliseconds. The time allowed for the one resolution read: it is that read's own cancellation token and its command timeout. |
| `AssertDurableCommit` | `bool` | `false` | For a provider other than SQLite: `true` says the host has verified durable commit settings, so a successful save may be COMMITTED. SQLite ignores it. |

An impossible setting throws `ArgumentOutOfRangeException` (or `ArgumentException` for the identity) from the constructor, before the factory is used. A null factory or options throws `ArgumentNullException`.

## What a write does

`WriteAsync(entry, cancellationToken)`, in order:

1. A null `entry` throws `ArgumentNullException`. An ambient `System.Transactions` transaction (`Transaction.Current`) throws `InvalidOperationException`: see [Transactions](#transactions). Both are thrown before anything else and before a task is returned.
2. A token that is already cancelled returns `Failed` / `Cancelled`.
3. An event whose canonical size is over `MaxEventBytes` returns `Failed` / `EventTooLarge`.
4. **Admission.** One compare-and-swap on a counter of writes in progress. If `MaxConcurrentWrites` plus `MaxWaitingWrites` writes are already inside, the call returns `Failed` / `Saturated` at once, having created no context and touched no database.
5. The call waits for a slot (`SemaphoreSlim.WaitAsync` with the token). Cancellation while waiting returns `Failed` / `Cancelled`, and the admission slot is returned.
6. A context is created from the factory. A factory that throws gives `Failed` / `StorageUnavailable`. A context that already has a transaction is disposed and rejected with `InvalidOperationException`, as is a context whose model lacks `Web3AuditRecord` (a missing `AddWeb3Auditing`).
7. **Before the save**, with the command timeout set: on SQLite the writer opens the connection and verifies durability on it ([Receipts](#receipts)); the row is built (the same code as staging) and added; the token is checked once more. Any exception here gives `Failed` / `StorageUnavailable` (or `Failed` / `Cancelled` if the token was cancelled). Nothing was sent.
8. `SaveChangesAsync`. EF Core runs one INSERT as a single atomic statement, with no explicit transaction of its own, and the writer adds none, and issues no confirmation query for a healthy write (a test pins this). Success is `Committed` / `Retained` when durability was verified, otherwise `Accepted` / `Retained`.
9. **Any exception from the save** (a primary-key violation, a timeout, a lost connection, a cancellation after the save began) goes to the one resolution read below.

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
| SQLite | `PRAGMA synchronous` is 2 (`FULL`) or 3 (`EXTRA`) **on the connection the save uses**, and the main database is a file (`PRAGMA database_list` shows a file path). | ACCEPTED: `synchronous` of 0 (`OFF`) or 1 (`NORMAL`), or an in-memory database, which is never durable. `AssertDurableCommit` cannot override this. |
| Any other provider | `AssertDurableCommit` is `true`: the host asserts it has verified durable commit settings. The writer cannot check them. | ACCEPTED. |

The SQLite check reads both PRAGMAs through plain `DbConnection` commands on the connection the context opened, which is the connection the save then uses (a test sets `synchronous=OFF` on that connection only and sees ACCEPTED). The SQLite provider package is not referenced: the writer recognises SQLite by `Database.ProviderName`. See SQLite's [`synchronous`](https://www.sqlite.org/pragma.html#pragma_synchronous) documentation for what each level survives. The check is made at each write, so a connection with another setting is noticed.

### The one resolution rule

When the save throws anything, the writer cannot tell whether the row landed. It makes **one** read, on a **fresh** context from the factory, with its own cancellation token that expires after `ResolutionTimeout` (never the caller's token, which may be the reason for the failure) and the same value as its command timeout. The read is `AsNoTracking` and projects only the `record` text for the key (`scope`, `event_id`). Then:

| The read finds | Receipt |
| --- | --- |
| A record equal to this event's canonical record (ordinal string comparison in the process) | `Committed` (or `Accepted` if not verified) with `DuplicateRetry` |
| A different record | `Failed` / `Conflict` |
| No row | `Unknown` |
| An exception (the context could not be created, the read timed out, the connection failed) | `Unknown` |

**An absent row is never FAILED**, because the failed save may still have committed (a timeout after the commit, a lost acknowledgement). One portable rule covers every provider: it does not detect a primary-key violation by provider error code. Records are compared, never fingerprints alone. There is at most one read per write: a failure of the read is not retried.

## Transactions

The writer is independent of the host's business transaction on purpose: a rollback must not discard the evidence that a decision was made. Two situations are rejected **loudly**, with `InvalidOperationException`, before anything is stored, because they are misconfigurations and not storage failures:

- **An ambient `System.Transactions` transaction** (a `TransactionScope`, including one that flows into an async continuation). The writer checks `Transaction.Current` on the calling thread before anything else. To write inside a scope, use `new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled)` around the call, or write after the scope. Use `StageWeb3Audit` when the audit row is meant to be part of the transaction.
- **A context from the factory that already has a transaction** (`Database.CurrentTransaction` is not null), for example a factory that returns a shared, scoped context. The writer disposes it and rejects it. The factory must return a clean context on its own connection for every call.

## SQLite

- **SQLite is a serial writer**, so `MaxConcurrentWrites` defaults to 1 and the writer does not use `Task.Run`. Several writer instances on one file work: SQLite's own locking serialises them and a command waits for the lock up to `CommandTimeout`. A test writes from four writers in one process to one file, in both the delete and the WAL journal modes, and finds every event stored exactly once. Writers in several processes were not tested.
- **Microsoft.EntityFrameworkCore.Sqlite runs async calls synchronously** ([Microsoft.Data.Sqlite async](https://learn.microsoft.com/dotnet/standard/data/sqlite/async)). A call to `WriteAsync` therefore **blocks the calling thread** while the database is busy, up to `CommandTimeout`, and again up to `ResolutionTimeout` if the save then fails. A cancellation token is not a hard deadline: it is checked when a command starts, not while SQLite waits for a lock. The bound on the wait is `CommandTimeout`, observed: a write blocked by another connection's exclusive lock returned UNKNOWN after about the timeout, and succeeded once the lock was released. Do not call the writer on a thread you cannot afford to block.
- **`synchronous`** decides COMMITTED or ACCEPTED ([When durability is established](#when-durability-is-established)). The SQLite default (`FULL`) gives COMMITTED on a file. A host that sets `synchronous` to `NORMAL` or `OFF` for speed gets ACCEPTED receipts and cannot satisfy a route that requires durable evidence.
- **An in-memory database** (`:memory:`, or a shared in-memory cache) gives ACCEPTED, whatever its settings.
- **A pooled or long-lived connection** keeps its `PRAGMA` settings, and the writer reads them on the connection it saves with, so the claim follows the connection actually used.
- Tests create real SQLite files in a temporary directory and delete them, with their `-wal` and `-shm` files, even when a test fails.

## Other providers

Nothing but SQLite is tested, and **PostgreSQL support is not claimed**. The code recognises SQLite by name and treats every other provider as unverified: the writer returns ACCEPTED unless the host sets `AssertDurableCommit`. The assertion is the host's, for example after checking the provider's equivalent of `synchronous_commit` and `fsync`. The "another provider" branch is tested against the real SQLite provider presented under another provider name, which proves the branch and nothing about any other database. Verifying PostgreSQL, including sustained concurrent writes, is [roadmap R-15](agents/roadmap.md#other-items). Hosts that later support both providers keep one migration per provider.

## Dependencies and Native AOT

- **Packages.** The package depends on `Microsoft.EntityFrameworkCore` and `Microsoft.EntityFrameworkCore.Relational`, both as minimum versions (10.0.15) with no upper bound, and on nothing else at run time. **A host that only uses the JSONL and memory writers still receives these two packages and their dependencies**, because one package and one assembly were decided ([decision log](agents/decision-log.md#decided-by-the-maintainer-second-increment)); splitting the EF code into its own package is [roadmap R-16](agents/roadmap.md#other-items). The SQLite provider is test-only: a host that wants SQLite references `Microsoft.EntityFrameworkCore.Sqlite` itself.
- **Trimming and Native AOT.** EF Core is not trim or Native AOT safe, and this package says so rather than claiming otherwise. The three EF entry points (the `EfAuditWriter<TContext>` constructor, `AddWeb3Auditing` and `StageWeb3Audit`) carry `RequiresUnreferencedCode` and `RequiresDynamicCode`, so a consumer of them gets a warning. The JSONL and memory writers and the event types are not annotated, and the package still builds with `IsAotCompatible` and warnings as errors. What was verified by publishing, and its limits, is in [Compatibility and versioning](compatibility-and-versioning.md#trimming-and-native-aot).

## Known limits

- **It blocks the calling thread on SQLite**, as above.
- **COMMITTED rests on the provider's own commit.** For SQLite the writer checks `synchronous` and that the database is a file. It does not check the file system, the journal mode, the disk's write cache or a network file system.
- **A duplicate COMMITTED receipt vouches for the settings of the connection that wrote this attempt, not for the connection that stored the row.** After a failed save, the resolution read finds an identical row and the writer returns COMMITTED / `DuplicateRetry` if durability was verified on this writer's own connection. If another writer stored that row with `synchronous` below FULL or NORMAL, it may not have reached disk. Run every writer on one database with the same verified settings. An independent review probe showed it (a writer on `synchronous=OFF` stored the row, then a default writer returned COMMITTED / `DuplicateRetry`); the probe is not kept as a test. shortcut: the resolution read does not check who stored the row, when a host mixes settings on one database.
- **A retry after UNKNOWN is safe, and resolves on the next try**: the same event again is stored, recognised as an identical duplicate or reported as a conflict. Keep the event and send the same object again ([Retrying safely](memory-writer.md#retrying-safely)).
- **Cost is measured on SQLite only.** A COMMITTED write on a SQLite file with `synchronous=FULL` was measured on one shared virtual machine, with noisy results: see [performance](performance.md#the-jsonl-and-ef-core-writers). Nothing is claimed for another provider, disk or operating system, and PostgreSQL was not measured.
- **No statistics type yet.** The writer counts nothing for a host. An EF statistics type is [roadmap R-18](agents/roadmap.md#other-items).
- **No read or query API.** A host reads the table itself, and scopes every read through its own authorisation.

## What it does not do

- It does not create a schema, run migrations, define a context or call `EnsureCreated`, `Migrate` or `EnsureDeleted`.
- It does not retry a failed save, queue, batch or run a background thread. A failed write is reported once, after at most one resolution read.
- It does not delete, redact, encrypt or sign. There is no tamper evidence: anyone who can update the table can change a row.
- It does not enlist in an ambient transaction or a business transaction.
- It does not verify PostgreSQL or any provider other than SQLite.

Next: [Errors and outcomes](errors-and-outcomes.md), [Requiring durable evidence](durable-evidence.md), [Troubleshooting](troubleshooting.md#ef-core-writer).
