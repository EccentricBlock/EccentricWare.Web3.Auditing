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
| `DirectoryPath` | `string` | required | Not empty or white space. Created if it does not exist. A relative path is resolved against the current directory once, when the writer is created. On Unix, a directory that its group or others may write to is refused, from version 0.2.0 ([Permissions](#permissions)). |
| `AllowGroupWritableDirectory` | `bool` | `false` | From version 0.2.0. On Unix, use a directory that its group may write to: every member of the group can then remove, replace or add audit files. A directory that others may write to is refused all the same. No effect on Windows. |
| `WriterId` | `string?` | `null` | An identifier. `null` generates `jsonl:` plus a new GUID per writer. Two writers should never share an identity: see [Concepts](concepts.md#receipts-are-only-as-trustworthy-as-their-source). |
| `MaxEventBytes` | `int` | `DefaultMaxEventBytes` | Not below the smallest valid event, and less than `MaxFileBytes`. The largest canonical record one event may have. |
| `MaxFileBytes` | `long` | `DefaultMaxFileBytes` | More than `MaxEventBytes` (at least `MaxEventBytes` plus one), so every admitted line fits in an empty file. The checks use 64-bit arithmetic and are written so that no value overflows, including a `MaxFileBytes` and a `MaxTotalBytes` of `long.MaxValue` (a test holds it). |
| `MaxTotalBytes` | `long` | `DefaultMaxTotalBytes` | At least `MaxFileBytes`. The quota for every audit file in the directory. |
| `MaxFileAge` | `TimeSpan` | `DefaultMaxFileAgeDays` days | Positive. `TimeSpan.MaxValue` never expires a file by age. |
| `MaxWaitingWrites` | `int` | `DefaultMaxWaitingWrites` | Not negative. Zero means no write waits. |
| `RecentKeyWindow` | `int` | `DefaultRecentKeyWindow` | Positive. How many of the most recently written event keys are remembered and, from version 0.2.0, [read back from the files at start](#the-window-after-a-restart). |
| `Logger` | `ILogger?` | `null` | Where the writer warns when something degrades it, when retention fails, when the quota deletes a file (not in 0.1.0) and when a new file cannot be opened ([Logging](logging.md#warnings-from-the-writers-and-the-reader)). `null` logs nothing. |

An impossible setting throws `ArgumentOutOfRangeException` (or `ArgumentException` for the directory and the identity) from the constructor, before the directory is touched. A directory that cannot be created, a lock that is already held or a directory that cannot be listed throws `IOException` or `UnauthorizedAccessException`. From version 0.2.0, so does, on Unix, a [directory that others, or without `AllowGroupWritableDirectory` its group, may write to](#permissions) (`IOException`, before anything is created in it), and so does a [named pipe where the writer would open one](#pipes-and-other-special-files) (`IOException` if the process may read and write the pipe). From version 0.2.0, on Unix, the message for a [permission, read-only file system or pipe failure](#what-a-refusal-says) names the full path and what to do. See [Errors and outcomes](errors-and-outcomes.md#jsonlauditwriter).

## The file format

- Each line is the **canonical record** of one event ([the encoded-size model](encoded-size-model.md)) followed by one `\n`. UTF-8, no byte order mark, compact, nothing escaped. The bytes are the ones the model describes, so the length of a line without its newline is `GetCanonicalEncodedSize()` and its FNV-1a hash is `ContentFingerprint`. A test compares every line with an independent encoder and parses it with `System.Text.Json`.
- The per-event limit applies to the record. The newline is one more byte, counted in `MaxFileBytes`, `AppendedBytes` and the file sizes.
- Files are named `audit-<UTC creation time, yyyyMMddTHHmmssfffZ>-<sequence>.jsonl`, where the sequence is a decimal number of **at least six digits** (zero-padded to six, so `000000`, and `1000000` once it needs seven). The writer recognises only names of this shape (the digits are ASCII): it never counts, inspects or deletes any other file in the directory.
- **The sequence orders the files, not the timestamp.** Each new file gets one above the greatest sequence that existed when the writer started, or that it has used since, so the order holds when the system clock steps backwards. A directory with no audit file starts at `000000` again. "Oldest" is by the sequence **as a number** (so `1000000` is newer than `999999`), and by the timestamp between two files of one sequence, so a reader that sorts the names as text gets it wrong. 0.1.0 orders by the timestamp first and starts at `000000` for every new timestamp ([in 0.2.0](compatibility-and-versioning.md#in-020)): among its files the sequence is nearly always `000000` and the timestamp still orders them, but two that it started in one millisecond (`000000` and `000001`) sort by sequence, so the second counts as newer than every other 0.1.0 file of sequence `000000`, for the quota and for [the tail check](#incomplete-tail). Files that 0.1.0 writes after 0.2.0 has used a directory start at `000000` again, so a later 0.2.0 takes them for older than its own earlier files and the quota deletes them first.
- A file is created on the first write that needs one, never in the constructor. Each writer instance starts its own new file, even when the newest file in the directory is complete, so the writer never appends to a file that an earlier run wrote. After a failed write abandoned its file, or a file could not be opened, the next write needs a file again and creates one, or opens the [empty one that it could not delete](#a-write-that-keeps-failing).
- **The writer never modifies, truncates or repairs bytes it has written.** A writer appends only to a file that it created, and retention deletes a file whole. The one limit on the first: an [empty file that it could not delete](#a-write-that-keeps-failing) is opened again by its name, so an empty file or a hard link that someone with write access to the directory has put at that name takes the next lines.
- The directory also holds `.audit.lock`, the lock file ([Ownership](#ownership)). It is not counted in the quota.

## What a write does

`WriteAsync(entry, cancellationToken)`, in order:

1. A null `entry` throws `ArgumentNullException`. A disposed writer throws `ObjectDisposedException`. Both are thrown before anything is returned.
2. **Admission.** One compare-and-swap on a counter of writes in progress. If the writer plus `MaxWaitingWrites` waiting writes are already inside, the call returns `Failed` / `Saturated` at once. It has built nothing, taken no lock and touched no file.
3. A token that is already cancelled returns `Failed` / `Cancelled`.
4. The event's canonical size is read. It is computed once, with the fingerprint, and cached on the event.
5. Under one lock (the call blocks here while an earlier write finishes):
   1. A token cancelled while the call waited returns `Failed` / `Cancelled`. Nothing has been written yet.
   2. On Unix, if a file is open, the writer checks that it is still the one at its name, with the length the writer gave it. If not, it closes it and forgets the keys of its lines ([A file changed under the writer](#a-file-changed-under-the-writer)).
   3. If the key is in the recent-key window: identical content returns `Accepted` / `DuplicateRetry`, different content `Failed` / `Conflict`. Nothing is written. The window holds only keys whose line is still in a file: retention forgets a key when it deletes the file that holds its line ([Deduplication](#deduplication-and-its-limits)).
   4. A record over `MaxEventBytes` returns `Failed` / `EventTooLarge`. The key is looked up first, as in the memory writer, so an oversized event whose key was written is a `Conflict`.
   5. If no file is open (the first write, or the first after a failed write abandoned the file, a changed file was left or a file could not be opened), or the line would push the file past `MaxFileBytes`, the writer rotates ([Rotation, quota and expiry](#rotation-quota-and-expiry)). If it cannot open the new file, the answer is `Failed` / `StorageUnavailable`: no byte was written.
   6. The line is built into the one buffer, written and flushed to the operating system. Success is `Accepted` / `Retained`, and the key enters the window. **Any failure from here on is `Unknown`** ([When something fails](#when-something-fails)).
6. The returned `ValueTask` is already completed. There is no `Task.Run`, no queue and no timer.

A token cancelled after the line was written cannot unwrite it, and the receipt is `Accepted`.

The line buffer is allocated once, when the writer is created. It is sized for the largest record an event can have (4 KiB at most) plus the newline, or for `MaxEventBytes` plus one if that is smaller, so a huge `MaxEventBytes` costs nothing and every event the limit admits fits. Building a line allocates nothing. What a whole write costs on one machine, and how the writer behaves under rotation, is in [performance](performance.md#the-jsonl-and-ef-core-writers). Those figures are not a promise and no `fsync` is part of them.

## Receipts

The receipt is built from the event ([Concepts](concepts.md#receipts)). This table is the single source for when this writer returns each pair, and a test checks that every pair is coherent and that none is COMMITTED.

| Status | Reason | Stored by this append? | When |
| --- | --- | --- | --- |
| ACCEPTED | `Retained` | Yes | The line was written and flushed to the operating system. This includes a retry of an event whose only copy retention has deleted, or was in a file another program changed: it is a new write. |
| ACCEPTED | `DuplicateRetry` | No, already written | An identical event is in the recent-key window, and the file that holds its line has not been deleted. |
| FAILED | `Cancelled` | No | The token was cancelled before the write started. |
| FAILED | `Conflict` | No | A different event with the same scope and event ID is in the recent-key window, and the file that holds its line has not been deleted. |
| FAILED | `EventTooLarge` | No | The record is over `MaxEventBytes` and its key is not in the recent-key window. |
| FAILED | `Saturated` | No | The admission limit was reached. Retry later with backoff. |
| FAILED | `StorageUnavailable` | No | The next file could not be opened. Nothing was written. |
| UNKNOWN | `None` | Maybe | The write failed during or after the write call. |

What each outcome means for the caller is in [Errors and outcomes](errors-and-outcomes.md#receipt-outcomes-from-the-jsonl-writer). The retry rule is the memory writer's ([Retrying safely](memory-writer.md#retrying-safely)): keep the event and send the same object again.

**What ACCEPTED means here.** The bytes are in the operating system's file cache. The writer calls `Flush()` on its `FileStream`, which hands the bytes to the operating system and does not call `fsync` (`Flush(true)` would). A process crash after ACCEPTED does not lose the line. A power loss or an operating-system crash can. That is the difference between `BestEffortPersistent` and `Durable`, and it is why this writer never returns COMMITTED.

## When something fails

- **`Failed` / `StorageUnavailable`** only when nothing was written: the writer could not open the next file (a missing or read-only directory, a full disk at creation). The writer is not degraded by it (unless closing the previous file also failed, which does set the flag), nothing entered the window, and the same event can be written again. The same receipt is returned when no further file name can be allocated: 1,000 names in a row are taken, or a file in the directory carries a sequence too great to count past (the writer cannot reach one by itself), until that file is removed (the running writer looks again at each attempt, which lists the directory). With a `Logger` set, the writer [warns](logging.md#warnings-from-the-writers-and-the-reader) of this receipt, with the type name of the exception only.
- **`Unknown`** for any failure during or after the write call (the write, the flush). The line may be complete, partial or absent, so the writer cannot say `Failed`. It then: counts it, sets `IsDegraded`, **abandons the file** (closes it and never writes to it again) and starts a new file at the next write. A partial line therefore stays at the end of a closed file and is never followed by a good line. The key does not enter the window, so a retry writes the event again, and the files can hold it twice.
- A close that fails sets `IsDegraded`. A deletion that fails, and a retention pass that cannot list the directory, set it and are counted in `DeletionFailures`. None of them fails the append. A deletion fails for an `IOException` or an `UnauthorizedAccessException`; both are handled the same way, and a test injects each. Any other exception from a deletion is not expected and is not caught.

To resolve an UNKNOWN receipt, read the files and look for the scope and event ID ([Reading the files](#reading-the-files)).

### A write that keeps failing

A full disk, a lost volume or a failing device can make every write fail. Each failed write abandons its file, so the next write needs a file again. What the writer does about the files this leaves:

- **A file that holds no byte is removed.** After the abandon, the writer reads the file's length from the file system (after the close has flushed whatever the stream held). If it is zero, the writer deletes the file, best effort: a zero-length file is evidence of nothing, and no torn tail can hide in it. The number of files a persistent failure leaves behind therefore does not grow with the number of attempts (a test makes 300 attempts and leaves none).
- **A file that holds any byte is kept, whatever the writer believes it wrote.** It may be the only copy of the event, or end in a partial line that [the next start reports](#incomplete-tail). The check is on the bytes on disk, not on the writer's own count. If the length cannot be read, the file is kept.
- **The receipts do not change.** Every failed attempt is `Unknown` (never `Failed`, because the write began) and sets `IsDegraded`. `UnknownWrites` counts each, and an `UnknownWrites` that rises while `AppendedEvents` does not is the sign of a persistent failure. `FilesCreated` counts every file the writer started, including those it removed empty, so it usually grows with the attempts too.
- **The directory is not listed again for these files until an expiry is due.** A rotation that follows an abandoned empty file skips the retention pass (expiry and quota), because the directory holds what the last complete pass left. A failed attempt therefore costs one file opening, one failed write, one close, one length read and, for an empty file, one deletion, and no directory listing. Age is different, because it passes whether or not anything is written: once a file that the last pass kept is older than `MaxFileAge`, the next rotation that opens a file runs the pass and deletes it. If a deletion in that pass fails, every later rotation lists the directory and tries again until a pass completes; each failure is counted in `DeletionFailures`. A writer whose own files have filled the volume therefore frees them as they expire, provided a new file can still be created (a test holds the expiry with injected write failures). The next rotation after a file that held a byte runs the pass as usual. The pass for a due expiry after an empty abandoned file runs from version 0.2.0: in 0.1.0 no file expires while every write fails with nothing written ([in 0.2.0](compatibility-and-versioning.md#in-020)).
- **An empty file that cannot be deleted is written to next** (from version 0.2.0). The deletion that failed is counted in `DeletionFailures`, and the next write opens that file again instead of creating one, so however many writes fail while deletions fail, the writer leaves one empty file, under its name. When writes work again, its lines go into that file (`FilesCreated` does not count it again). The writer opens it only if it still holds no byte, is not a link and, on Unix, has no permission beyond `0600` and those the writer's file had when it left it (some mounts give every file one mode). If another program has removed it, written to it, widened its mode or put a link there, or it cannot be opened, a new file is created instead. These checks do not tell an empty file or a hard link that someone put at that name from the writer's own file, and .NET offers no check that would. 0.1.0 leaves one more empty file for each failed attempt ([in 0.2.0](compatibility-and-versioning.md#in-020)).
- **Each restart can leave one more.** A new writer writes to no file of an earlier run, so a process that is restarted while both failures last leaves one empty file in each run. Empty files add no bytes to the quota and hold no evidence, and [the start-up tail check](#incomplete-tail) and [the window after a restart](#the-window-after-a-restart) pass over them. Once deletion works again, retention treats them like any other file: they are expired by age and taken by the quota in the same oldest-first order, each counted as usual. They can also be removed by hand.
- **There is no back-off.** The writer never retries a write, keeps no timer and reads no clock to space attempts. With the empty files bounded, a failed attempt costs the operations listed above and leaves nothing that grows, except that a partial or whole line it wrote stays in its file. A host that keeps calling a failing writer pays that cost on every call, and decides itself when to stop: see [When storage fails](#when-storage-fails).

### A file changed under the writer

On Unix another program can delete, rename or truncate a file that is open. From version 0.2.0, before each write and again in `Dispose`, the writer compares the open file with the one at its name: the name must exist, its length must be what the writer wrote, and its modification time must be that of the open file. A file deleted, moved away, renamed, truncated, appended to or replaced by another (as `sed -i` does) fails that comparison. The writer then:

- closes the file and leaves it as it is: it does not delete it, and never writes to it again;
- sets `IsDegraded`, counts it in `OpenFilesChanged` and [warns](logging.md#warnings-from-the-writers-and-the-reader) (`JsonlWriterDegraded`, cause `OpenFileChanged`);
- forgets the keys of the lines it held, so a retry of one of those events is written again;
- starts a new file for the write in hand. If it cannot, for example because the directory is gone, the answer is `Failed` / `StorageUnavailable`.

So a write that returns ACCEPTED after such a change was complete has its line in a file that is in the directory under its own name. **The earlier lines of the changed file may be lost**, and a change made while a write is in progress can lose that write's line: the next write, or `Dispose`, reports it, with one exception. **A truncation that lands between the check and the write is never detected.** The write extends the file back to the length the writer expects, so its line sits behind NUL bytes, the earlier lines are lost, their keys are kept (a retry of one is `DuplicateRetry`) and nothing is reported. The check is two looks at file metadata per write and allocates nothing ([what it costs](performance.md#the-jsonl-open-file-check)). On Windows the writer shares the open file for reading only, so by the platform's rules no other program can delete, rename or truncate it, and no check is made (not tested). 0.1.0 makes no check and goes on answering ACCEPTED ([in 0.2.0](compatibility-and-versioning.md#in-020)). What the check cannot see is in [Known limits](#known-limits).

### Degraded

`IsDegraded` in the statistics means the writer found or caused damage to its files, or could not tell or tidy them: an incomplete tail, or a [newest file that is not empty](#incomplete-tail) whose end it cannot read, at start, a failed write, [an open file that another program changed](#a-file-changed-under-the-writer), a failed close, a failed deletion, or a retention pass that cannot list the directory. It is **sticky for the life of the writer**: a later success does not make a damaged file whole, so the flag does not clear. Create a new writer after you have dealt with the cause. A refusal (`Saturated`, `StorageUnavailable`, `Cancelled`) does not set it by itself; if closing the previous file also failed on the way to a `StorageUnavailable` refusal, that failure does. Raise a health signal on it. The writer keeps working while degraded.

## Rotation, quota and expiry

There is no timer. All three happen when the writer rotates: before the first write, before a write that would push the current file past `MaxFileBytes` (a file may reach exactly `MaxFileBytes`), and before the first write after a failed write abandoned the file, [a changed file was left](#a-file-changed-under-the-writer) or a file could not be opened (no file is open then).

1. The current file is closed and a new one is opened. If the open fails, the write is `StorageUnavailable`.
2. **Expiry.** Each closed file whose last write time is older than `MaxFileAge` (compared with the writer's clock) is deleted and counted in `ExpiredFiles` and `ExpiredBytes`. A file exactly `MaxFileAge` old is kept. The age is the last write, not the creation time, so a file that was still being filled is not expired by when it was started. A file system with 64-bit times can hold a time that .NET cannot, one outside the years 1 to 9999: such a file is never expired by age, and it is counted and taken by the quota like any other (from version 0.2.0; in 0.1.0 it makes the constructor, or a write that runs the retention pass, throw `ArgumentOutOfRangeException`: [in 0.2.0](compatibility-and-versioning.md#in-020)).
3. **Quota.** The oldest closed files (by name: [the sequence as a number, then the timestamp](#the-file-format)) are deleted until the closed files plus `MaxFileBytes`, the room for the new file to fill, fit within `MaxTotalBytes`. Each is counted in `QuotaDeletedFiles` and `QuotaDeletedBytes`. If a deletion fails the pass stops, so a newer file is never deleted while an older one remains.
4. **The current file is never deleted**, whatever its age, and `MaxTotalBytes` is at least one file, so a writer can always keep writing.
5. **The window forgets what was deleted.** The key of every event whose line was in a file that was deleted (by age or by quota) leaves the recent-key window at once, so a later retry of that event is written again ([Deduplication](#deduplication-and-its-limits)). A file that could not be deleted keeps its keys.

The quota is a bound on what the writer leaves on disk **only provided its deletions succeed**: a failed deletion stops the pass and the files stay, and files that an earlier run (or another program) left in the directory exceed the quota until the first rotation's pass has deleted them. The pass is skipped at a rotation that follows an abandoned file that held no byte ([A write that keeps failing](#a-write-that-keeps-failing)), because nothing was added since the last pass, unless a file that pass kept has since become older than `MaxFileAge`.

Consequences, stated plainly:

- **Retention deletes evidence.** Both rules delete audit files that have not been read, copied or archived. Both are counted and never silent, but a host that needs to keep the evidence must copy files out before they expire, and must size the quota for its volume. A quota deletion removes evidence before its age is reached: watch `QuotaDeletedFiles`, or set a `Logger`, which [warns of it](logging.md#quota-deletion) (not in 0.1.0).
- Because expiry runs only at a rotation, an idle writer keeps old files until its next rotation, and a very large `MaxFileBytes` means rare rotations.
- The writer's figure for the bytes on disk (`TotalBytesOnDisk`) is read from the directory at each retention pass and kept up to date by appends in between. Files that other programs add to or remove from the directory between passes are not seen until the next one. A file that another program removes while the constructor or a pass is listing the directory is left out of that listing (from version 0.2.0; in 0.1.0 it can fail the constructor or the pass: [in 0.2.0](compatibility-and-versioning.md#in-020)). A file removed before a pass lists it keeps its keys in the recent-key window, so a retry of one of its events is still answered from the window although no file holds the line. One that is removed after the listing, before the pass comes to delete it, is not counted as expired or as deleted for the quota, is not a failed deletion, and its keys leave the recent-key window (from version 0.2.0; 0.1.0 counts it as deleted). The writer checks for the file and then deletes it, two separate calls, so a file removed between them is still counted.
- **Age expiry relies on the system clock and on file modification times.** A clock that steps forwards expires files early, one that steps backwards keeps them longer, and times set by another program change what expires. The order in which the quota deletes does not depend on either ([The file format](#the-file-format)).

## Incomplete tail

When the writer starts, it inspects the end of the **newest file that is not empty**, by [the sequence](#the-file-format) (0.1.0 inspects the newest file, empty or not: [in 0.2.0](compatibility-and-versioning.md#in-020)). If its last byte is not a newline, a write failed part way earlier: the writer counts it in `IncompleteTailsFound`, sets `IsDegraded` and **leaves the file exactly as it is**. It does not append to it (it starts a new file at the first write anyway), truncate it or repair it, so the damage stays available to whoever investigates. If that file cannot be read, the writer reports `IsDegraded` without counting a tail, because it cannot say the tail is complete. A newest file that another program removes after the writer listed it is not such a file: the writer does not count it or report itself degraded, and inspects no other file in its place (from version 0.2.0; 0.1.0 reports `IsDegraded` for it: [in 0.2.0](compatibility-and-versioning.md#in-020)).

**Only that one file is judged.** An empty file (left by a crash between creating it and writing to it, or by a deletion that failed) says nothing about the file written before it, so it is passed over. An older file with a partial last line (left by a failed write in an earlier run) is not counted again. Every reader skips an incomplete last line ([Reading the files](#reading-the-files)), so a reader, not this counter, is what makes a torn tail harmless.

If that file is a symbolic link, the link is followed, the file it leads to is read as above, and a link to an empty file is passed over like an empty file (0.1.0 reads a followed link at the wrong place, by the length of the link, and can report a tail that is not there). A link that leads to nothing is passed over too (0.1.0 reports `IsDegraded` for it). The writer opens it for reading and writing, so that a link to a pipe cannot hold the constructor up; a target that the process may not both read and write is a file that cannot be read.

## Ownership

One writer owns a directory. The constructor opens `.audit.lock` in it with no sharing (`FileShare.None`) and holds it until `Dispose`, so a second writer on the same directory fails with an `IOException` at construction. What was observed on Linux (.NET 10, a local file system):

- In one process, a second writer on the same directory failed with `IOException` ("being used by another process"), and succeeded once the first had been disposed. A test holds this.
- Across processes, a second process failed in the same way while the first held the lock, and succeeded after the first exited. The lock is a `flock` advisory lock: the `flock` command run against `.audit.lock` was refused while a writer held it, and a writer was refused while the `flock` command held it. This was observed by hand and is not part of the automated suite.
- The lock is **advisory**. It stops other writers that take the lock. It does not stop another program from writing to the files, and `DOTNET_SYSTEM_IO_DISABLEFILELOCKING=1` turns the .NET file locking off: with it set, a second process constructed a writer on a directory that was already owned. A file system that does not support `flock`, or does not honour it between hosts (reasoning about network file systems such as NFS and SMB: not tested here), gives no ownership either, and the second writer **silently shares the directory**.
- **Never delete `.audit.lock`.** The lock is on that file itself, not on its name. If a clean-up of "stale lock files" removes it while a writer runs, a second writer starts on the same directory, the two delete each other's files, and the first can go on answering `DuplicateRetry` for a line in a closed file that the second deleted. The writer leaves the file in place when it is disposed, and it is never stale: the operating system releases the lock when the process ends.
- **Two writers on one directory delete each other's files.** Each writer treats every file of its own name shape except the one it has open as a closed file for retention. The other writer's live file is such a file to it. On Unix a deletion of an open file succeeds, so retention can delete a file that another writer is writing to. That writer [notices at its next write](#a-file-changed-under-the-writer), but the lines it had written there are gone (a test removes the lock file to make this happen, and is skipped on Windows). On Windows an open data file (`FileShare.Read`) cannot be deleted, so the deletion fails and is counted in `DeletionFailures` (not tested). Either way the evidence of both writers is at risk, so never run two writers on one directory by turning the locking off or sharing a volume that does not enforce it.
- The writer opens `.audit.lock` for reading and writing, so an existing one must allow both (0.1.0 needs only write access).
- On Windows the same open is a mandatory sharing mode. That was not tested. The data file is opened with `FileShare.Read`, so a reader must allow sharing for writes (`FileShare.ReadWrite`), as the [reader sample](#reading-the-files) does.

Share one writer between the threads of a process. Do not point two processes at one directory: give each its own, or put a single writer behind a service.

`Dispose` waits for a write in progress, closes the current file and releases the lock. Calling it again does nothing. After it, `WriteAsync` throws `ObjectDisposedException` and `GetStatistics` still works. It never modifies a file.

### Pipes and other special files

The writer creates only regular files. Something else with write access to the directory can put a named pipe (FIFO) there, or a link to one, and opening a pipe can wait for ever for a program at its other end. From version 0.2.0 the writer does not wait (0.1.0 blocks in the constructor: [in 0.2.0](compatibility-and-versioning.md#in-020)):

| Where the pipe is | What happens |
| --- | --- |
| `.audit.lock` is a pipe or a link to one | The constructor throws `IOException`, or `UnauthorizedAccessException` if the process may not both read and write the pipe. The message names the path. |
| The newest audit name that is not empty (the greatest sequence) is a link to a pipe | The constructor throws `IOException` and releases the lock. Remove the link. If the process may not both read and write the pipe, it cannot tell that it is one: the writer starts and reports `IsDegraded`, as for any newest file it cannot read. |
| An audit name is itself a pipe | It is listed with no length and never opened: it counts as an empty file, and retention removes it by age or quota like one. |
| An older audit name is a link to a pipe | It is never opened. Retention removes the link and leaves what it leads to. |

A retention pass opens no file, and a rotation opens no file that is already there except [the empty one it could not delete](#a-write-that-keeps-failing), for reading and writing, which does not wait; so neither can block on one. The check rests on what .NET offers: it opens the file in a way that does not wait and refuses one that cannot be sought. What it cannot detect is in [Known limits](#known-limits). This was tested on Linux only.

## Permissions

| What | Unix | Windows |
| --- | --- | --- |
| A data file and the lock file the writer creates | Mode `0600` (owner read and write), applied when the file is created | No change: the file inherits the directory's access control list |
| The directory the writer creates | Mode `0700`, where the file system keeps modes | No change: it inherits the parent's access control list |
| A missing parent of that directory | Created with the system default mode (only the final directory is restricted) | The same |
| A directory that already exists | Refused if others may write to it, or if its group may and `AllowGroupWritableDirectory` is `false`; otherwise left as it is | Left as it is, and not checked |
| A lock file that already exists | Left as it is | Left as it is |

**A directory that others may write to is refused.** Whoever may write to a directory may remove or replace the files in it, whatever the files' own modes are. From version 0.2.0, on Unix, the constructor throws `IOException` for a directory with the others write bit, sticky or not, and for one with the group write bit unless [`AllowGroupWritableDirectory`](#options-and-limits) is set, and creates nothing in it (0.1.0 uses it: [in 0.2.0](compatibility-and-versioning.md#in-020)). The message gives the directory's full path, who may write to it, its mode in octal and what to do. A link is judged by the directory it leads to. The ways to meet this:

- **Remove the permission** with `chmod go-w`. A directory you made yourself under a umask of `0002` or `0007`, the default for ordinary users on some Linux distributions, is group-writable.
- **Give a subdirectory that does not exist yet** as `DirectoryPath`, and let the writer create it with mode `0700`. This suits a world-writable mount or `/tmp`. Where others may write to the parent and it is not sticky, they can still rename the whole subdirectory, because the directories above it are not checked: remove the permission from the parent where you can.
- **Where the mount options fix the modes**, as is usual for SMB/CIFS, vfat, NTFS and the Windows drives that WSL mounts under `/mnt`, every directory, one the writer creates included, reports the mount's mode and `chmod` has no effect. Change the mount options to remove the write bits (`dir_mode`, `dmask` or `umask`, whichever the file system takes). This rests on how those file systems work and was not tested here.
- **Where only the group may write, and every member of it may be trusted with the audit files**, set `AllowGroupWritableDirectory`. Any member can then remove, replace or add files. Where the directory has a POSIX access control list, its group bits are the list's mask, so the refusal and the setting cover every user and group that the list lets write (not tested). The writer [notices a change to its open file](#a-file-changed-under-the-writer), within the limits stated there, and no change to a closed one.

Read and execute for group and others stay allowed: they can list such a directory, though the files are `0600`. The check looks at this one directory when the writer is created, and at nothing else. **It does not check who owns the directory** (an owner who is another user can remove files whatever the mode says), **access control lists, the directories above it** (whoever can write to a parent can rename the whole directory) **or a later change of mode**. The Unix behaviour is tested (and skipped on Windows). The Windows behaviour is documented from the platform's rules and was **not** tested. The files are not encrypted.

### What a refusal says

From version 0.2.0, on Unix, the constructor's message for each of these names the full path and what to do. Where a .NET exception was the cause, it is the inner exception:

| What is wrong | Exception |
| --- | --- |
| Others, or the group without the setting, may write to the directory | `IOException` |
| The directory cannot be created or reached: a directory above it may not be searched, or the one it would be created in may not be written | `UnauthorizedAccessException` |
| The directory to create, or the lock file, is on a read-only file system (tested on Linux only) | `IOException` |
| The lock file cannot be opened or created: the directory may not be written or searched, or an existing lock file may not be both read and written | `UnauthorizedAccessException` |
| The directory cannot be listed | `UnauthorizedAccessException` |
| A [pipe or another special file](#pipes-and-other-special-files) is where the writer would open one | As that section says |

A directory that may not be written, with a lock file the process can open, is not refused: the constructor succeeds and each write is `Failed` / `StorageUnavailable`. These messages hold full paths, so a host that logs the exception writes them to its log. The writer's own [log entries](logging.md#warnings-from-the-writers-and-the-reader) never hold a path. No message holds anything of an event.

## Deduplication and its limits

The writer remembers the keys (scope plus event ID) and events of the last `RecentKeyWindow` lines it wrote. Within that window it behaves like the memory writer ([Retrying safely](memory-writer.md#retrying-safely)): the same event again is `DuplicateRetry` and writes nothing, and different content for the key is `Conflict`. Identity is content equality including `ObservedAt`, never the fingerprint alone.

The window is the writer's only memory, so deduplication is bounded:

- **After `RecentKeyWindow` newer keys, a retry is written again**, and a conflicting rewrite of an old key is written as a new line, not detected. A duplicate does not refresh the window: the window is the last `RecentKeyWindow` keys written, oldest out first.
- **When retention deletes the file that holds a key's line, the key leaves the window.** A retry of an event whose only copy was deleted by age or by quota is therefore a **new write**: `Accepted` / `Retained`, and the line is on disk once more. It is never `DuplicateRetry`, because that would tell the caller the event is still held when it is on no disk, and a different event with that key is not rejected as a `Conflict` against a line that is gone. A key whose file could not be deleted stays, because its line is still there. The window can then hold fewer than `RecentKeyWindow` keys (a place a deleted key freed is not refilled by an older one). An open file that another program changes loses its keys as well ([A file changed under the writer](#a-file-changed-under-the-writer)). A closed file that someone else deletes is not noticed ([Known limits](#known-limits)), except that one removed after a pass listed it for deletion [loses its keys too](#rotation-quota-and-expiry).
- **After a restart the window is read back from the files** (from version 0.2.0; 0.1.0 starts with an empty window). It can hold less than it did ([below](#the-window-after-a-restart)).
- A key enters the window only after its line was written, so an `Unknown` or `StorageUnavailable` write is not remembered. A retry of an `Unknown` write can leave the event in the files twice.
- The window holds the event objects, not bytes, up to `RecentKeyWindow` of them, each with the name of the file that holds its line.

**The files can therefore contain duplicates.** A reader must collapse them by scope and event ID. Do not use this writer to prove that an event was recorded exactly once.

### The window after a restart

From version 0.2.0 the constructor fills the window from the newest files, by [the sequence](#the-file-format), reading each from its end. A retry of an event that is read back is `DuplicateRetry`, and a different event with its key is `Conflict`, as before the restart. 0.1.0 writes both as new lines ([in 0.2.0](compatibility-and-versioning.md#in-020)). An event whose write returned `Unknown` is read back too if its whole line reached the file.

- **Which line wins.** Where the files hold one key twice, the newest line is the one remembered, whatever the older ones hold, and the key takes that line's place in the eviction order. That is what the writer that wrote them held, because it writes a key again only after the key has left its window. A reader that [collapses duplicates](#reading-the-files) keeps the first; the two differ only where two lines have one key and different content.
- **Only what the writer writes is taken.** A line counts only if it ends in a newline and is byte for byte the canonical record of an event that is valid now. Everything else is skipped, without a report: an incomplete last line, NUL bytes, other text, a record of a later schema version, a line longer than any the writer writes, and a line that 0.1.0 wrote with a Hangul filler in an identifier, which is [refused now](event-reference.md#identifiers-stored-by-010). In invariant globalization mode a line with a non-ASCII identifier is skipped too, because the identifier is refused there.
- **The work is bounded, whatever the files hold.** The window keeps at most `RecentKeyWindow` keys. At most that many files that are not empty are read, and at most 4,097 bytes (the longest line and its newline) for each key of the window, never more than `MaxTotalBytes` in all. With the defaults that is at most 256 files and 1,048,832 bytes. One buffer of 64 KiB holds what is being read, whatever the size of a file or the length of a line. Where duplicates, damaged lines or other bytes use up the allowance, the window holds fewer keys: the reading stops, and does not skip on to older files. What it costs is in [performance](performance.md#constructing-the-jsonl-writer).
- **Unreadable files and links.** A file that cannot be opened or read is left out, without a report. The [tail check](#incomplete-tail) reads only the end of the newest file that is not empty, and reports `IsDegraded` if that fails. A link is never read for this, so a key is remembered only for a line in a file of the directory. Nothing here stops the writer from starting, and nothing is modified.
- **A key read back is forgotten like any other**: when retention deletes its file, or when newer keys push it out.

## Cancellation and saturation

The write is synchronous, so a caller waits (blocks its thread) while an earlier write finishes. The wait is bounded: `MaxWaitingWrites` places, and then `Saturated`. The bound is the point: a lock with unlimited waiters would retain every blocked request. Cancellation is honoured before the write starts, before the lock and again once it is taken, but a caller already waiting for the lock cannot be woken by it. `Dispose` takes the same lock, so it also waits for a write in progress ([Known limits](#known-limits)). `GetStatistics` does not ([Counters](#counters)).

A call that returns `Saturated` should not be retried in a tight loop. Retry later with backoff, or withhold the action if the route requires audit and raise a health signal.

## Sizing

The writer has four numbers to choose, and the defaults are trial values, not measured requirements ([Options and limits](#options-and-limits)). This section is arithmetic, not measurement: the inputs are assumptions you replace with your own, and the figures below are an **example**.

- **Line size.** A line is the event's canonical encoded size plus one byte for the newline. Read `GetCanonicalEncodedSize()` on your own events. The decision event used in this package's tests is 407 bytes, and a decision with longer references and some finding codes is larger; the example uses 560 bytes (an assumed figure, so 561 with the newline). The largest valid event is 3,332 bytes.
- **`MaxTotalBytes` (the quota).** After a retention pass, the closed files hold at most `MaxTotalBytes - MaxFileBytes`, and more than `MaxTotalBytes - 2 x MaxFileBytes` once the quota has begun deleting (the pass deletes only while the closed files plus `MaxFileBytes` exceed the quota, and no file is larger than `MaxFileBytes`). So retention in days is about `(MaxTotalBytes - MaxFileBytes) / (events per day x line size)`, and to be sure of keeping at least `D` days: `MaxTotalBytes >= D x events per day x line size + 2 x MaxFileBytes`. A test holds the lower bound.
- **`MaxFileBytes`.** Evidence is deleted a whole file at a time, so a smaller file gives finer retention. Each rotation lists the directory, so many tiny files cost more. Choose it so that the quota holds several files (tens to a few hundred), and a file holds thousands of lines.
- **`MaxFileAge`.** Set it to the retention you need. If the age expires files before the quota does, retention is by policy (`ExpiredFiles`); if `QuotaDeletedFiles` rises, the quota is deleting evidence before its age and is too small for the volume.
- **`MaxWaitingWrites`.** It bounds how many threads one stalled write can block. A healthy write holds the lock for microseconds ([performance](performance.md#the-jsonl-open-file-check) measured 4.3 to 4.9 microseconds for a whole append with the open file check, lock and write included, on one busy virtual machine), so at ordinary rates the lock is almost never contended and the number is not set by the rate. Set it by the threads you can afford to block while the disk stalls: `MaxWaitingWrites / events per second` is how long a stall takes to fill the places, after which callers get `Saturated` at once.
- **`RecentKeyWindow`.** It should cover the events written between an original and its latest retry: `peak events per second x longest retry delay in seconds`. A large window also makes the constructor read more ([performance](performance.md#constructing-the-jsonl-writer)). The window holds the event objects, so its memory grows with the number ([the memory model](encoded-size-model.md#encoded-size-is-not-managed-memory) describes what a retained event costs). A key also leaves the window when its file is deleted, so the window cannot outlive the retention.

The example, from these assumed inputs:

| Quantity | Formula | Example |
| --- | --- | ---: |
| Events per day (assumed) | input | 1,000,000 |
| Line size in bytes (assumed record of 560 bytes plus the newline) | input | 561 |
| Bytes per day | events per day x line size | 561,000,000 |
| `MaxFileBytes` (64 MiB, chosen) | input | 67,108,864 |
| Lines in a full file | `MaxFileBytes` / line size, rounded down | 119,623 |
| Retention wanted, in days (assumed) | input | 14 |
| Least `MaxTotalBytes` for that | days x bytes per day + 2 x `MaxFileBytes` | 7,988,217,728 |
| `MaxTotalBytes` (8 GiB, chosen) | input | 8,589,934,592 |
| Files the quota holds | `MaxTotalBytes` / `MaxFileBytes` | 128 |
| Days kept at least | (`MaxTotalBytes` - 2 x `MaxFileBytes`) / bytes per day, rounded down | 15 |
| Peak events per second (assumed) | input | 50 |
| Longest retry delay in seconds (assumed) | input | 60 |
| `RecentKeyWindow` at least | peak events per second x delay | 3,000 |
| Waiting places (the default) | `MaxWaitingWrites` | 32 |
| Seconds to fill them in a stall at the peak rate | `MaxWaitingWrites` / peak events per second, rounded to two decimals | 0.64 |

A test recomputes every figure in this table from its inputs. Count what happens with your own numbers before you rely on them, and watch `QuotaDeletedFiles` and `TotalBytesOnDisk` once the writer runs.

## Containers and platforms

> These notes on containers, read-only root file systems and full disks come from reading the code and from injected failures. A read-only remount and a container deployment were not run. A full disk was run once by hand, for expiry only, on a 256 KiB `tmpfs` on Linux: once the writer's files had expired it deleted them and accepted writes again. That run used the code that is in version 0.2.0, not in 0.1.0, and is not part of the automated suite.

- **A memory-backed directory loses the evidence.** A `tmpfs` mount (a container's `emptyDir` with a memory medium, `/dev/shm`, a RAM disk) keeps the files in memory. They are gone when the container, the pod or the host restarts, and they count against the memory limit. The writer cannot tell. Point `DirectoryPath` at a volume that survives the restart if the evidence must.
- **A read-only root file system needs a writable mounted directory.** The writer creates its directory, its lock file and its data files. Mount a writable volume and give its path as `DirectoryPath`. A directory that cannot be created, or a lock file that cannot be opened, throws `IOException` or `UnauthorizedAccessException` from the constructor ([Options and limits](#options-and-limits)).
- **Give each instance its own directory.** Replicas of a service, the old and new instances of a rolling update that overlap, and a ReadWriteMany volume or a network share all put two writers on one directory when the path is the same. The lock refuses the second writer only where it is enforced; where it is not (`DOTNET_SYSTEM_IO_DISABLEFILELOCKING` set, or a file system that does not honour `flock` between hosts, such as NFS or SMB in some configurations: reasoning, not tested here), the second writer silently shares the directory and **each writer's retention can delete the other's live file** ([Ownership](#ownership)). Put the instance name in the path, and give each writer its own `WriterId`.
- **A mounted volume is often group- or world-writable**, which [the writer refuses](#permissions). Give it a subdirectory of the mount for the writer to create; where the mount options fix the modes (an SMB share mounted with CIFS, for example), the subdirectory gets the same mode, so the options must remove the write bits. In Kubernetes, a pod `fsGroup` can add group write to every directory of a volume each time it is mounted, including one the writer created, so that the next start is refused; `fsGroupChangePolicy: OnRootMismatch`, no `fsGroup`, an init step that runs `chmod go-w`, or `AllowGroupWritableDirectory` where the group may be trusted with the files, avoids it. This is reasoning from the platform's documented behaviour and was not tested.
- **Another program reads files with the mode the writer gives them.** On Unix a data file is `0600`, so a log shipper or a sidecar that runs as a different user cannot read it ([Permissions](#permissions)). Run the reader as the same user, or copy the files with a process that can. A reader opens them with sharing for writes ([Reading the files](#reading-the-files)).
- **Dispose the writer on shutdown** so the current file is closed and the lock is released. A killed process loses no flushed line, but it leaves the lock to the operating system, which releases it when the process ends.

## When storage fails

| What happens | Receipt | What moves | The files |
| --- | --- | --- | --- |
| A new file cannot be created: the directory is gone or not writable, the volume is read-only or has no room to create a file | FAILED / `StorageUnavailable`: nothing was written | `StorageUnavailableWrites`, and warning `JsonlWriterUnavailable` (2002) with a `Logger`. Not degraded, unless closing the previous file also failed. | None is left. |
| A write or a flush fails: the disk fills while a file is open, the device errors, or the volume turns read-only after the file was opened | UNKNOWN | `UnknownWrites`, `FilesCreated` (one more file per attempt, unless an empty one is written to again), and `IsDegraded` | The file is abandoned. It is removed if it holds no byte (or written to next if it cannot be removed), and kept if it holds any ([A write that keeps failing](#a-write-that-keeps-failing)). |
| A deletion fails during retention | The append still succeeds | `DeletionFailures` and `IsDegraded` | The files stay, so the directory can exceed its quota. |
| Another program deletes, renames or truncates the open file, or the directory | The append goes to a new file, or is `StorageUnavailable` if none can be opened | `OpenFilesChanged` and `IsDegraded`; nothing for a truncation that lands between the check and the write | [The changed file is left](#a-file-changed-under-the-writer); its lines may be lost. |

What to watch, read from `GetStatistics()`, which does not wait for a write that is stuck:

- **The rates of `UnknownWrites` and `StorageUnavailableWrites`.** `IsDegraded` is sticky, so it says that damage happened, not that the writer is failing now. A counter that moves says it is failing now.
- **`UnknownWrites` or `FilesCreated` rising while `AppendedEvents` does not.** Every failed attempt starts a file, or opens the empty one that could not be deleted.
- **`QuotaDeletedFiles`, `DeletionFailures` and `TotalBytesOnDisk` against `MaxTotalBytes`.** A full volume often shows here first.
- **`OpenFilesChanged`.** Something else is removing or changing the files.

What to do:

- **Treat repeated `Unknown` or `StorageUnavailable` receipts as storage down.** A route that must have the evidence withholds the action ([Requiring durable evidence](durable-evidence.md)), and the host retries later with its own back-off: the writer never retries and has none, and every failed attempt costs a file opening and, for an empty file, a deletion.
- **The writer needs no replacement to recover.** The next write opens a new file, so once the cause is fixed (space freed, the volume writable again) writes succeed again, and the abandoned file stays as it was. A test holds this.
- **Replace the writer to clear `IsDegraded`, and after the volume was replaced or remounted.** Dispose it, look at the newest files, then create a new writer on the directory: it reports a torn tail in the newest file that is not empty ([Incomplete tail](#incomplete-tail)). A writer whose directory was removed or renamed reports it at its next write, on Unix, and answers `StorageUnavailable` until a directory is at the path again. The lock it holds is then on the old directory's lock file, not the new one, so replace the writer.

## Known limits

These are limits of the design, not defects, and each is stated so that a host can plan around it. None has a code change planned without the maintainer's decision.

- **Age expiry relies on the system clock and on file modification times** ([Rotation, quota and expiry](#rotation-quota-and-expiry)). The order of the files does not.
- **`Dispose` waits behind a write in progress.** A write that hangs on a stuck disk or a network file system holds the lock, so shutdown stalls with it. `GetStatistics` [does not wait](#counters), but it cannot show the write that is stuck.
- **The check of the open file has a blind spot.** A [changed file](#a-file-changed-under-the-writer) is told apart by its name, length and modification time, because .NET cannot say whether a name and an open handle are one file. A file put at the name with the same length and the same time, such as a copy made with `cp -p` and moved over the original, passes for it, and later lines go to a file with no name. So does a change that restores the length and leaves the file at its name, and a change made while a write is in progress can lose that write's line. A truncation that lands between the check and the write is never detected, neither by the next write nor by `Dispose`: the line sits behind NUL bytes, the earlier lines are lost, their keys are kept and nothing is reported. `shortcut: a file put at the name with the same length and modification time passes for the open one, upgrade when .NET can tell whether a name and a handle are one file`. The writer rotates and expires its files itself: **leave `audit-*.jsonl` out of every rotation and clean-up tool**, and to ship the files elsewhere copy them and change nothing.
- **A closed file that another program changes or removes is not noticed.** Only the open file is checked. A retry of an event in a removed closed file is still answered from the recent-key window until the key leaves it.
- **The window after a restart is only what the files give back.** A retry of an event that is not read back, because it lies beyond [the bounds](#the-window-after-a-restart), its file cannot be read or is a link, or its line was damaged, is written again, and a conflicting event with its key is not detected. A well-formed line is believed as it stands, whoever wrote it: whoever may write to the files can add one, and the writer then answers `DuplicateRetry` or `Conflict` for that key. There is no signature; the directory's [permissions](#permissions) are what stands against it.
- **A retargeted directory link and a network file system are not covered.** Where `DirectoryPath` is a symbolic link, its mode is checked once, for the directory it led to at start. If the link is pointed elsewhere, the writer finds its open file gone at its next write and writes into the new target, whose mode is not checked, while its lock stays in the old one. On a network file system the check reads the attributes the client has, which may be cached, so a change made from another host may be noticed late or not at all. Both follow from the code and neither is tested.
- **Not every special file is recognised.** .NET has no way to ask what kind a file is, or to open one without waiting, so the writer [recognises a pipe](#pipes-and-other-special-files) only by what it does. A device that accepts a seek, such as `/dev/null` behind a link, is used as if it were a file (behind `.audit.lock` it then locks the device and not the directory); a device that makes its opener wait can still block the constructor; and so can a file that another program swaps for a pipe while the constructor is between listing or looking at it and opening it. All of these need write access to the directory, which on Unix [only its owner has](#permissions), unless `AllowGroupWritableDirectory` lets its group have it, the mode was changed after the writer started or an access control list says otherwise. `shortcut: special files are found by opening them, upgrade when .NET can tell a file's kind or open without waiting`.
- **A `MaxTotalBytes` equal to `MaxFileBytes` deletes the file just closed at every rotation**, because the quota reserves room for the new file to fill and leaves none for a closed one. Only the current file survives. That is the smallest quota the writer accepts and it keeps one file of evidence: size the quota for several files.

## Reading the files

A reader of these files follows three rules. The writer is allowed to leave an incomplete line and to write an event twice, and another program can damage a file:

1. **Skip an incomplete last line.** A file whose last byte is not a newline ends in a partial line: ignore the bytes after the last newline. Only a line ended by a newline is a record.
2. **Collapse duplicates by scope and event ID.** Keep the first. Two lines with the same key and different content should not occur within the window; if they do (outside the window, which after a restart holds [only what was read back](#the-window-after-a-restart)), that is a conflict for the host to look at.
3. **Report a line that does not parse, and read on.** The writer does not write one, so something changed the file. After a truncation that happened [while a write was in progress](#a-file-changed-under-the-writer), or under 0.1.0, the line can hold a whole record behind NUL bytes.

Read the files in the order they were written: by the sequence as a number, then by the timestamp ([The file format](#the-file-format)). A plain text sort of the names puts the timestamp first, which is wrong when the clock has stepped backwards. Open them with sharing, because the writer may still hold the current one.

<!-- sample: jsonl-read -->
```csharp
public static (List<(string Scope, string EventId)> Keys, List<int> UnreadableLines) ReadAuditKeys(string path)
{
    // Open with sharing: the writer may still hold the file, and on Windows a reader must allow it to.
    using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    using MemoryStream copy = new();
    stream.CopyTo(copy);
    ReadOnlyMemory<byte> bytes = copy.ToArray();

    HashSet<(string, string)> seen = [];
    List<(string Scope, string EventId)> keys = [];
    List<int> unreadable = [];
    int start = 0;
    int lineNumber = 0;
    while (true)
    {
        int length = bytes.Span[start..].IndexOf((byte)'\n');
        if (length < 0)
        {
            // Whatever follows the last newline is an incomplete line, left by a write that failed part way. Skip it.
            break;
        }

        ReadOnlyMemory<byte> text = bytes.Slice(start, length);
        start += length + 1;
        lineNumber++;

        try
        {
            using JsonDocument line = JsonDocument.Parse(text);
            string? scope = line.RootElement.GetProperty("scope").GetString();
            string? eventId = line.RootElement.GetProperty("eventId").GetString();

            // The same event can appear more than once (a retry outside the writer's recent-key window, or after a restart).
            // Collapse by scope and event ID, and keep the first.
            if (scope is null || eventId is null)
            {
                unreadable.Add(lineNumber);
            }
            else if (seen.Add((scope, eventId)))
            {
                keys.Add((scope, eventId));
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            // The writer does not write such a line: something else changed the file. Report it and read on.
            unreadable.Add(lineNumber);
        }
    }

    return (keys, unreadable);
}
```

It returns the keys and the numbers, from 1, of the lines it could not use. The sample needs `using System.Text.Json;`. This package has no read API for these files: a host reads them itself.

## Counters

`GetStatistics()` returns one `JsonlAuditWriterStatistics`. Counters start at zero when the writer is created and only grow. Byte counts include each line's newline.

From version 0.2.0 it does not wait for a write in progress, however long that write's file I/O takes (0.1.0 waits: [in 0.2.0](compatibility-and-versioning.md#in-020)). The values are those left by the last operation that finished (the start, a write or `Dispose`), all of one moment: a write still in progress, and the retention pass or the check it runs, do not show until it ends. The exception is `SaturatedWrites` and `CancelledWrites`, which are always current, because those writes are refused before they reach the file, so they can be ahead of the rest. At rest, every write ends in exactly one counted outcome:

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
| `FilesCreated` | Files this writer started, including a file it removed empty after a failed write. A file that could not be deleted and is written to again is counted once. |
| `ExpiredFiles`, `ExpiredBytes` | Closed files deleted for age. Evidence lost by policy. |
| `QuotaDeletedFiles`, `QuotaDeletedBytes` | Closed files deleted, oldest first, to stay within the quota. Evidence lost before its age was reached. |
| `DeletionFailures` | Deletions that failed (including an empty abandoned file that could not be removed), and retention passes that could not list the directory. The files stay. |
| `IncompleteTailsFound` | 0 or 1: the newest file that is not empty ended without a newline when the writer started. |
| `OpenFilesChanged` | Times the writer found that another program had removed, renamed, truncated or replaced the file it had open ([A file changed under the writer](#a-file-changed-under-the-writer)). Each may be evidence lost. Always 0 on Windows. |
| `CurrentFileBytes` | Bytes in the file being written, or 0 when none is open (before the first write, and after a failure abandoned it). |
| `TotalBytesOnDisk` | Bytes of every audit file as of the last retention pass, plus what has been appended since. After an `Unknown` write the figure omits the bytes that write may have left, until the next rotation. |
| `IsDegraded` | Sticky damage flag ([Degraded](#degraded)). |

## What it does not do

- It does not return COMMITTED and it does not call `fsync`. It is not durable evidence.
- It does not queue, batch, retry or run a background thread. A failed write is reported, never retried.
- It does not repair, truncate or rewrite a file. It reads the files of earlier runs only at start, to inspect one tail and to [read back recent keys](#the-window-after-a-restart). It deletes a file only whole: by age, by quota, or an abandoned file that holds no byte.
- It does not rate-limit, redact, encrypt or sign. Validation happens when the event is built ([Privacy and data handling](privacy-and-data-handling.md#the-jsonl-file)). There is no tamper evidence: anyone with write access to the directory can change a file.
- It provides no read or query API and no tailing.
- It does not enforce one writer per directory against a program that ignores the lock.

Next: [Errors and outcomes](errors-and-outcomes.md), [Requiring durable evidence](durable-evidence.md), [Troubleshooting](troubleshooting.md#jsonl-writer).
