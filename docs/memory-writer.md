# Memory writer

`MemoryAuditWriter` is a bounded, in-memory `IAuditWriter` for tests, local inspection and routes that explicitly accept best-effort evidence. It is small on purpose: one lock, one queue, one hash set and no background work.

It reports `Volatile` through `IAuditWriter.Durability` and its `WriterId` through `IAuditWriter.WriterId` (also public properties on the class), so a host can tell at start-up that it cannot satisfy a route that requires durable evidence ([Requiring durable evidence](durable-evidence.md#choosing-and-checking-the-authoritative-writer)). It never returns COMMITTED or UNKNOWN, and its only failure reasons are `Cancelled`, `Conflict` and `EventTooLarge`: it has no admission limit and no storage, so it never returns `Saturated` or `StorageUnavailable`.

For evidence that should survive the process, use the [JSONL writer](jsonl-writer.md) instead.

## Options and limits

`MemoryAuditWriterOptions` has four settings. The writer reads, validates and copies them once when it is created. This table is the single source for the writer limits. A test compares every row with the constant in code.

| Limit | Value | Constant |
| --- | ---: | --- |
| Default per-event limit, in canonical encoded bytes (4 KiB) | 4,096 | `MemoryAuditWriterOptions.DefaultMaxEventBytes` |
| Default events retained | 256 | `MemoryAuditWriterOptions.DefaultMaxEvents` |
| Default total retained, in canonical encoded bytes (1 MiB) | 1,048,576 | `MemoryAuditWriterOptions.DefaultMaxTotalBytes` |
| Smallest accepted per-event limit: the size of the smallest valid event | 128 | `MemoryAuditWriterOptions.MinimumEventBytes` |

| Setting | Default | Rule |
| --- | --- | --- |
| `MaxEventBytes` | see the limits table above | Not below the smallest valid event and not more than `MaxTotalBytes`. The largest canonical encoded size one event may have. |
| `MaxEvents` | see the limits table above | Positive. The most events retained at once. |
| `MaxTotalBytes` | see the limits table above | Positive. The most canonical encoded bytes retained at once, over all events. |
| `WriterId` | `null` | An identifier. `null` generates `memory:` plus a new GUID per writer. Two writers should never share an identity: see [Concepts](concepts.md#receipts-are-only-as-trustworthy-as-their-source). |

The defaults are trial values, not measured requirements, and they are per process. Smaller values are allowed for tests. An impossible setting throws `ArgumentOutOfRangeException` from the constructor: a non-positive count or total, a per-event limit above the total, or a per-event limit below 128 (no valid event is smaller, so it could never admit anything). Every valid event is below the default per-event limit (see the [event reference](event-reference.md#limits)).

## What a write does

`WriteAsync(entry, cancellationToken)`, in order:

1. A null `entry` throws `ArgumentNullException` before a task is returned.
2. A token that is already cancelled is counted and answered with `Failed` / `Cancelled`. Nothing is retained, deduplicated or evicted. A token cancelled after retention cannot unretain the event.
3. The event's canonical size is read. It is computed once, with the fingerprint, and cached on the event, so a retry or a rewrite never measures again.
4. Under one lock:
   1. If an event with the same scope and event ID is retained: identical content returns `Accepted` / `DuplicateRetry` and adds nothing. Different content returns `Failed` / `Conflict`. The original stays.
   2. If the size exceeds `MaxEventBytes`: `Failed` / `EventTooLarge`. Nothing is evicted.
   3. Otherwise the oldest events are evicted until the count and byte limits hold for the new event, the event is added and the answer is `Accepted` / `Retained`.
5. The returned task is already completed. The writer never waits and never does I/O.

The receipt is built from the event (see [Concepts](concepts.md#receipts)). What `Failed` does and does not say is defined there.

### Retrying safely

This section is the single source for the retry rule. A retry is a duplicate only if it is the **same event**: the same object, or equal in every field including `ObservedAt` to the millisecond. Keep the event and send it again. If you rebuild the event for a retry and stamp a fresh `UtcNow`, the content differs, and the writer returns `Failed` / `Conflict`. The writer cannot tell a careless rebuild from two genuinely different events that share a key.

## Eviction

Eviction is oldest first, in order of retention, under both bounds together.

- By count: with `MaxEvents = 3`, the fourth write evicts the first.
- By bytes: with a total of three events' size, the fourth equally sized write evicts the first. One byte less and only two events fit. A larger event can evict several smaller ones.
- Both can apply to one write.

An oversized event, a duplicate, a conflict and a cancelled write never evict anything.

### Eviction ends local deduplication

Deduplication and conflict detection look only at what is retained now. After an event is evicted a retry is retained as a **new** record, and a **conflicting** rewrite of the same scope and event ID is accepted. Only a writer with durable memory of the key can see across eviction. Do not use the memory writer to prove that an event was recorded exactly once. While `EvictedEvents` is zero, deduplication covers everything you wrote.

## Loss counters

`GetStatistics()` returns one immutable `MemoryAuditWriterStatistics`, taken under the same lock as every write. Counters start at zero when the writer is created and only grow. Sizes are canonical encoded bytes.

| Property | Meaning |
| --- | --- |
| `RetainedEvents`, `RetainedEncodedBytes` | Held now. |
| `AppendedEvents`, `AppendedEncodedBytes` | Events **newly retained** since creation, including those since evicted: the number of `Retained` receipts. A `DuplicateRetry` is not counted here although its receipt is also `Accepted`. |
| `EvictedEvents`, `EvictedEncodedBytes` | Events dropped to make room, oldest first. Evidence lost to this writer. |
| `DuplicateRetries` | Identical retries answered without adding a record. |
| `RejectedConflicts` | Different content for a retained scope and event ID, including the same event rebuilt with a different `ObservedAt`. |
| `RejectedOversized` | Events over `MaxEventBytes`. |
| `CancelledWrites` | Writes abandoned because the token was already cancelled. |

Two identities always hold, and every write ends in exactly one counted outcome:

```text
AppendedEvents       - EvictedEvents       == RetainedEvents
AppendedEncodedBytes - EvictedEncodedBytes == RetainedEncodedBytes
writes == Appended + DuplicateRetries + RejectedConflicts + RejectedOversized + CancelledWrites
```

## Inspection

`GetRetainedEvents()` returns an `ImmutableArray<Web3AuditEvent>`, oldest first: a copy taken under the lock (about 2 KB at 256 events). Events are immutable, so the copy is safe to keep. There is no lookup by key and no live view. The writer exposes no mutable buffer and no way to remove or replace an event. That is enough for tests and local inspection.

## Concurrency

All state changes happen under one lock, so concurrent producers and readers always see consistent bounds and counters. The lock is held for a hash lookup, a few queue operations and counter updates. There is no queue of pending writes, no background thread, no per-event `Task.Run` and no waiting. Under contention the single lock limits throughput and throughput does not scale with threads: see [Performance](performance.md) for measured figures. Each call allocates one `AuditReceipt` and one completed `Task<AuditReceipt>`.

## What it does not do

- It does not persist anything, and it never returns `Committed` or `Unknown`.
- It does not serialise events. The encoded size is a calculation, not a stored array.
- It has no `Dispose`, timers or flush, and it cannot clear or remove events. Create a new writer to start again.
- It does not check `ParentEventId`. Only the form is validated: the parent need not exist or be retained.
- It does not rate-limit, redact or encrypt. Validation happens when the event is built. See [Privacy and data handling](privacy-and-data-handling.md).

Next: [Errors and outcomes](errors-and-outcomes.md), [Requiring durable evidence](durable-evidence.md), [JSONL writer](jsonl-writer.md).
