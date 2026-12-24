# JSONL writer

`JsonlAuditWriter` appends each audit event to a file as one line of JSON, in a directory that it owns. It is the writer to adopt first: it needs no database, it keeps the evidence after the process exits, and it is small on purpose (one lock, one buffer, one open file, no queue, no timer and no background work).

It reports `BestEffortPersistent` through `IAuditWriter.Durability` and its `WriterId` through `IAuditWriter.WriterId` (also public properties on the class). **It never returns COMMITTED.** A line that was written and flushed to the operating system is ACCEPTED. That is evidence that survives the process, not evidence that survives a power loss, so a route that requires durable evidence needs a writer that reports `Durable` ([Requiring durable evidence](durable-evidence.md#choosing-and-checking-the-authoritative-writer)). Terms are in the [glossary](glossary-and-context.md).

## Quick start

<!-- sample: jsonl-quick-start -->
```csharp
public static async Task<AuditReceipt> RecordToAFileAsync(string directory, Web3AuditEvent decision)
{
    // One writer owns the directory for as long as it lives. A host creates it once, shares it and disposes it when it stops:
    // a second writer on the same directory fails with an IOException.
    using JsonlAuditWriter writer = new(new JsonlAuditWriterOptions { DirectoryPath = directory });

    AuditReceipt receipt = await writer.WriteAsync(decision, CancellationToken.None);

    // ACCEPTED with Retained means the line is in the file and handed to the operating system. It is never COMMITTED, so a
    // route that requires durable evidence cannot use this writer.
    return receipt;
}
```

The event is built as in [Getting started](getting-started.md#write-one-event). The same warning about analysers applies to this sample under the repository root.

## Options and limits

`JsonlAuditWriterOptions` has eight settings. The writer reads, validates and copies them once when it is created. This table is the single source for the writer limits, and a test compares every row with the constant in code. The defaults are trial values, not measured requirements.

| Limit | Value | Constant |
| --- | ---: | --- |
| Default per-event limit, in canonical encoded bytes, not counting the newline (4 KiB) | 4,096 | `JsonlAuditWriterOptions.DefaultMaxEventBytes` |
| Default file size, in bytes including newlines (16 MiB) | 16,777,216 | `JsonlAuditWriterOptions.DefaultMaxFileBytes` |
| Default storage quota for all audit files in the directory (256 MiB) | 268,435,456 | `JsonlAuditWriterOptions.DefaultMaxTotalBytes` |
| Default age, in days, after which a closed file expires at a rotation | 30 | `JsonlAuditWriterOptions.DefaultMaxFileAgeDays` |
| Default number of writes that may wait behind the one being written | 32 | `JsonlAuditWriterOptions.DefaultMaxWaitingWrites` |
| Default number of recent event keys remembered for deduplication | 256 | `JsonlAuditWriterOptions.DefaultRecentKeyWindow` |
| Smallest accepted per-event limit: the size of the smallest valid event | 128 | `MemoryAuditWriterOptions.MinimumEventBytes` |

A test also compares this table with the options type: every setting is listed, with its type and its default.

| Setting | Type | Default | Rule |
| --- | --- | --- | --- |
| `DirectoryPath` | `string` | required | Not empty or white space. Created if it does not exist. A relative path is resolved against the current directory once, when the writer is created. |
| `WriterId` | `string?` | `null` | An identifier. `null` generates `jsonl:` plus a new GUID per writer. Two writers should never share an identity: see [Concepts](concepts.md#receipts-are-only-as-trustworthy-as-their-source). |
| `MaxEventBytes` | `int` | `DefaultMaxEventBytes` | Not below the smallest valid event, and less than `MaxFileBytes`. The largest canonical record one event may have. |
| `MaxFileBytes` | `long` | `DefaultMaxFileBytes` | More than `MaxEventBytes` (at least `MaxEventBytes` plus one), so every admitted line fits in an empty file. The check uses 64-bit arithmetic, so no value overflows. |
| `MaxTotalBytes` | `long` | `DefaultMaxTotalBytes` | At least `MaxFileBytes`. The quota for every audit file in the directory. |
| `MaxFileAge` | `TimeSpan` | `DefaultMaxFileAgeDays` days | Positive. `TimeSpan.MaxValue` never expires a file by age. |
| `MaxWaitingWrites` | `int` | `DefaultMaxWaitingWrites` | Not negative. Zero means no write waits. |
| `RecentKeyWindow` | `int` | `DefaultRecentKeyWindow` | Positive. How many of the most recently written event keys are remembered. |

An impossible setting throws `ArgumentOutOfRangeException` (or `ArgumentException` for the directory and the identity) from the constructor, before the directory is touched. A directory that cannot be created, a lock that is already held or a directory that cannot be listed throws `IOException` or `UnauthorizedAccessException`. See [Errors and outcomes](errors-and-outcomes.md#jsonlauditwriter).

## The file format

- Each line is the **canonical record** of one event ([the encoded-size model](encoded-size-model.md)) followed by one `\n`. UTF-8, no byte order mark, compact, nothing escaped. The bytes are the ones the model describes, so the length of a line without its newline is `GetCanonicalEncodedSize()` and its FNV-1a hash is `ContentFingerprint`. A test compares every line with an independent encoder and parses it with `System.Text.Json`.
- The per-event limit applies to the record. The newline is one more byte, counted in `MaxFileBytes`, `AppendedBytes` and the file sizes.
- Files are named `audit-<UTC creation time, yyyyMMddTHHmmssfffZ>-<six-digit sequence>.jsonl`. The sequence keeps two files started in the same millisecond apart. The writer recognises only names of this shape: it never counts, inspects or deletes any other file in the directory.
- A file is created on the first write that needs one, never in the constructor. Each writer instance starts its own new file, even when the newest file in the directory is complete, so the writer never appends to a file that an earlier run wrote.
- **The writer never modifies, truncates or repairs bytes it has written.** A file is only ever appended to by the writer that created it, and is deleted whole by retention.
- The directory also holds `.audit.lock`, the lock file ([Ownership](#ownership)). It is not counted in the quota.

## What a write does

`WriteAsync(entry, cancellationToken)`, in order:

1. A null `entry` throws `ArgumentNullException`. A disposed writer throws `ObjectDisposedException`. Both are thrown before a task is returned.
2. **Admission.** One compare-and-swap on a counter of writes in progress. If the writer plus `MaxWaitingWrites` waiting writes are already inside, the call returns `Failed` / `Saturated` at once. It has built nothing, taken no lock and touched no file.
3. A token that is already cancelled returns `Failed` / `Cancelled`.
4. The event's canonical size is read. It is computed once, with the fingerprint, and cached on the event.
5. Under one lock (the call blocks here while an earlier write finishes):
   1. A token cancelled while the call waited returns `Failed` / `Cancelled`. Nothing has been written yet.
   2. If the key is in the recent-key window: identical content returns `Accepted` / `DuplicateRetry`, different content `Failed` / `Conflict`. Nothing is written.
   3. A record over `MaxEventBytes` returns `Failed` / `EventTooLarge`. The key is looked up first, as in the memory writer, so an oversized event whose key was written is a `Conflict`.
   4. If no file is open, or the line would push the file past `MaxFileBytes`, the writer rotates ([Rotation, quota and expiry](#rotation-quota-and-expiry)). If it cannot open the new file, the answer is `Failed` / `StorageUnavailable`: no byte was written.
   5. The line is built into the one buffer, written and flushed to the operating system. Success is `Accepted` / `Retained`, and the key enters the window. **Any failure from here on is `Unknown`** ([When something fails](#when-something-fails)).
6. The returned task is already completed. There is no `Task.Run`, no queue and no timer.

A token cancelled after the line was written cannot unwrite it, and the receipt is `Accepted`.

The line buffer is allocated once, when the writer is created. It is sized for the largest record an event can have (4 KiB at most) plus the newline, or for `MaxEventBytes` plus one if that is smaller, so a huge `MaxEventBytes` costs nothing and every event the limit admits fits. Building a line allocates nothing. What a whole write costs on one machine, and how the writer behaves under rotation, is in [performance](performance.md#the-jsonl-and-ef-core-writers). Those figures are not a promise and no `fsync` is part of them.

## Receipts

The receipt is built from the event ([Concepts](concepts.md#receipts)). This table is the single source for when this writer returns each pair, and a test checks that every pair is coherent and that none is COMMITTED.

| Status | Reason | Stored by this append? | When |
| --- | --- | --- | --- |
| ACCEPTED | `Retained` | Yes | The line was written and flushed to the operating system. |
| ACCEPTED | `DuplicateRetry` | No, already written | An identical event is in the recent-key window. |
| FAILED | `Cancelled` | No | The token was cancelled before the write started. |
| FAILED | `Conflict` | No | A different event with the same scope and event ID is in the recent-key window. |
| FAILED | `EventTooLarge` | No | The record is over `MaxEventBytes` and its key is not in the recent-key window. |
| FAILED | `Saturated` | No | The admission limit was reached. Retry later with backoff. |
| FAILED | `StorageUnavailable` | No | The next file could not be opened. Nothing was written. |
| UNKNOWN | `None` | Maybe | The write failed during or after the write call. |

What each outcome means for the caller is in [Errors and outcomes](errors-and-outcomes.md#receipt-outcomes-from-the-jsonl-writer). The retry rule is the memory writer's ([Retrying safely](memory-writer.md#retrying-safely)): keep the event and send the same object again.

**What ACCEPTED means here.** The bytes are in the operating system's file cache. The writer calls `Flush()` on its `FileStream`, which hands the bytes to the operating system and does not call `fsync` (`Flush(true)` would). A process crash after ACCEPTED does not lose the line. A power loss or an operating-system crash can. That is the difference between `BestEffortPersistent` and `Durable`, and it is why this writer never returns COMMITTED.

## When something fails

- **`Failed` / `StorageUnavailable`** only when nothing was written: the writer could not open the next file (a missing or read-only directory, a full disk at creation). The writer is not degraded by it, nothing entered the window, and the same event can be written again.
- **`Unknown`** for any failure during or after the write call (the write, the flush). The line may be complete, partial or absent, so the writer cannot say `Failed`. It then: counts it, sets `IsDegraded`, **abandons the file** (closes it and never writes to it again) and starts a new file at the next write. A partial line therefore stays at the end of a closed file and is never followed by a good line. The key does not enter the window, so a retry writes the event again, and the files can hold it twice.
- A close that fails sets `IsDegraded`. A deletion that fails, and a retention pass that cannot list the directory, set it and are counted in `DeletionFailures`. None of them fails the append.

To resolve an UNKNOWN receipt, read the files and look for the scope and event ID ([Reading the files](#reading-the-files)).

### Degraded

`IsDegraded` in the statistics means the writer found or caused damage to its files: an incomplete tail at start, a failed write, a failed close, or a failed deletion. It is **sticky for the life of the writer**: a later success does not make a damaged file whole, so the flag does not clear. Create a new writer after you have dealt with the cause. A write that was refused (`Saturated`, `StorageUnavailable`, `Cancelled`) does not set it. Raise a health signal on it. The writer keeps working while degraded.

## Rotation, quota and expiry

There is no timer. All three happen when the writer rotates: before the first write, and before a write that would push the current file past `MaxFileBytes` (a file may reach exactly `MaxFileBytes`).

1. The current file is closed and a new one is opened. If the open fails, the write is `StorageUnavailable`.
2. **Expiry.** Each closed file whose last write time is older than `MaxFileAge` (compared with the writer's clock) is deleted and counted in `ExpiredFiles` and `ExpiredBytes`. A file exactly `MaxFileAge` old is kept. The age is the last write, not the creation time, so a file that was still being filled is not expired by when it was started.
3. **Quota.** The oldest closed files (by name, so by creation time) are deleted until the closed files plus `MaxFileBytes`, the room for the new file to fill, fit within `MaxTotalBytes`. Each is counted in `QuotaDeletedFiles` and `QuotaDeletedBytes`. If a deletion fails the pass stops, so a newer file is never deleted while an older one remains.
4. **The current file is never deleted**, whatever its age, and `MaxTotalBytes` is at least one file, so a writer can always keep writing.

Consequences, stated plainly:

- **Retention deletes evidence.** Both rules delete audit files that have not been read, copied or archived. Both are counted and never silent, but a host that needs to keep the evidence must copy files out before they expire, and must size the quota for its volume. A quota deletion removes evidence before its age is reached: watch `QuotaDeletedFiles`.
- Because expiry runs only at a rotation, an idle writer keeps old files until its next rotation, and a very large `MaxFileBytes` means rare rotations.
- The writer's figure for the bytes on disk (`TotalBytesOnDisk`) is read from the directory at each rotation and kept up to date by appends in between. Files that other programs add to or remove from the directory between rotations are not seen until the next one.
- The writer relies on the system clock and on file modification times. A clock that moves backwards, or files whose times were set by another program, change what expires.

## Incomplete tail

When the writer starts, it inspects the **newest** file (by name) in the directory. If the file is not empty and its last byte is not a newline, a write failed part way earlier: the writer counts it in `IncompleteTailsFound`, sets `IsDegraded` and **leaves the file exactly as it is**. It does not append to it (it starts a new file at the first write anyway), truncate it or repair it, so the damage stays available to whoever investigates. If the newest file cannot be read, the writer reports `IsDegraded` without counting a tail, because it cannot say the tail is complete.

Only the newest file is inspected. An older file with a partial last line (left by a failed write in an earlier run) is not counted again. Every reader skips an incomplete last line ([Reading the files](#reading-the-files)).

## Ownership

One writer owns a directory. The constructor opens `.audit.lock` in it with no sharing (`FileShare.None`) and holds it until `Dispose`, so a second writer on the same directory fails with an `IOException` at construction. What was observed on Linux (.NET 10, a local file system):

- In one process, a second writer on the same directory failed with `IOException` ("being used by another process"), and succeeded once the first had been disposed. A test holds this.
- Across processes, a second process failed in the same way while the first held the lock, and succeeded after the first exited. The lock is a `flock` advisory lock: the `flock` command run against `.audit.lock` was refused while a writer held it, and a writer was refused while the `flock` command held it. This was observed by hand and is not part of the automated suite.
- The lock is **advisory**. It stops other writers that take the lock. It does not stop another program from writing to the files, and `DOTNET_SYSTEM_IO_DISABLEFILELOCKING=1` turns the .NET file locking off: with it set, a second process constructed a writer on a directory that was already owned. A file system that does not support `flock` (some network file systems) gives no ownership either.
- On Windows the same open is a mandatory sharing mode. That was not tested. The data file is opened with `FileShare.Read`, so a reader must allow sharing for writes (`FileShare.ReadWrite`), as the [reader sample](#reading-the-files) does.

Share one writer between the threads of a process. Do not point two processes at one directory: give each its own, or put a single writer behind a service.

`Dispose` waits for a write in progress, closes the current file and releases the lock. Calling it again does nothing. After it, `WriteAsync` throws `ObjectDisposedException` and `GetStatistics` still works. It never modifies a file.

## Permissions

| What | Unix | Windows |
| --- | --- | --- |
| A data file and the lock file the writer creates | Mode `0600` (owner read and write), applied when the file is created | No change: the file inherits the directory's access control list |
| The directory the writer creates | Mode `0700` | No change: it inherits the parent's access control list |
| A missing parent of that directory | Created with the system default mode (only the final directory is restricted) | The same |
| A directory or lock file that already exists | Left as it is | Left as it is |

The writer does not check the permissions of an existing directory: a directory that is world-readable stays world-readable, and the files in it are still `0600`. `shortcut: existing directory permissions are not checked, upgrade when a host needs enforcement`. The Unix modes are tested (and skipped on Windows). The Windows behaviour is documented from the platform's rules and was **not** tested. The files are not encrypted.

## Deduplication and its limits

The writer remembers the keys (scope plus event ID) and events of the last `RecentKeyWindow` lines it wrote. Within that window it behaves like the memory writer ([Retrying safely](memory-writer.md#retrying-safely)): the same event again is `DuplicateRetry` and writes nothing, and different content for the key is `Conflict`. Identity is content equality including `ObservedAt`, never the fingerprint alone.

The window is the writer's only memory, so deduplication is bounded:

- **After `RecentKeyWindow` newer keys, a retry is written again**, and a conflicting rewrite of an old key is written as a new line, not detected.
- **After a restart the window is empty.** The writer does not read old files to rebuild it.
- A key enters the window only after its line was written, so an `Unknown` or `StorageUnavailable` write is not remembered. A retry of an `Unknown` write can leave the event in the files twice.
- The window holds the event objects, not bytes, up to `RecentKeyWindow` of them.

**The files can therefore contain duplicates.** A reader must collapse them by scope and event ID. Do not use this writer to prove that an event was recorded exactly once.

## Cancellation and saturation

The write is synchronous, so a caller waits (blocks its thread) while an earlier write finishes. The wait is bounded: `MaxWaitingWrites` places, and then `Saturated`. The bound is the point: a lock with unlimited waiters would retain every blocked request. Cancellation is honoured before the write starts, before the lock and again once it is taken, but a caller already waiting for the lock cannot be woken by it. `GetStatistics` and `Dispose` take the same lock, so they also wait for a write in progress: see [Known limits](#known-limits).

A call that returns `Saturated` should not be retried in a tight loop. Retry later with backoff, or withhold the action if the route requires audit and raise a health signal.

## Known limits

These are limits of the design, not defects, and each is stated so that a host can plan around it. None has a code change planned without the maintainer's decision.

- **"Oldest first" is by the writer's own file name, that is by the clock when the file was created.** If the system clock steps backwards (an NTP correction, a restored virtual machine, a boot without a real-time clock), the quota can delete a newer file before an older one, and the newest file by name, the one the start-up tail check inspects, may not be the last one written. Retention also relies on file modification times for age. Keep the clock monotonic where the evidence matters. `shortcut: ordering and age rely on the system clock, upgrade to a persisted sequence number if a host cannot guarantee a forward-moving clock`.
- **`GetStatistics` and `Dispose` wait behind a write in progress.** A write that hangs on a stuck disk or a network file system holds the lock, so a health probe that calls `GetStatistics` stalls with it, and so does shutdown. Read the counters on a thread you can afford to lose, or from a copy you refresh on a schedule, and do not call them from a request path. `shortcut: statistics are read under the write lock, upgrade to a lock-free snapshot if a host needs a probe that cannot block`.
- **Deleting the open file, or its directory, is not noticed until the next rotation.** A write after that returns `Accepted` into a file that no longer has a name, and no reader can find it. The writer does not check the file on each write (a stat per write was not added: a cost decision for the maintainer). A test records this behaviour. `shortcut: the open file is not re-checked per write, upgrade to a periodic or per-write check if a host's directory can be cleaned under the writer`.
- **A `MaxTotalBytes` equal to `MaxFileBytes` deletes the file just closed at every rotation**, because the quota reserves room for the new file to fill and leaves none for a closed one. Only the current file survives. That is the smallest quota the writer accepts and it keeps one file of evidence: size the quota for several files.

## Reading the files

A reader of these files follows two rules, because the writer is allowed to leave an incomplete line and to write an event twice:

1. **Skip an incomplete last line.** A file whose last byte is not a newline ends in a partial line: ignore the bytes after the last newline. Only a line ended by a newline is a record.
2. **Collapse duplicates by scope and event ID.** Keep the first. Two lines with the same key and different content should not occur within the window; if they do (after a restart or outside the window), that is a conflict for the host to look at.

Read the files in name order, which is creation order. Open them with sharing, because the writer may still hold the current one.

<!-- sample: jsonl-read -->
```csharp
public static List<(string Scope, string EventId)> ReadAuditKeys(string path)
{
    // Open with sharing: the writer may still hold the file, and on Windows a reader must allow it to.
    using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    using MemoryStream copy = new();
    stream.CopyTo(copy);
    ReadOnlyMemory<byte> bytes = copy.ToArray();

    HashSet<(string, string)> seen = [];
    List<(string Scope, string EventId)> keys = [];
    int start = 0;
    while (true)
    {
        int length = bytes.Span[start..].IndexOf((byte)'\n');
        if (length < 0)
        {
            // Whatever follows the last newline is an incomplete line, left by a write that failed part way. Skip it.
            break;
        }

        using JsonDocument line = JsonDocument.Parse(bytes.Slice(start, length));
        string scope = line.RootElement.GetProperty("scope").GetString()!;
        string eventId = line.RootElement.GetProperty("eventId").GetString()!;
        start += length + 1;

        // The same event can appear more than once (a retry outside the writer's recent-key window, or after a restart).
        // Collapse by scope and event ID, and keep the first.
        if (seen.Add((scope, eventId)))
        {
            keys.Add((scope, eventId));
        }
    }

    return keys;
}
```

The sample needs `using System.Text.Json;`. This package has no read API: a host reads the files itself.

## Counters

`GetStatistics()` returns one `JsonlAuditWriterStatistics`, read under the writer's lock. Counters start at zero when the writer is created and only grow. Byte counts include each line's newline. Two counters (`SaturatedWrites` and `CancelledWrites`) are incremented without the lock, because those writes are refused before they need it, so a snapshot taken during writes can lag by the writes in progress. At rest, every write ends in exactly one counted outcome:

```text
writes == AppendedEvents + DuplicateRetries + RejectedConflicts + RejectedOversized
        + SaturatedWrites + CancelledWrites + StorageUnavailableWrites + UnknownWrites
```

A test lists every public property of the statistics type against this table.

| Property | Meaning |
| --- | --- |
| `AppendedEvents`, `AppendedBytes` | Lines written and flushed to the operating system: the number of `Retained` receipts, and their bytes with newlines. |
| `DuplicateRetries` | Identical retries recognised in the window and answered without writing. |
| `RejectedConflicts` | Different content for a key in the window. |
| `RejectedOversized` | Events over `MaxEventBytes`. |
| `SaturatedWrites` | Writes refused at the admission limit. |
| `CancelledWrites` | Writes abandoned because the token was cancelled before the write started. |
| `StorageUnavailableWrites` | Writes refused because the next file could not be opened. |
| `UnknownWrites` | Writes that failed during or after the write call. |
| `FilesCreated` | Files this writer started. |
| `ExpiredFiles`, `ExpiredBytes` | Closed files deleted for age. Evidence lost by policy. |
| `QuotaDeletedFiles`, `QuotaDeletedBytes` | Closed files deleted, oldest first, to stay within the quota. Evidence lost before its age was reached. |
| `DeletionFailures` | Deletions that failed, and retention passes that could not list the directory. The files stay. |
| `IncompleteTailsFound` | 0 or 1: the newest file ended without a newline when the writer started. |
| `CurrentFileBytes` | Bytes in the file being written, or 0 when none is open (before the first write, and after a failure abandoned it). |
| `TotalBytesOnDisk` | Bytes of every audit file as of the last rotation, plus what has been appended since. After an `Unknown` write the figure omits the bytes that write may have left, until the next rotation. |
| `IsDegraded` | Sticky damage flag ([Degraded](#degraded)). |

## What it does not do

- It does not return COMMITTED and it does not call `fsync`. It is not durable evidence.
- It does not queue, batch, retry or run a background thread. A failed write is reported, never retried.
- It does not repair, truncate or rewrite a file, and it does not read old files to rebuild the window.
- It does not rate-limit, redact, encrypt or sign. Validation happens when the event is built ([Privacy and data handling](privacy-and-data-handling.md#the-jsonl-file)). There is no tamper evidence: anyone with write access to the directory can change a file.
- It provides no read or query API and no tailing.
- It does not enforce one writer per directory against a program that ignores the lock.

Next: [Errors and outcomes](errors-and-outcomes.md), [Requiring durable evidence](durable-evidence.md), [Troubleshooting](troubleshooting.md#jsonl-writer).
