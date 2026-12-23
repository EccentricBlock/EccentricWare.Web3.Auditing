# Memory writer

`MemoryAuditWriter` is a bounded, in-memory `IAuditWriter` for tests, local inspection and routes that explicitly accept best-effort evidence. It is small on purpose: one lock, one queue, one hash set and no background work.

## Options

`MemoryAuditWriterOptions` has four settings. The writer validates and copies them when it is created.

| Setting | Default | Rule |
| --- | --- | --- |
| `MaxEventBytes` | 4,096 (4 KiB) | At least 128 (`MemoryAuditWriterOptions.MinimumEventBytes`, the size of the smallest valid event) and not more than `MaxTotalBytes`. The largest canonical encoded size one event may have. |
| `MaxEvents` | 256 | Positive. The most events retained at once. |
| `MaxTotalBytes` | 1,048,576 (1 MiB) | Positive. The most canonical encoded bytes retained at once, over all events. |
| `WriterId` | `null` | An identifier (see [Event reference](event-reference.md)). `null` generates `memory:` plus a new GUID for each writer. |

The defaults are the verification architecture's trial values, not measured requirements. They are per process. Smaller values are allowed for tests. Impossible settings throw `ArgumentOutOfRangeException` from the constructor: a non-positive count or total, a per-event limit larger than the total, and a per-event limit below 128 bytes. No valid event is smaller than 128 bytes, so a lower limit could never admit anything.

## What a write does

`WriteAsync(entry, cancellationToken)`, in order:

1. A null `entry` throws `ArgumentNullException` before a task is returned.
2. If the token is already cancelled, the writer counts it and returns `Failed` with reason `Cancelled`. Nothing is retained, and nothing is deduplicated or evicted.
3. Otherwise it measures the canonical encoded size once, outside the lock.
4. Under one lock:
   1. If an event with the same scope and event ID is retained: identical content returns `Accepted` with reason `DuplicateRetry` and adds nothing. "Identical" means the same object, or equal in every field including `ObservedAt` to the millisecond (see "Retrying safely" below). Different content returns `Failed` with reason `Conflict`. The original stays.
   2. If the size exceeds `MaxEventBytes`, it returns `Failed` with reason `EventTooLarge`. Nothing is evicted.
   3. Otherwise it evicts the oldest events until both the count limit and the byte limit hold for the new event, adds the event and returns `Accepted` with reason `Retained`.
5. The returned task is already completed. The writer never waits and never blocks on I/O.

The receipt is bound to the writer's ID, the event's scope and the event's ID. `Failed` means this append stored nothing. It does not say that no copy exists: a pre-cancelled retry of an event that is already retained returns `Failed` with reason `Cancelled` while the original stays retained.

### Retrying safely

A retry is only recognised as a duplicate if it is the same event. Keep the event object and send it again. If you rebuild the event for the retry, every field must come out identical, and that includes `ObservedAt`: a rebuild that stamps a fresh `UtcNow` (more than a millisecond later) is different content, and the writer returns `Failed` with reason `Conflict`. The writer cannot tell a careless rebuild from two different events that share a key.

A cancellation token is checked once, at the start. After an event is retained a later cancellation cannot unretain it, and the receipt still says `Retained`.

## Eviction

Eviction is oldest first, in order of retention, under both bounds together. An event that fits the per-event limit always fits the total, so evicting every event would always make room: the loop terminates.

- By count: with `MaxEvents = 3` the fourth write evicts the first.
- By bytes: with a total of three events' size, the fourth equally sized write evicts the first. One byte less and only two events fit. A larger event can evict several smaller ones.
- Both can apply to one write. Whichever bound is tighter for that write decides how many go.

An oversized event, a duplicate, a conflict and a cancelled write never evict anything. A valid retained event is never lost to a rejected one.

### Eviction ends local deduplication

Deduplication and conflict detection look only at what is retained now. After an event is evicted:

- a retry of the same event is retained as a **new** record, not recognised as a duplicate;
- a **conflicting** rewrite of the same scope and event ID is accepted, because the original is gone.

Only a writer with durable memory of the key can see across eviction. Do not use the memory writer to prove that an event was recorded exactly once. Watch `EvictedEvents`: while it is zero, deduplication covers everything you wrote.

## Loss counters

`GetStatistics()` returns one immutable `MemoryAuditWriterStatistics`, taken under the same lock as every write, so its numbers are consistent with each other. Counters start at zero when the writer is created and only grow. Sizes are canonical encoded bytes.

| Property | Meaning |
| --- | --- |
| `RetainedEvents`, `RetainedEncodedBytes` | Held now. |
| `AcceptedEvents`, `AcceptedEncodedBytes` | Events ever newly retained, including those since evicted. |
| `EvictedEvents`, `EvictedEncodedBytes` | Events dropped to make room, oldest first. Evidence lost to this writer. |
| `DuplicateRetries` | Identical retries answered without adding a record. |
| `RejectedConflicts` | Different content for a retained scope and event ID, including the same event rebuilt with a different `ObservedAt`. |
| `RejectedOversized` | Events over `MaxEventBytes`. |
| `CancelledWrites` | Writes abandoned because the token was already cancelled. |

Two identities always hold:

```text
AcceptedEvents       - EvictedEvents       == RetainedEvents
AcceptedEncodedBytes - EvictedEncodedBytes == RetainedEncodedBytes
```

and every write ends in exactly one of: accepted, duplicate, conflict, oversized or cancelled.

## Inspection

`GetRetainedEvents()` returns an `ImmutableArray<Web3AuditEvent>`, oldest first. It is a copy taken under the lock. Events are immutable, so the copy is safe to keep and share. The writer exposes no mutable buffer, no enumerator over live state and no way to remove or replace an event.

## Concurrency

All state changes happen under one lock, so concurrent producers and readers always see consistent bounds and counters. The lock is held for a hash lookup, a few queue operations and counter updates. It is not held while measuring the event or building the receipt. There is no queue of pending writes, no background thread, no per-event `Task.Run` and no waiting. A writer under heavy contention slows callers down; it never grows without bound.

Each call allocates one `AuditReceipt` and one completed `Task<AuditReceipt>`. Retained events cost nothing extra to the writer beyond a queue slot and a hash-set entry. See [Performance](performance.md).

## What it does not do

- It does not persist anything, and it never returns `Committed` or `Unknown`.
- It does not serialise events. The encoded size is a calculation, not a stored byte array.
- It has no `Dispose`, no timers and no flush.
- It does not check `ParentEventId`. Only its form is validated: the parent need not exist, be retained or be in this writer.
- It does not clear or remove events. Create a new writer to start again.
- It does not rate-limit, redact or encrypt. Validation happens when the event is built, before the writer sees it. See [Privacy and data handling](privacy-and-data-handling.md).

See also [Errors and outcomes](errors-and-outcomes.md) and [Requiring durable evidence](durable-evidence.md).
