# Troubleshooting

Question-led. Each answer links to the page that owns the fact.

## Why did my retry return FAILED / Conflict?

A retry is only a duplicate if it is the same event: the same object, or equal in every field. If you rebuilt the event and stamped a fresh `ObservedAt` (even one millisecond later), the content differs and the writer rejects it. Keep the event and retry with it. See [Memory writer](memory-writer.md#retrying-safely).

## Why FAILED / Cancelled, but my event is retained?

That is expected: FAILED describes this append only. See the FAILED row in [Concepts](concepts.md#receipts).

## Why was my code or identifier rejected?

Check, in order: length (64 UTF-8 bytes for an identifier, 48 ASCII characters for a code); characters (letters, decimal digits and `_ - . :`, first character a letter or digit; no spaces, no combining marks, and none of the Hangul fillers `U+115F`, `U+1160`, `U+3164` and `U+FFA0`, which look blank and which 0.1.0 accepts); Unicode Normalization Form C (an angstrom sign `U+212B`, a Kelvin sign or a Hangul syllable spelled as separate jamo is rejected; a decomposed `é` is rejected earlier, as a combining mark); a run of 40 or more hex digits (one separator between digits does not break it); and, for identifiers and references only, a credential marker such as `secret` or `bearer`. The exception names the parameter but never shows the value. Under invariant globalization mode every non-ASCII identifier is rejected. See the [event reference](event-reference.md#identifiers) and [Privacy and data handling](privacy-and-data-handling.md).

## Why was my 64-hex digest rejected, and what do I use?

The long-hex check rejects 40 or more hex digits. Use a truncated digest, base32 or base64url with a prefix, or a scoped revision identifier. See [Referencing content hashes](event-reference.md#referencing-content-hashes).

## Why EventTooLarge?

The event's canonical encoded size exceeds the writer's `MaxEventBytes`. A default writer admits every valid event, so this means you configured a smaller limit. See [Memory writer](memory-writer.md#options-and-limits) and the [encoded-size model](encoded-size-model.md).

## Why do 17 finding codes, or a duplicated code, throw?

The type never truncates or deduplicates: that would hide a finding, so it rejects the whole event. Cap and de-duplicate codes before you construct the event. See [Event reference](event-reference.md#the-event-never-omits-it-rejects).

## Why is a decision with no references accepted?

The type validates form and kind shape only. Which references and codes a route requires is a host decision. See [Event reference](event-reference.md#what-the-type-validates-and-what-it-leaves-to-the-host).

## Why does my receipt not satisfy the durable gate?

Use `receipt.IsCommittedFor(configuredWriterId, entry)`. It is false when the status is not COMMITTED (the memory writer, the JSONL writer and the log mirror never return it), when the `WriterId` differs from the one you configured, or when the receipt is for another event: different scope, event ID, kind, operation, item, attempt or content fingerprint. A rebuilt event with a different `ObservedAt` has a different fingerprint. See [Requiring durable evidence](durable-evidence.md).

## Why did `AuditReceipt` construction throw?

The status and reason are incoherent (for example COMMITTED with `Cancelled`, or ACCEPTED with `Saturated`), the writer ID is not a valid identifier, or the event is null. See [Errors and outcomes](errors-and-outcomes.md#auditreceipt).

## Why does my writer report `Unspecified` and a null `WriterId`?

You read them through an `IAuditWriter` reference and the writer does not implement the members, so the defaults apply. A writer written for the one-method interface reports `Unspecified` and `null` until it is updated. If it does declare a `WriterId` or `Durability`, the type must be exactly `string?` and `AuditWriterDurability`: a same-named member of another type silently leaves the default in force. See [Implementing a writer](implementing-a-writer.md#describing-the-writer).

## Why does my host reject a writer for a durable route?

The route accepts only a writer that reports `Durable`, with the identity you configured. Every other level, including that of an older writer, fails the check ([the levels](durable-evidence.md#choosing-and-checking-the-authoritative-writer)). `EfAuditWriter<TContext>` reports `Durable`; the JSONL writer, the memory writer and the log mirror never will. See [Requiring durable evidence](durable-evidence.md#choosing-and-checking-the-authoritative-writer).

## What do FAILED / `Saturated` and FAILED / `StorageUnavailable` mean?

Both mean this append stored nothing. `Saturated`: the writer was at its admission limit and refused the append before touching anything. `StorageUnavailable`: the file or connection could not be used. The memory writer never returns either; the JSONL writer and the EF Core writer return both ([JSONL](#jsonl-writer), [EF Core](#ef-core-writer)), and the log mirror only `StorageUnavailable`, with a meaning of its own ([below](#why-does-the-log-mirror-answer-failed--storageunavailable)). See [Errors and outcomes](errors-and-outcomes.md#receipt-outcomes-from-the-memory-writer).

## How do I hear that the writer or reader is in trouble?

Set `Logger` in its options ([Logging](logging.md#warnings-from-the-writers-and-the-reader)). Warnings are off by default. An unavailable database or directory is one of the conditions: the JSONL writer logs `JsonlWriterUnavailable` (2002), the EF Core writer `EfWriterUnavailable` (2103) and the reader `EfReaderRefused` (3000) with the status `StorageUnavailable`. A condition is logged at once and then at most once a minute, so count receipts or read statuses if you need every occurrence.

## Why does the log mirror answer FAILED / `StorageUnavailable`?

`Information` is not enabled for the category `EccentricWare.Web3.Auditing.Mirror`, so nothing was handed over. Check the host's log filters. A rule for `EccentricWare.Web3.Auditing` matches by prefix and covers the mirror too: add a rule for the mirror's own category ([Logging](logging.md#receipts)).

## Why does the log mirror answer UNKNOWN?

The logger or one of its providers threw, so the writer cannot tell whether the entry was emitted. The exception does not reach the caller: look for the failure in the provider's own diagnostics. From version 0.2.0 `LogMirrorAuditWriter.LoggingFailures` counts these writes ([Logging](logging.md#receipts)).

## Why does my log show a type name instead of the finding codes?

At the log mirror's `Full` level, 0.1.0 hands `FindingCodes`, `GapCodes` and `EvidenceReferences` to the logger as `ImmutableArray<string>`, which some formatters write as a type name. From version 0.2.0 they are a read-only list whose text is its items, so a sink that casts the field to `ImmutableArray<string>` has to change ([in 0.2.0](compatibility-and-versioning.md#in-020)).

## JSONL writer

The [JSONL writer page](jsonl-writer.md) owns the behaviour. Short answers:

### Why is my JSONL writer degraded?

`IsDegraded` means the writer found or caused damage to its files, or could not tell or tidy them: the newest file that is not empty ended without a newline when it started (`IncompleteTailsFound`) or could not be read; a write failed during or after the write call (`UnknownWrites`); a file would not close; another program removed or changed the open file (`OpenFilesChanged`); or a deletion or a listing of the directory failed (`DeletionFailures`). Read the counters to see which. An unreadable newest file and a failed close have none: with a `Logger`, [warning 2000 (`JsonlWriterDegraded`)](logging.md#warnings-from-the-writers-and-the-reader) names the cause. It never clears for the life of the writer, because the damage stays in the files. Deal with the cause, then create a new writer. The writer keeps writing while degraded. See [Degraded](jsonl-writer.md#degraded).

### Why FAILED / `Saturated` from the JSONL writer?

More writes were in progress than the one writing plus `MaxWaitingWrites` waiting ones, so this call returned at once and stored nothing. A write is synchronous and the writer holds one lock, so a slow disk or a burst of callers fills the places. Retry later with backoff. See [Cancellation and saturation](jsonl-writer.md#cancellation-and-saturation).

### Why UNKNOWN from the JSONL writer?

A failure during or after the write call (a full disk, a lost file handle). The line may be complete, partial or absent. Look for the scope and event ID in the files, or write the same event again and let a reader collapse duplicates. On a full volume the writer deletes its own files as they expire, if it can still create a new one (0.1.0 does not while every write fails with nothing written); otherwise free space yourself. See [When something fails](jsonl-writer.md#when-something-fails).

### I found a line that is cut off at the end of a file

An incomplete last line is left by a write that failed part way. The writer never repairs it and never writes after it, and a reader skips it: bytes after the last newline are not a record. See [Incomplete tail](jsonl-writer.md#incomplete-tail) and [Reading the files](jsonl-writer.md#reading-the-files).

### Why does a line start with NUL bytes, or not parse?

Another program truncated the file while the writer was writing to it, or, with 0.1.0, at any time while it had the file open, as logrotate's `copytruncate` does: the writer writes at its own position, so a run of NUL bytes comes before the next line. From version 0.2.0 the writer [notices a truncation before its next write](jsonl-writer.md#a-file-changed-under-the-writer) and starts a new file, but what was in the truncated file is gone all the same; one that lands during a write, after that check, is never reported. Stop the tool from touching these files; the [reader sample](jsonl-writer.md#reading-the-files) reports such a line and reads on.

### Why does the file hold the same event twice?

Deduplication covers only the last `RecentKeyWindow` keys, and a retry of an `Unknown` write is written again. After a restart the writer [reads recent keys back from the files](jsonl-writer.md#the-window-after-a-restart), as far as its bounds reach (0.1.0 starts with none). A reader collapses duplicates by scope and event ID. See [Deduplication and its limits](jsonl-writer.md#deduplication-and-its-limits).

### Why does my health check hang, or shutdown stall, with the JSONL writer?

`Dispose` waits for a write in progress, so a write stuck on a slow disk or a network file system stalls shutdown. From version 0.2.0 `GetStatistics` does not wait; in 0.1.0 it does, so a health check that reads it stalls too. See [Counters](jsonl-writer.md#counters).

### Why did retention delete a newer file before an older one, or the wrong file look newest?

0.1.0 orders files by the timestamp in their names, so a clock that stepped backwards (a time correction, a restored virtual machine) breaks the order. From version 0.2.0 [the sequence in the name](jsonl-writer.md#the-file-format) orders them. Age expiry still follows the clock and the file modification times.

### My writer says ACCEPTED but I cannot find the file

Something deleted, moved or renamed the open file or its directory. From version 0.2.0 the writer notices before its next write, writes that one to a new file and reports `IsDegraded` and `OpenFilesChanged` ([A file changed under the writer](jsonl-writer.md#a-file-changed-under-the-writer)); the lines of the old file may be lost. 0.1.0 does not notice until its next rotation, and until then, on Unix, it writes into the unlinked file. Also check that you are looking in the directory the writer was given: a relative path is resolved against the current directory once.

### Why does the JSONL writer's constructor say that the directory may be written to by others?

From version 0.2.0, on Unix, a directory with the others write bit is refused, and so is one with the group write bit unless `AllowGroupWritableDirectory` is set. The message names the directory and its mode. Run `chmod go-w` on it (a directory made under a umask of `0002` or `0007` has the group bit), or give a subdirectory that does not exist yet for the writer to create. Where the mount options fix the modes (SMB/CIFS, vfat, NTFS, WSL `/mnt`), `chmod` has no effect and a new subdirectory gets the same mode, so the mount options must remove the write bits. See [Permissions](jsonl-writer.md#permissions).

### Why did constructing a second JSONL writer throw `IOException`?

One writer owns a directory, through an exclusive lock on `.audit.lock`. Dispose the first writer, or use a directory of its own. **Do not delete `.audit.lock` to get past the error**: the lock is on the file itself, so a second writer then starts beside the first and each deletes the other's files. See [Ownership](jsonl-writer.md#ownership). An `IOException` that names a file that cannot be sought is something else: a [named pipe in the directory](jsonl-writer.md#pipes-and-other-special-files), which another program put there.

### Why does the JSONL writer's constructor throw `UnauthorizedAccessException`, or never return?

`UnauthorizedAccessException`: the process may not use the directory or, from version 0.2.0, may not read an existing `.audit.lock`, which the writer now opens for reading and writing (0.1.0 needs only write access). Never returning is 0.1.0 with a [named pipe](jsonl-writer.md#pipes-and-other-special-files) at the lock file or behind a link under the newest audit name; 0.2.0 does not wait there. 0.1.0 can also throw `FileNotFoundException`, when another program removes a file while the writer lists the directory, or `ArgumentOutOfRangeException`, for a file time outside the years 1 to 9999; 0.2.0 does neither ([in 0.2.0](compatibility-and-versioning.md#in-020)).

### Where did my old files go?

Retention deleted them at a rotation: files older than `MaxFileAge`, or the oldest closed files to stay within `MaxTotalBytes`. Both are counted (`ExpiredFiles`, `QuotaDeletedFiles`), and with a `Logger` the quota's deletions, not those for age, are also warned about as `JsonlQuotaDeleted` (2003) ([quota deletion](logging.md#quota-deletion); not in 0.1.0). Copy files out before they expire if you need to keep them. See [Rotation, quota and expiry](jsonl-writer.md#rotation-quota-and-expiry).

## EF Core writer

The [EF Core writer page](ef-writer.md) owns the behaviour. Short answers:

### Why ACCEPTED and not COMMITTED from the EF Core writer?

It could not verify durability for that write. On SQLite: `PRAGMA synchronous` is not FULL or EXTRA on the connection the write used (a connection string, a connection interceptor or the host set `NORMAL` or `OFF`), the journal mode is `delete`, SQLite's default mode, and `synchronous` is not `EXTRA` ([switch to `wal` or set `EXTRA`](ef-writer.md#getting-committed-on-a-database-in-delete-mode)), the journal mode is MEMORY or OFF, the database is in memory, or the audit table is not in the main database: it is only in an attached one, or a `TEMP` table or view of the same name shadows it ([the table must be in main](ef-writer.md#when-durability-is-established)). The `delete` mode and main database conditions are from version 0.2.0: 0.1.0 answers COMMITTED with `FULL` in `delete` mode, or for a table outside the main database ([in 0.2.0](compatibility-and-versioning.md#in-020)). On PostgreSQL with `StrictDurabilityCheck`: `synchronous_commit` is `off` for the writer's session (the server's setting, the database's, the role's or the connection string's), or the server runs with `fsync` or `full_page_writes` off; a managed service may report one of them off by design. On PostgreSQL without that option (the default), and on another provider: `AssertDurableCommit` is not set. `AssertDurableCommit` has no effect on SQLite, or on PostgreSQL with the option. See [When durability is established](ef-writer.md#when-durability-is-established).

### Why does `WriteAsync` throw `InvalidOperationException`?

It is a misconfiguration, and the writer stored nothing. Five causes: an ambient `TransactionScope` is active (write outside it or inside a `TransactionScopeOption.Suppress` scope), the factory returned a context that already has a transaction (return a clean context on its own connection), the context has changes that are not saved (return a new or pooled context for every call, not one the application also works with; the writer checks this from version 0.2.0, and 0.1.0 commits the changes with the audit row), the context is enlisted in a `System.Transactions` transaction with `Database.EnlistTransaction` (do not enlist the audit context; the writer checks this from version 0.2.0, and 0.1.0 answers with a receipt), or the context's model does not call `modelBuilder.AddWeb3Auditing()`. An `InvalidOperationException` from the context's `OnConfiguring`, `OnModelCreating` or model building, for example when no database provider is configured, arrives the same way through the returned task, and so does a `MissingMemberException` from the first use of the context ([trimmed builds](#why-does-the-reader-throw-or-the-writer-fail-in-a-trimmed-or-native-aot-application)). See [Transactions](ef-writer.md#transactions).

### Why FAILED / `StorageUnavailable` every time?

Something fails before the save: the context uses the in-memory provider, on which the writer cannot set its command timeout, the factory throws, the context's `OnConfiguring` or `OnModelCreating` throws something other than `InvalidOperationException` or `MissingMemberException` when the writer first uses it (a receipt from version 0.2.0; in 0.1.0 the exception escapes: [in 0.2.0](compatibility-and-versioning.md#in-020)), the connection cannot be opened (for SQLite a missing directory or a permission; for a server one that cannot be reached, a database that does not exist or a pool with no free connection) or the durability check fails (on SQLite another connection's exclusive lock in a rollback-journal database, where a PRAGMA waits up to `CommandTimeout` and then gives up; on PostgreSQL with `StrictDurabilityCheck` a server that refuses or does not answer the settings read, or a pooled connection the server had closed). The receipt does not say which, by design: nothing was stored. With a `Logger` set, the writer's [warning 2103](logging.md#warnings-from-the-writers-and-the-reader) names the exception's type and, for a database exception, its error code and `SqlState`, and never its message. For the message, run the factory and open the connection yourself. The writer never creates the database file's directory or the schema, so a missing table is a save failure, not a `StorageUnavailable`. A wrong SQLite file name in a directory that exists is such a case: SQLite, with the default `Mode`, creates an empty database there. The resolution read fails on the missing table too, so the receipt is UNKNOWN / `None`: create the schema with your migrations first.

### Why UNKNOWN from the EF Core writer?

A save or, with the strict PostgreSQL check, its `COMMIT` failed (a timeout waiting for a SQLite lock, a lost connection, a cancellation after the save began, a missing table), or returned and reported no row written (a `SaveChangesInterceptor` of yours that suppresses it, or a `SaveChangesAsync` override that does not call the base; from version 0.2.0, and [warning 2100](logging.md#warnings-from-the-writers-and-the-reader) then names no exception type), and the one read that follows found no row or failed too. UNKNOWN on every write usually means the table is not where the model looks: the migration or script did not run, or on PostgreSQL the [model and the migration name different schemas](migrations.md#a-postgresql-schema-other-than-the-default). Write the same event again: while the cause persists the retry can be UNKNOWN again, and only a COMMITTED receipt opens a gate. On SQLite the usual cause is another connection's lock held for longer than `CommandTimeout`: a long write transaction, or in a rollback-journal database also a long read. Find it, or raise `CommandTimeout`. (An exclusive lock in a rollback-journal database stops the durability check first: FAILED / `StorageUnavailable`, see above.) In 0.1.0, a query filter on `Web3AuditRecord` that hides the stored row also makes every retry of it, and every conflicting event, UNKNOWN; from version 0.2.0 the resolution read ignores filters ([in 0.2.0](compatibility-and-versioning.md#in-020)).

### Why does `WriteAsync` block my thread on SQLite?

The SQLite provider runs async calls synchronously, so a write that waits for a lock holds the calling thread for up to `CommandTimeout` for each durability PRAGMA and for the save, and again for `ResolutionTimeout` after a failed save. One cause of a longer wait is code of yours that adds rows to the audit save: the connection string's `Default Timeout` (30 seconds unless set) then bounds the wait to begin and to commit, so set it ([known limits](ef-writer.md#known-limits)). A cancellation token cannot interrupt the wait. Keep `CommandTimeout` short, keep `MaxConcurrentWrites` at 1, or move to a provider with real asynchronous I/O (on [PostgreSQL 18](ef-writer.md#postgresql) a write waiting in the server does not hold the calling thread).

### Why FAILED / `Conflict` for two events that differ only by case?

The database column compares case-insensitively, so the two keys collided and the stored record differs. The writer fails closed. Use a case-sensitive, ordinal collation for `scope` and `event_id` ([the schema](ef-writer.md#the-schema)).

### Why does JSONL-only code pull in EF Core?

One package, one assembly: the EF code is in the same package, so the EF Core packages are runtime dependencies for everyone. See [Dependencies and Native AOT](ef-writer.md#dependencies-and-native-aot).

## Reading the table

### Why does reading a page throw `InvalidOperationException`?

The message says that the audit read was refused, and with which status. A refused read returns a page with that [status](reads.md#outcomes-and-errors) and no results, and from version 0.2.0 `Count`, the indexer, `Events`, `HasMore` and `NextCursor` throw on it, where 0.1.0 answered as for an empty result. Read `Status` first and decide there what a failed read means for your code; never take it for "nothing is stored". If the exception comes from a serialiser or a logger, give it the status and what you took from the page instead of the page. The read call itself also throws `InvalidOperationException` for a [misconfiguration](#why-does-the-read-call-itself-throw-invalidoperationexception), with another message.

### Why does the read call itself throw `InvalidOperationException`?

It is a misconfiguration, and the message says which: an ambient `TransactionScope`, a context that already has a transaction, a provider other than SQLite or PostgreSQL, a model without `Web3AuditRecord`, or one that gives it a query filter or a value converter; an `InvalidOperationException` from your `OnConfiguring` or `OnModelCreating` arrives the same way. From version 0.2.0 the reader also refuses a conversion declared by the provider type alone, such as `HasConversion<byte[]>()`, or added by EF Core for a column type, so a model that 0.1.0 reads can now throw: give the reader a context that maps the table with no conversion on the columns it reads. Also from version 0.2.0, an exception from `OnConfiguring` or `OnModelCreating` other than `InvalidOperationException` or `MissingMemberException` no longer escapes the call: the page's status is `StorageUnavailable`, `Timeout` or `Cancelled`. See [Outcomes and errors](reads.md#outcomes-and-errors).

### Why `IntegrityViolation`?

The database returned a row that does not match the request byte for byte. The usual cause is a column of the table with a case-insensitive or non-deterministic collation, which equates two scopes or two IDs. Nothing of the page is returned. Give `scope`, `event_id` and `operation_id` a collation that compares ordinally ([isolation](reads.md#scope-isolation)). From version 0.2.0 the reader's `IntegrityViolations` property says how many reads have met such a row.

### Why `CorruptRecord` for a row the writer stored?

A validated read requires the record and every column to be exactly what the package writes; a row changed by hand, or a column converted or truncated by the database, fails. A process in .NET invariant globalization mode cannot validate a record with non-ASCII identifiers, and a page of rows that would have to end on a non-ASCII event ID is `CorruptRecord` too: [read with the writer's globalisation mode](reads.md#paging). A record from a later release with a new enum value and the same schema version also reads as corrupt. So does a row that 0.1.0 stored with a Hangul filler in an identifier, although it is not damaged ([identifiers stored by 0.1.0](event-reference.md#identifiers-stored-by-010)).

### Why does the reader throw, or the writer fail, in a trimmed or Native AOT application?

EF Core needs a compiled model there. Without one every read throws (`InvalidOperationException` under Native AOT, `MissingMethodException` in a trimmed application), and either kind of compiled model is enough for reads. The writer needs more under Native AOT: with a model generated for Native AOT its resolution read fails, because it needs EF Core's precompiled queries, so a retry is UNKNOWN; with a default compiled model a write is FAILED / `StorageUnavailable` before the save, and `StageWeb3Audit` followed by your own `SaveChanges` throws `InvalidOperationException` ([compatibility](compatibility-and-versioning.md#trimming-and-native-aot)). The reader [refuses a converted column](reads.md#outcomes-and-errors) with either kind of model, except for a conversion that EF Core adds for a column type, which a default compiled model does not store. Under Native AOT the reader then accepts the model. Trimmed, building the mapping can fail (seen on PostgreSQL with `bigint` for the item ordinal) and every read is `StorageUnavailable`. In both cases keep your own column types off `Web3AuditRecord`, or write the model with `--nativeaot` so that the reader can look.

## Why is `a == b` false for two equal events?

`==` on events is reference equality. Use `a.Equals(b)`. See [Event reference](event-reference.md#equality-and-immutability).

## Why can I not pass my `List<string>`?

The code lists are `ReadOnlySpan<string>`. Use `list.ToArray()` or `CollectionsMarshal.AsSpan(list)`.
