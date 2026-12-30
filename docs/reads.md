# Reading the audit table

`EfAuditReader<TContext>` reads the table `web3_audit_events` for one scope at a time, through the host's `IDbContextFactory<TContext>`, in the namespace `EccentricWare.Web3.Auditing.EntityFrameworkCore`. The table is the one the [EF Core writer](ef-writer.md#the-schema) writes and [the migration helper](migrations.md) creates. The providers are SQLite and [PostgreSQL 18](ef-writer.md#postgresql); any other provider is refused. It does not read the JSONL files, which have no read API, or the memory writer, which offers a snapshot of what it retains (`GetRetainedEvents()`).

## Quick start

<!-- sample: ef-reader -->
```csharp
public static EfAuditReader<HostDbContext> CreateReader(string readConnectionString)
{
    // Create the reader once and share it. A pooled factory saves a new context on every read, and one of its own, beside the
    // writer's, keeps the two apart. Disposal of the factory is the host's.
    PooledDbContextFactory<HostDbContext> factory = new(
        new DbContextOptionsBuilder<HostDbContext>().UseSqlite(readConnectionString).Options);

    return new EfAuditReader<HostDbContext>(factory, new EfAuditReaderOptions { MaxConcurrentReads = 8, ReadTimeout = TimeSpan.FromSeconds(5) });
}
```

`HostDbContext` is the host's context with `AddWeb3Auditing`, as in [the writer's quick start](ef-writer.md#quick-start). The sample needs `using Microsoft.EntityFrameworkCore.Infrastructure;`.

<!-- sample: ef-read-rows -->
```csharp
public static async Task<List<string>> ListAnOperationAsync(EfAuditReader<HostDbContext> reader, string trustedScope, string operationId)
{
    List<string> lines = [];
    string? cursor = null;
    do
    {
        // The scope comes from the authenticated principal, never from the request. Dispose every page.
        using AuditRowPage page = await reader.ReadRowsByOperationAsync(trustedScope, operationId, cursor: cursor);
        if (page.Status != AuditReadStatus.Success)
        {
            // A refused read says nothing about what is stored. It is not an empty result, and reading its contents throws.
            throw new InvalidOperationException("The audit read failed: " + page.Status);
        }

        for (int i = 0; i < page.Count; i++)
        {
            AuditRow row = page[i];

            // GetEventId allocates a string. row.EventIdUtf8 costs nothing and is valid until the page is disposed.
            lines.Add($"{row.ItemOrdinal} {row.Kind} {row.Disposition} {row.GetEventId()}");
        }

        cursor = page.NextCursor;
    }
    while (cursor is not null);

    return lines;
}
```

<!-- sample: ef-read-event -->
```csharp
public static async Task<Web3AuditEvent?> FindAsync(EfAuditReader<HostDbContext> reader, string trustedScope, string eventId, CancellationToken cancellationToken)
{
    // Every column of the row is checked against its canonical record before the event is returned.
    AuditEventPage page = await reader.ReadEventAsync(trustedScope, eventId, cancellationToken);
    if (page.Status != AuditReadStatus.Success)
    {
        throw new InvalidOperationException("The audit read failed: " + page.Status);
    }

    return page.Events.IsEmpty ? null : page.Events[0];
}
```

## The queries

There are three, each with two kinds of result. Every query takes the scope first and a `CancellationToken` last. All orders are ascending.

| Query | Rows | Validated events | Order |
| --- | --- | --- | --- |
| One event by scope and event ID | `ReadRowAsync` | `ReadEventAsync` | n/a |
| An operation's events, optionally from one item ordinal to another, both included | `ReadRowsByOperationAsync` | `ReadEventsByOperationAsync` | item ordinal, then event ID |
| A scope's events from a time (included) to a later time (excluded) | `ReadRowsByTimeAsync` | `ReadEventsByTimeAsync` | observation time, then event ID |

A point lookup returns a page with one item or none. "None" means that the scope holds no such event: an event of another scope looks the same, and the package authorises no one.

Each query has an index: the primary key, (`scope`, `operation_id`, `item_ordinal`, `event_id`) or (`scope`, `observed_at_ms`, `event_id`). Tests assert, on both providers, the plan of every command the reader sends.

The paged methods take `pageSize` and `cursor` first among their optional arguments; the item ordinal bounds of a by-operation read come after them.

## Rows and validated events

**Rows** (`AuditRowPage`) carry every column except `record`. Use them to list and filter. The page compares the scope, and the event ID or operation ID asked for, with each stored row. **It does not validate the other values**: they are stored text, and whoever can update the table chooses them. Only their shape is checked: a NULL where the table forbids one, a name outside its vocabulary, a number out of range, an identifier that is empty or over 64 UTF-8 bytes, a fingerprint that is not 16 lower-case hexadecimal digits, a BLOB or `bytea` where text belongs, or on SQLite anything but an integer in a number column, fails the read as `CorruptRecord` (a later schema version as `UnsupportedSchemaVersion`). Which characters an identifier holds, and whether the values go together, are not checked: a producer can hold a line break, and a decision can have no disposition.

**Validated events** (`AuditEventPage`) are `Web3AuditEvent` objects rebuilt from `record`. The record must be exactly the bytes the package writes for that event, and every column, the fingerprint and the schema version included, must agree with it; otherwise the read is `CorruptRecord`. This detects damage, not tampering: a person who can update a row can write a consistent one. A record is about 130 to 3,300 bytes per row, so these pages are smaller.

### A page of rows and its lifetime

A page keeps the identifiers as UTF-8 in one buffer from a shared pool, so that on PostgreSQL decoding a further row allocates nothing. That has a cost the host must respect.

- **Dispose every page.** Disposal clears the buffer and returns it to the pool. A second disposal does nothing.
- **Do not keep a span.** Reading a row after disposal throws `ObjectDisposedException`, but a `ReadOnlySpan<byte>` taken before is not revoked, and the buffer then holds other data, possibly another scope's. Copy what you keep, or call the methods that return strings.
- **Do not dispose a page while another thread reads it.**

On SQLite the provider materialises every text value as a string, so a row costs its strings there.

### What a damaged or hostile table can cost

Whoever can update the table can also store very large values. Every read of `EfAuditReader<TContext>` takes no more of a value than it needs to refuse it: on SQLite, which types no column strictly, the query replaces a text column that is longer than twice what the package writes, in bytes of the database's encoding (`record` over 8,192, an identifier over 128, a name or the fingerprint over 32), so that a UTF-16 database is still read; a value between the limit and that bound is loaded and then refused. On PostgreSQL, whose column types bound the other text, `record` is cut to one character over its limit. What stays unbounded:

- **A host that widens a PostgreSQL column** beyond the package's types loses that column's bound.
- **The database still reads the whole value** to measure or cut it.
- **The writer's resolution read** is not a read of this class: it is an EF Core query that takes `record` whole ([EF Core writer](ef-writer.md)).

## Paging

A page with `HasMore` carries `NextCursor`. Pass it to the same query with the same arguments to read the next page.

A complete walk returns, **exactly once and in order, every row of the range that was committed before the walk's first page began**. That is all it promises:

- Each page is a separate statement, so a walk is not a snapshot. A row committed during the walk appears only if it sorts after the cursor.
- A row committed later whose position sorts before the cursor is not returned by that walk. A new walk returns it.
- **This is not a way to follow new rows.** `observed_at_ms` is the host's own statement: it can be far older than the insert, and it is not a causal order.

The order is the database's, with each column's collation. On a table made by the helper or the script the order of identifiers is by bytes (SQLite's default, and the collation `C` on PostgreSQL). Do not compare it with .NET's ordinal order: the two differ for some characters outside the Basic Multilingual Plane.

A cursor holds a position only: a version, the kind of query and the last row's time or item ordinal and event ID. **It carries no scope**, so a cursor from one scope used with another selects a position inside the other. A cursor of the other kind of paged query, or text that is not a well-formed cursor, gives `InvalidCursor`. It is not signed, so a changed cursor that is still well formed is accepted and selects another position: `shortcut: the package holds no key material, so a tampered cursor can only move the position inside the caller's own scope, which the caller can already read; upgrade if a host must stop a client skipping rows.`

A stored event ID that is not a valid identifier cannot be put in a cursor: the page that would need one is `CorruptRecord`. A cursor is for reading on, not for keeping: a later release may answer an older one with `InvalidCursor`.

**A process that reads the table needs the writer's globalisation mode.** A process in .NET invariant globalization mode admits [no non-ASCII identifier](event-reference.md#identifiers). A row with such an event ID, written by a process with globalisation support, is returned in a page of rows, but no cursor can be made from it, so a page that would have to end on it is `CorruptRecord` and a walk cannot pass it at that page size. A validated read of the row is `CorruptRecord` too, and a request that names a non-ASCII scope or ID throws `ArgumentException`. The row is not damaged: read it with globalisation support.

## Limits and settings

| Limit | Value | Constant |
| --- | ---: | --- |
| Default rows in a page | 100 | `EfAuditReaderOptions.DefaultPageSize` |
| Most rows in a page | 1,000 | `EfAuditReaderOptions.LargestPageSize` |
| Default events in a validated page | 50 | `EfAuditReaderOptions.DefaultEventPageSize` |
| Most events in a validated page | 200 | `EfAuditReaderOptions.LargestEventPageSize` |
| Longest time range, in days | 31 | `EfAuditReaderOptions.LargestTimeRangeDays` |
| Longest cursor, in characters | 128 | `EfAuditReaderOptions.LargestCursorLength` |
| Most reads using the database at once | 64 | `EfAuditReaderOptions.LargestMaxConcurrentReads` |
| Most reads waiting | 1,024 | `EfAuditReaderOptions.LargestMaxWaitingReads` |
| Longest read timeout, in seconds | 60 | `EfAuditReaderOptions.LargestTimeoutSeconds` |

A number outside its bounds throws `ArgumentOutOfRangeException` before any context exists. It is never adjusted.

| Setting | Type | Default | Rule |
| --- | --- | --- | --- |
| `MaxConcurrentReads` | `int` | `DefaultMaxConcurrentReads` (8) | 1 to the largest. |
| `MaxWaitingReads` | `int` | `DefaultMaxWaitingReads` (64) | 0 to the largest. A read beyond both is `Saturated`, having created no context. |
| `ReadTimeout` | `TimeSpan` | `DefaultTimeoutSeconds` (5 seconds) | Positive, at most the largest. It covers the whole call, waiting included, and is, rounded up to whole seconds, the command timeout. |
| `Logger` | `ILogger?` | `null` | Where the reader warns of refused reads (`StorageUnavailable` among them, not those the caller cancelled), integrity violations and reads over a second ([Logging](logging.md#warnings-from-the-writers-and-the-reader)). `null` logs nothing. |

## Outcomes and errors

A failure at run time is never an exception from the read call: the call returns a page with a status. Check `Status` before reading anything else: **a refused read says nothing about what is stored.**

| Status | Meaning |
| --- | --- |
| `Success` | The read ran. An empty page means that nothing matched. |
| `Saturated` | The reader already holds its limit of reads. Retry later with backoff. |
| `Timeout` | The reader's own timeout expired. |
| `Cancelled` | The caller's token was cancelled. |
| `InvalidCursor` | The cursor is not a well-formed cursor for this kind of query. A changed one can still be well formed, and is then accepted. |
| `CorruptRecord` | A stored row is not one this version of the package writes. |
| `UnsupportedSchemaVersion` | A stored row names a later schema version; it was not interpreted. |
| `IntegrityViolation` | The database returned a row that does not match the request exactly ([isolation](#scope-isolation)). |
| `StorageUnavailable` | The factory, the context's `OnConfiguring` or `OnModelCreating`, the connection or the query failed. |

With any status but `Success` the page is refused, and reading what it says of results throws `InvalidOperationException`: `Count`, the indexer, `HasMore` and `NextCursor` of an `AuditRowPage`, and `Events`, `HasMore` and `NextCursor` of an `AuditEventPage`. `Status` works, and so does the disposal of a page of rows. This keeps an outage from reading as "no such event" or "no more pages": a check such as "is there already a decision for this operation" must not pass because the database could not be read. The message names the status and nothing of the request or of a row. Code that reads every property of a page, such as a serialiser, a logger that takes objects apart or a debugger, meets the same exception on a refused one, so hand on the status and what you took from the page, not the page. This applies from version 0.2.0: 0.1.0 answers there with no rows or events and no next page ([in 0.2.0](compatibility-and-versioning.md#in-020)).

A caller's mistake throws before any context exists: `ArgumentNullException`; `ArgumentException` naming the parameter and rule, never the value, for an identifier the [event's rules](event-reference.md#identifiers) reject; and `ArgumentOutOfRangeException` for a number or a range outside its bounds. A misconfiguration throws `InvalidOperationException`: an ambient `System.Transactions` transaction synchronously; through the returned task, a context that already has a transaction, a provider other than the two, a model without `Web3AuditRecord`, or one that gives it a query filter or a value converter (the reader's own commands would apply neither). A conversion declared by the provider type alone, such as `HasConversion<byte[]>()` on a property or a convention for every property of a type, is a value converter too, and so is one that EF Core adds for a column type, such as `bigint` for the item ordinal on PostgreSQL. These two are looked for only on the columns the reader takes, so a property of your own that EF Core converts by default (an enum or a `Uri`, say) does not stop a read. The reader refuses both from version 0.2.0: 0.1.0 accepts such a model, and with a converted text column a read can report a stored event as absent on SQLite, or fail (`StorageUnavailable` or `CorruptRecord`) on PostgreSQL ([in 0.2.0](compatibility-and-versioning.md#in-020)). **Limits:** a compiled model generated without the Native AOT option stores no type mapping, so a conversion that EF Core adds for a column type is not refused in two kinds of publish. Under Native AOT no mapping can be built and the model is accepted. In a trimmed application building it can fail (seen on PostgreSQL with `bigint` for the item ordinal), and every read is then `StorageUnavailable` instead of the exception. A converter that the model names and a declared provider type are refused in both ([compiled models](#compiled-models-trimming-and-native-aot)). EF Core runs the host's `OnConfiguring` and `OnModelCreating` at the read's first use of the context: an `InvalidOperationException` from them throws in the same way, so does a `MissingMemberException` from that first use (a trimmed application with no compiled model can raise one), and any other exception is `StorageUnavailable`, `Timeout` or `Cancelled` like another failure. This applies from version 0.2.0: in 0.1.0 any exception from them escapes as it is ([in 0.2.0](compatibility-and-versioning.md#in-020)). No message or status carries a scope, identifier, cursor, SQL text, stored value or provider message.

A read returns no receipt. It shows what its statement saw. It proves neither durability nor that a decision was made; a row staged with `StageWeb3Audit` is there only if the host's transaction committed, and a read cannot tell it from the writer's. On a replica a row can lag, so a host that has just seen COMMITTED must not expect it there.

## Scope isolation

**The scope is the host's authorisation decision.** Derive it from the authenticated principal. Never take it from request input.

The reader does not trust the database's string comparison. A case-insensitive column (SQLite `NOCASE`, a PostgreSQL non-deterministic collation) can equate `acme` with `Acme` or with fullwidth letters. The writer fails closed there ([collation](ef-writer.md#the-schema)), but a `WHERE scope = ...` would return another tenant's rows. So the reader compares the scope of every row that it would return, and the event ID or operation ID the query filtered on, byte for byte with the requested value, and checks that time and item ordinal lie in the requested range. A row that differs is never returned: the whole read is `IntegrityViolation`. An absent event under such a column can therefore show as `IntegrityViolation` when another scope or key has an equated one.

**Count the violations.** `EfAuditReader<TContext>.IntegrityViolations` is the number of reads that met such a row, since the reader was created. None of them returns a row or an event. The status is `IntegrityViolation`, unless disposing the database reader or command then fails too: it is then `StorageUnavailable`, `Timeout` or `Cancelled`, the read is counted all the same, and its warning, if it has one, is 3000 and not 3001. The one row read past a full page, to tell whether there is more, is not checked; the next page meets it. Watch the count, or the warning [3001](logging.md#warnings-from-the-writers-and-the-reader): a value above zero needs looking into. The property is there from version 0.2.0 and needs no `Logger`; unlike the warning it counts each of these reads. No other refusal is counted. The count belongs to one reader instance and starts at zero, so keep the reader for the life of the application, and add the counts up if you have several.

Every value goes to the database as a parameter. A command's text is built from constants and from the table and column names of the host's EF model, delimited by the provider, so a model that puts the table in a PostgreSQL schema (with `HasDefaultSchema`, or `ToTable`) is followed. A factory may hand out contexts with different models, for example one schema per tenant: each model has its own texts.

**Stored text is untrusted.** Do not log, render or forward a row's values as if they were checked; a stored string can contain control characters written to forge a log line. Do not turn on EF Core's sensitive data logging on the audit context: the parameter values are identifiers and, for the writer, the whole record ([why](ef-writer.md#sensitive-data-logging)).

## Behaviour by provider

- **PostgreSQL** honours cancellation and the read timeout while a statement is in the server (tested with a locked table).
- **SQLite** runs the async calls synchronously: a read blocks its calling thread, and the command timeout bounds only the wait for a lock. The token and `ReadTimeout` are looked at when a command starts and before each row, not while SQLite is working: a running statement is not interrupted, so a read can outlast `ReadTimeout`, and ends as `Timeout` if a row is still to be asked for. A token cancelled before the call returns `Cancelled` without a context. Use it for development, tests and single-process hosts.

## Running it under load

- **Use a pooled context factory**, such as `PooledDbContextFactory<TContext>` or the pooled registration of EF Core's dependency injection extensions. A new context costs tens of kilobytes on every read. The reader leaves nothing on a context: no tracked entity, no command timeout, no open connection (tested).
- **Give reads their own factory** (its own connection pool or data source, or a replica), and keep `MaxConcurrentReads` plus the writer's `MaxConcurrentWrites` below the connection pool's size (Npgsql's `Maximum Pool Size` is 100 by default). Each limit belongs to one instance, so where several readers or writers share a pool, add all their limits up. A read flood that exhausts a shared pool makes writes fail with `StorageUnavailable`.
- **Rate-limit per scope.** The admission limit is per reader, so one tenant can fill every slot.
- **What the package does not set:** it holds no connection-string option. Npgsql's `Max Auto Prepare` is the host's choice; behind a transaction-mode pooler it needed [`No Reset On Close=true`](ef-writer.md#a-transaction-mode-pooler) too in the setup tried.
- **What EF Core does not see.** Every read, of rows or of validated events, is the reader's own command on the context's connection. EF Core's command interceptors, command logging and execution-strategy retries do not apply to it; connection interceptors do.
- **No statistics type or tracing** of reads is built; the one count is of [integrity violations](#scope-isolation). With a `Logger` set, refused reads (not those the caller cancelled), integrity violations and slow reads are [logged as warnings](logging.md#warnings-from-the-writers-and-the-reader); a successful read is logged only if it is slow.

The reader keeps no thread, timer or queue of its own, apart from the runtime's timer behind the read timeout.

What a read allocates and how long it took on one machine, against the approved budgets, is on [the performance page](performance.md#reads-and-the-ef-write-on-postgresql). The allocation budgets are of PostgreSQL with a pooled factory and were measured on loopback: a read whose rows arrive in pieces allocates more, so over a real network they may not be met. The test suite holds only some of them.

## Compiled models, trimming and Native AOT

A compiled model (`dotnet ef dbcontext optimize`) makes a host's first use of its context faster. It is the host's to generate, from the host's context, and to regenerate whenever the model changes; a context with its own `IModelCacheKeyFactory` cannot have one. The writer and reader work with one (tested on SQLite). It does not make a read faster after start-up.

EF Core is not trim or Native AOT safe, so the reader's constructor carries `RequiresUnreferencedCode` and `RequiresDynamicCode`. A publish by hand on linux-x64 with SQLite showed that with a compiled model every read of the reader works when trimmed or compiled ahead of time, the validated point lookup included. The writer's resolution read, an EF Core query, fails under Native AOT, where it needs EF Core's query precompilation (not tried). Without a compiled model every call fails there. Details are in [compatibility](compatibility-and-versioning.md#trimming-and-native-aot). Nothing is claimed for PostgreSQL there.

Under Native AOT, a model that `dotnet ef dbcontext optimize --nativeaot` wrote lets the reader look for every [conversion it refuses](#outcomes-and-errors). With one written without that option, a conversion that EF Core adds for a column type is not seen. The same holds wherever the runtime's dynamic code support is switched off, such as a `dotnet run` of a project that sets `PublishAot`. A trimmed application with a model written without the option has the [limit above](#outcomes-and-errors) too.

Next: [EF Core writer](ef-writer.md), [Migrations](migrations.md), [Privacy and data handling](privacy-and-data-handling.md#the-ef-core-table).
