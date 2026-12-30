# Errors and outcomes

Two kinds of failure exist, and they are reported differently.

- **A caller or programming error** throws. It happens while building an event, configuring a writer or passing a null. Nothing is created or stored.
- **A write outcome** is a receipt. The writer reports cancellation, conflict and oversize as FAILED receipts, not exceptions, so the caller can tell that nothing was stored without a `try` block.

For question-led help see [Troubleshooting](troubleshooting.md).

## Exceptions

### `Web3AuditEvent` constructor

| Condition | Exception | `ParamName` |
| --- | --- | --- |
| A required string (`scope`, `producer`, `eventId`, `operationId`, `attemptId`) is `null` | `ArgumentNullException` | The parameter |
| `kind` is `None` or undefined; `disposition`, `comparison`, `observedOutcome` or `expectationLink` is undefined | `ArgumentOutOfRangeException` | The parameter |
| `itemOrdinal` is negative | `ArgumentOutOfRangeException` | `itemOrdinal` |
| `observedAt` is `default` or precedes 1970-01-01 UTC | `ArgumentOutOfRangeException` | `observedAt` |
| An identifier is empty, over 64 UTF-8 bytes, outside the allowlist, not in Normalization Form C, long-hex-like or credential-marker-like (non-ASCII identifiers also fail under invariant globalization) | `ArgumentException` | The parameter |
| An optional identifier is an empty string | `ArgumentException` | The parameter (pass `null` for absent) |
| A code or evidence list has too many elements, a `null` element or a duplicate | `ArgumentException` | `findingCodes`, `gapCodes` or `evidenceReferences` |
| A code is empty, over 48 characters, not ASCII or long-hex-like (credential markers are not checked in codes) | `ArgumentException` | The list parameter |
| `parentEventId` equals `eventId` | `ArgumentException` | `parentEventId` |
| Verification with a disposition other than `None` or `NotRun` | `ArgumentException` | `disposition` |
| Decision with `Disposition.None` | `ArgumentException` | `disposition` |
| Outcome without `parentEventId` (the constructor checks the form, not that the parent exists) | `ArgumentException` | `parentEventId` |
| Outcome without an `observedOutcome`; a non-outcome with one | `ArgumentException` | `observedOutcome` |
| A non-decision with `actionWithheld: true` | `ArgumentException` | `actionWithheld` |
| An outcome with a disposition, comparison, expectation link or expectation, policy, facts, engine or pack reference | `ArgumentException` | `kind` |

A rejected event is never created, so a rejected value can never reach a writer. The messages never contain the value; that includes a negative item ordinal from version 0.2.0, which 0.1.0 puts in the message ([in 0.2.0](compatibility-and-versioning.md#in-020)). If a hot path cannot allow a throw, validate first or catch `ArgumentException` at the boundary:

<!-- sample: reject-invalid -->
```csharp
public static bool TryBuildVerification(string scope, string eventId, out Web3AuditEvent? entry)
{
    try
    {
        entry = new Web3AuditEvent(
            Web3AuditEventKind.Verification,
            scope,
            "security.engine",
            eventId,
            "op-0003",
            0,
            "attempt-1",
            DateTimeOffset.UtcNow);
        return true;
    }
    catch (ArgumentException)
    {
        // Nothing was created. The rejected value is not in the exception message.
        entry = null;
        return false;
    }
}
```

Dropping the audit record because the event could not be built is an evidence gap. Surface it through a separate health signal and, for a route that requires audit, withhold the action.

### `MemoryAuditWriter`

| Condition | Exception |
| --- | --- |
| `options` is `null` | `ArgumentNullException` |
| `MaxEvents` or `MaxTotalBytes` is zero or negative, or `MaxEventBytes` is below 128 | `ArgumentOutOfRangeException` (parameter names the setting) |
| `MaxEventBytes` is larger than `MaxTotalBytes` | `ArgumentOutOfRangeException` (parameter `options`) |
| `WriterId` is not a valid identifier | `ArgumentException` |
| `WriteAsync` with a `null` entry | `ArgumentNullException`, thrown before anything is returned |

`WriteAsync` does not throw for cancellation, duplicates, conflicts or size. It returns a receipt.

### `LogMirrorAuditWriter`

| Condition | Exception |
| --- | --- |
| `options` or its `LoggerFactory` is `null` | `ArgumentNullException` |
| `Content` is not a defined value | `ArgumentOutOfRangeException` (parameter `Content`) |
| `WriterId` is not a valid identifier | `ArgumentException` |
| `WriteAsync` with a `null` entry | `ArgumentNullException`, thrown before anything is returned |

An exception from the factory while it creates the logger reaches the caller of the constructor. `WriteAsync` does not throw for the logger: what it throws becomes an UNKNOWN receipt ([below](#receipt-outcomes-from-the-log-mirror)).

### `JsonlAuditWriter`

| Condition | Exception |
| --- | --- |
| `options` is `null` | `ArgumentNullException` |
| `DirectoryPath` is `null` | `ArgumentNullException` (parameter `DirectoryPath`) |
| `DirectoryPath` is empty or white space; `WriterId` is not a valid identifier | `ArgumentException` |
| `MaxEventBytes` is below 128, `MaxFileBytes` is below `MaxEventBytes` plus one, `MaxTotalBytes` is below `MaxFileBytes`, `MaxFileAge` is not positive, `MaxWaitingWrites` is negative or `RecentKeyWindow` is not positive | `ArgumentOutOfRangeException` (parameter names the setting) |
| On Unix, others may write to the directory, or its group may and `AllowGroupWritableDirectory` is `false` ([permissions](jsonl-writer.md#permissions); from version 0.2.0) | `IOException`, before anything is created in it |
| The directory or the lock file may not be used for lack of permission, or is on a read-only file system | `UnauthorizedAccessException`, or `IOException` for a read-only file system. On Unix, from version 0.2.0, the message names the full path and what to do ([what a refusal says](jsonl-writer.md#what-a-refusal-says)) |
| Another writer owns the directory, or the directory or lock file cannot be created, or the directory cannot be listed | `IOException`, or `UnauthorizedAccessException` for a permission failure. The lock is released and nothing is written |
| The lock file is a named pipe or a link to one, or the newest audit name that is not empty is a link to one ([pipes](jsonl-writer.md#pipes-and-other-special-files); from version 0.2.0; 0.1.0 can block here) | `IOException`. The lock is released and nothing is written. For a pipe that the process may not both read and write: `UnauthorizedAccessException` at the lock file, and no exception under the newest name, where the writer starts with `IsDegraded` |
| `WriteAsync` with a `null` entry | `ArgumentNullException`, thrown before anything is returned |
| `WriteAsync` after `Dispose` | `ObjectDisposedException`, thrown before anything is returned |

All option checks run before the directory is touched. `WriteAsync` does not throw for storage trouble: a file that cannot be opened is a FAILED receipt and a failure during the write is an UNKNOWN one ([below](#receipt-outcomes-from-the-jsonl-writer)).

### `EfAuditWriter<TContext>` and `EfAuditWriterOptions`

| Condition | Exception |
| --- | --- |
| `contextFactory` or `options` is `null` | `ArgumentNullException` |
| `MaxEventBytes` is below 128, `MaxConcurrentWrites` is not positive, `MaxWaitingWrites` is negative, or `CommandTimeout` or `ResolutionTimeout` is not positive or exceeds `int.MaxValue` milliseconds | `ArgumentOutOfRangeException` (parameter names the setting). All checks run before the factory is used. |
| `WriterId` is not a valid identifier | `ArgumentException` |
| `WriteAsync` with a `null` entry | `ArgumentNullException`, thrown before anything is returned |
| `WriteAsync` while `Transaction.Current` is not null (an ambient `TransactionScope`) | `InvalidOperationException`, thrown before anything is returned and before anything else (before the token, the size and admission are looked at). Nothing was stored. |
| The factory returns a context that already has a transaction (`Database.CurrentTransaction`) | `InvalidOperationException` from the returned `ValueTask`. The context is disposed and nothing was stored. |
| The factory's context has changes that are not saved (`ChangeTracker.HasChanges()`) | `InvalidOperationException` from the returned `ValueTask`. The context is disposed and nothing was stored, neither the audit row nor the changes. From version 0.2.0; 0.1.0 commits the changes with the audit row ([in 0.2.0](compatibility-and-versioning.md#in-020)). |
| The factory's context is enlisted in a `System.Transactions` transaction (`Database.GetEnlistedTransaction`), looked at after the connection is opened and before the save | `InvalidOperationException` from the returned `ValueTask`, never a receipt. No INSERT is sent and the context is disposed. From version 0.2.0; 0.1.0 does not check this ([in 0.2.0](compatibility-and-versioning.md#in-020)). |
| The context's model does not include `Web3AuditRecord` (no `AddWeb3Auditing`) | `InvalidOperationException` from the returned `ValueTask`. Nothing was stored, and no resolution read follows. |
| `StageWeb3Audit` with a null argument, a model without the table, or a key already tracked on that context | `ArgumentNullException` or `InvalidOperationException` |

These `InvalidOperationException`s are misconfigurations and are loud on purpose: they are not storage failures. A context that has no database provider configured, or whose model cannot be built for a reason reported as `InvalidOperationException`, throws it through the returned `ValueTask` too. EF Core runs the host's `OnConfiguring` and `OnModelCreating` at the writer's first use of the context: an `InvalidOperationException` from them is thrown in the same way, so is a `MissingMemberException` from that first use (a trimmed application with no compiled model can raise one), and any other exception (a secret store that does not answer, for example) is FAILED / `StorageUnavailable`, or `Cancelled` when the caller cancelled, with nothing stored. This applies from version 0.2.0: in 0.1.0 any exception from them escapes as it is ([in 0.2.0](compatibility-and-versioning.md#in-020)). Every failure of the database itself is a receipt: a failure before the save is FAILED, a failure of the save is settled by one read ([the rule](ef-writer.md#the-one-resolution-rule)) into COMMITTED, ACCEPTED, FAILED or UNKNOWN.

### `AuditReceipt`

The public constructor is for writers: `AuditReceipt(status, reason, writerId, entry)`. It throws `ArgumentNullException` for a null `writerId` or `entry`, `ArgumentOutOfRangeException` for an undefined status or reason, and `ArgumentException` for an invalid `writerId` or an incoherent pair (parameter `reason`). The message names only the two enum values. `IsBoundTo` throws `ArgumentNullException` for a null argument. `IsCommittedFor` does so only when the status is COMMITTED: for any other status it returns false without looking at its arguments.

#### Which reasons each status allows

This table is the single source for the coherence matrix, and `DocumentationTests` checks it against the constructor. The rule behind it: FAILED means **this append stored nothing**, so it allows every reason that says so. UNKNOWN means the append **may** have been stored, so it carries no reason. COMMITTED means it was stored (or an identical event already was). ACCEPTED means it was stored or handed on (or an identical event already was): the [log mirror](#receipt-outcomes-from-the-log-mirror) answers it when the logger call returned, which does not mean stored.

| Status | Allowed reasons |
| --- | --- |
| COMMITTED | `None`, `Retained`, `DuplicateRetry` |
| ACCEPTED | `None`, `Retained`, `DuplicateRetry` |
| FAILED | `None`, `Cancelled`, `Conflict`, `EventTooLarge`, `Saturated`, `StorageUnavailable` |
| UNKNOWN | `None` |

### `EfAuditReader<TContext>` and `EfAuditReaderOptions`

A read returns a page with an `AuditReadStatus`, not a receipt; reading the results of a refused page throws `InvalidOperationException`. [Reading the audit table](reads.md#outcomes-and-errors) owns the statuses and the exceptions.

## Receipt outcomes from the memory writer

| Status | Reason | Stored by this append? | What the caller should do |
| --- | --- | --- | --- |
| ACCEPTED | `Retained` | Yes | Treat as best-effort evidence only. |
| ACCEPTED | `DuplicateRetry` | No, already held | Treat as success for an idempotent retry. Remember that eviction ends this protection. The retry rule is in [Memory writer](memory-writer.md#retrying-safely). |
| FAILED | `Cancelled` | No | The action must not rely on this record. Retry with a live token if the route needs one. |
| FAILED | `Conflict` | No | A different event owns this scope and event ID. Fix the caller. If you rebuilt the event for a retry, send the original object instead. If it is a genuinely new event, give it a new event ID. Do not resend the conflicting event unchanged. |
| FAILED | `EventTooLarge` | No | Reduce the event or raise the limit. Do not retry unchanged. |

The memory writer never returns the next two reasons: it has no admission limit and no storage to lose. A writer with a bounded queue or real storage can, and the [JSONL writer](#receipt-outcomes-from-the-jsonl-writer) does.

| Status | Reason | Stored by this append? | What the caller should do |
| --- | --- | --- | --- |
| FAILED | `Saturated` | No | The writer is at its admission limit and refused the append before building or touching anything. Retry later with backoff, or withhold if the route requires audit. Do not retry in a tight loop. |
| FAILED | `StorageUnavailable` | No | The storage could not be used (a file or connection failed before anything that could leave the event stored was sent). Nothing was stored. Withhold if the route requires audit, raise a health signal and retry later. A failure after a write may have reached the storage is UNKNOWN, not this. |

A durable writer may also return FAILED with reason `None`, and UNKNOWN after a timeout or a lost acknowledgement. Handle UNKNOWN as "may or may not be stored": do not assume either. Reconcile by scope and event ID on an authoritative store.

## Receipt outcomes from the log mirror

The [log mirror](logging.md#receipts) returns ACCEPTED / `Retained` when the logger call returned, FAILED / `Cancelled` for a cancelled token, FAILED / `StorageUnavailable` when `Information` is disabled for its category and UNKNOWN when the logger threw. **ACCEPTED there means handed to the logging pipeline, not stored.** It never returns COMMITTED, `DuplicateRetry`, `Conflict`, `EventTooLarge` or `Saturated`. Do not act on its receipt and do not retry to make it authoritative: it is a copy for diagnostics.

## Receipt outcomes from the JSONL writer

The [JSONL writer](jsonl-writer.md) returns every pair the memory writer does, with ACCEPTED meaning "the line was written and flushed to the operating system", and three more that the memory writer cannot reach. It never returns COMMITTED. The full table of when each occurs is in [the JSONL page](jsonl-writer.md#receipts); these are the three and what to do.

| Status | Reason | When it occurs | What the caller should do |
| --- | --- | --- | --- |
| FAILED | `Saturated` | More writes are in progress than the writer plus `MaxWaitingWrites` waiting writes. The call returned at once, having built nothing and touched no file. | Retry later with backoff. Do not retry in a tight loop. Withhold the action if the route requires audit, and raise a health signal. Consider a larger `MaxWaitingWrites` only if the burst is short: a larger bound holds more blocked callers. |
| FAILED | `StorageUnavailable` | The writer could not open the next file (missing or read-only directory, full disk at creation, a permission change) so **no byte of this append was written**. | The same event can be written again once the cause is fixed. Withhold the action if the route requires audit, and raise a health signal. |
| UNKNOWN | (none) | A failure during or after the write call (the write itself, or the flush to the operating system). The line may be complete, partial or absent. The writer abandons the file, starts a new one at the next write and reports `IsDegraded`. | Do not assume either outcome. Reconcile by scope and event ID in the files, or write the same event again: the files may then hold it twice, and a reader collapses duplicates by key ([Reading the files](jsonl-writer.md#reading-the-files)). Withhold the action if the route requires audit. |

A JSONL receipt never opens a durable gate: its writer reports `BestEffortPersistent`, so `IsCommittedFor` is false for every receipt it issues.

## Receipt outcomes from the EF Core writer

The [EF Core writer](ef-writer.md) returns every pair the memory writer does, plus COMMITTED, `Saturated`, `StorageUnavailable` and UNKNOWN. Its `DuplicateRetry` can name the row that the same call stored, when the acknowledgement of its save was lost, so do not count it as proof that an earlier call recorded the event. The full table of when each occurs is in [the EF page](ef-writer.md#receipts). COMMITTED and ACCEPTED differ only in whether durability was established for the write, so a caller that must act on durable evidence checks `IsCommittedFor` and treats ACCEPTED like any non-durable receipt. What to do with the others:

| Status | Reason | When it occurs | What the caller should do |
| --- | --- | --- | --- |
| COMMITTED | `Retained` or `DuplicateRetry` | The save succeeded (or a save that failed or reported no row written was settled by finding an identical record) and durability is established: SQLite with `synchronous` FULL or EXTRA (with a `delete` journal only EXTRA), a journal mode of `delete`, `truncate`, `persist` or `wal`, a file database and the audit table in that main database; PostgreSQL with `StrictDurabilityCheck`, `synchronous_commit` other than `off` and `fsync` and `full_page_writes` on; or, where the writer makes no check (another provider, and PostgreSQL without that option), the host set `AssertDurableCommit`, on whose word alone the receipt then rests. The writer cannot check the file system or the disk's write cache, and says nothing about a replica. | This is the only receipt that opens a durable gate, through `IsCommittedFor`. |
| ACCEPTED | `Retained` or `DuplicateRetry` | The row is stored but durability could not be verified (SQLite `synchronous` of `OFF` or `NORMAL`, a journal mode of MEMORY or OFF, a `delete` journal with `synchronous` FULL, an in-memory database, an audit table that is only in an attached database or is shadowed by a `TEMP` table or view; with `StrictDurabilityCheck` a PostgreSQL `synchronous_commit`, `fsync` or `full_page_writes` off; or, where the writer checks nothing, no assertion). | Treat as non-durable evidence. A route that requires durable evidence withholds. Fix the database settings; where the writer checks nothing, assert them or on PostgreSQL turn the check on. |
| FAILED | `Saturated` | More writes than `MaxConcurrentWrites` plus `MaxWaitingWrites` are inside. The call returned at once and created no context. | Retry later with backoff, or withhold. Do not retry in a tight loop. |
| FAILED | `StorageUnavailable` | The factory, the context's `OnConfiguring` or `OnModelCreating`, the connection, the durability check or with the strict PostgreSQL check the transaction failed **before the save began**. Nothing was inserted. | The same event can be written again once the cause is fixed. Withhold if the route requires audit and raise a health signal. |
| FAILED | `Conflict` | A save failed or reported no row written, and the stored record under the key is different (or a case-insensitive column made two distinct keys collide). | A different event owns this key. Fix the caller. If you rebuilt the event for a retry, send the original object instead; if it is a genuinely new event, give it a new event ID. Do not resend the conflicting event unchanged. See [collation](ef-writer.md#the-schema). |
| FAILED | `Cancelled` | The token was cancelled before the save began, or while waiting for a slot. | Nothing was stored. Retry with a live token if the route needs one. A cancellation after the save began is UNKNOWN or settled by the read, never this. |
| UNKNOWN | (none) | A save, or with the strict PostgreSQL check its `COMMIT`, failed (a timeout, a lost connection, a cancellation after dispatch), or a save reported no row written (a host's interceptor or `SaveChangesAsync` override; from version 0.2.0), and the one resolution read found **no row** or failed. The row may or may not exist. | Do not assume either outcome. Write the same event again: it is stored, recognised as an identical duplicate (COMMITTED or ACCEPTED / `DuplicateRetry`) or reported as a conflict. While the cause persists (a held lock, a missing table, a lost connection) the retry can be UNKNOWN again, and only a COMMITTED receipt opens a gate. Withhold if the route requires audit. An absent row is never FAILED, because the save may have committed. |

On SQLite a call can block its thread for up to `CommandTimeout` for each durability PRAGMA and for the save (and `ResolutionTimeout` again for the read after a save that failed or reported no row), and longer when code of yours adds rows to the audit save ([known limits](ef-writer.md#known-limits)): see [SQLite](ef-writer.md#sqlite).

Always check the binding as well as the status. In this sample `authoritativeWriterId` is the identity of the writer instance you hold (`MemoryAuditWriter.WriterId`, or a durable writer's configured identity), never a value read from the receipt. It checks the binding, then reads the status and reason together:

<!-- sample: handle-receipt -->
```csharp
public static string Describe(AuditReceipt receipt, string authoritativeWriterId, Web3AuditEvent entry)
{
    if (!receipt.IsBoundTo(authoritativeWriterId, entry))
    {
        return "not a receipt for this event from the authoritative writer: ignore it";
    }

    if (receipt.IsCommittedFor(authoritativeWriterId, entry))
    {
        return "committed: the writer checked the durability settings or, where it makes no check, took the host's assertion";
    }

    return (receipt.Status, receipt.Reason) switch
    {
        (AuditReceiptStatus.Accepted, AuditReceiptReason.Retained) => "stored or handed on, but not verified durable (volatile, best-effort, or a durable writer that could not verify)",
        (AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry) => "an identical event is already stored, but not verified durable (volatile, best-effort, or a durable writer that could not verify)",
        (AuditReceiptStatus.Failed, AuditReceiptReason.Conflict) => "a different event owns this scope and event ID: fix the caller",
        (AuditReceiptStatus.Failed, AuditReceiptReason.EventTooLarge) => "larger than the writer's per-event limit: this append stored nothing",
        (AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled) => "cancelled: this append stored nothing",
        (AuditReceiptStatus.Failed, AuditReceiptReason.Saturated) => "the writer is at its admission limit: this append stored nothing, so retry later with backoff",
        (AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable) => "the storage could not be used: this append stored nothing",
        (AuditReceiptStatus.Unknown, _) => "ambiguous: it may or may not be stored, so reconcile by scope and event ID",
        _ => "no specific reason: check Status; FAILED stored nothing, ACCEPTED stored it or handed it on",
    };
}
```
