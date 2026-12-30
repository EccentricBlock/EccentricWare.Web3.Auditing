# Changelog

What each version of `EccentricWare.Web3.Auditing` changes, newest first. nuget.org lists the versions that are published. [Compatibility and versioning](docs/compatibility-and-versioning.md) has the policy.

## 0.2.0

The canonical record, the schema version and the audit table are those of 0.1.0, and the public API only gains three read-only properties and one setting, so upgrading is a new package reference, with no migration of data. What else changes is behaviour, most of it in the EF Core writer and reader. [Compatibility and versioning](docs/compatibility-and-versioning.md#in-020) describes each change in full.

### What a host must do

- **On a SQLite database in `delete` journal mode, switch to `wal` or set `synchronous=EXTRA`.** Otherwise a route that requires durable evidence withholds. This reaches a database that existed before the audit table was added and one built with the SQL script; a new file that EF Core creates is already in `wal`. On Windows switch to `wal`. Both remedies work with 0.1.0, so apply one before upgrading ([how](docs/ef-writer.md#getting-committed-on-a-database-in-delete-mode)).
- **On SQLite, keep the audit table in the main database of the audit context's connection.** A write to a table that is only in an attached database is ACCEPTED, whatever that database's settings: open that file as the main database instead.
- **Check a `SaveChanges` interceptor or `SaveChangesAsync` override on the audit context.** A save that reports no row written is now UNKNOWN unless the row is there, so report the rows that were written, and do not suppress the audit save.
- **Return a context with no unsaved changes from your factory.** A write through a context that tracks an added, modified or deleted entity now throws `InvalidOperationException`; 0.1.0 committed those changes with the audit row. A new or pooled context for every call has none unless your setup tracks a change on it.
- **Do not enlist the audit context in a `System.Transactions` transaction.** A write through a context that EF Core reports as enlisted now throws `InvalidOperationException`. Return a context on a connection of its own from the factory.
- **Check that no identifier holds a Hangul filler** (`U+115F`, `U+1160`, `U+3164`, `U+FFA0`): scopes, producers, event, operation and attempt IDs, references and `WriterId`. Such a value now throws `ArgumentException`. Rows already stored with one can no longer be read as validated events, and the EF Core reader can read nothing of a scope whose own name holds one ([identifiers stored by 0.1.0](docs/event-reference.md#identifiers-stored-by-010)).
- **Check a read page's `Status` before anything else of it.** On a refused page `Count`, the indexer, `Events`, `HasMore` and `NextCursor` now throw `InvalidOperationException`, where 0.1.0 answered as for an empty result. No signature changed, so nothing fails to compile: look for code that reads one of them without checking `Status`, walks pages until the cursor is null, or serialises or logs a page object ([outcomes](docs/reads.md#outcomes-and-errors)).
- **Handle a receipt or a status where you caught an exception.** Most failures of your `OnConfiguring` or `OnModelCreating` at a context's first use no longer escape `WriteAsync` or a read.
- **Check the model of the reader's context.** If the reader now throws `InvalidOperationException` for it, give the reader a context that maps `Web3AuditRecord` with no value conversion on the columns it reads ([Reading the audit table](docs/reads.md#outcomes-and-errors)).
- **Check `CommandTimeout` if your context sets `AutoTransactionBehavior.Always`.** A write of the audit row alone that outlasts it is now ended there, where it could succeed later.
- **Check the connection string's timeout if your context sets `AutoTransactionBehavior.Never` and your code adds rows to the audit save.** EF Core now puts that save in a transaction of its own, and `Default Timeout` (SQLite) or `Command Timeout` (Npgsql), not `CommandTimeout`, bounds its `COMMIT`, and on SQLite its `BEGIN`; with the strict PostgreSQL check the writer times the `COMMIT` itself. Without the strict check, 0.1.0 bounded such a save by `CommandTimeout`, but on SQLite, and on PostgreSQL once the rows needed more than one batch, it could store one row without another; now they are stored together or not at all. With the default setting the connection string's bound was already so in 0.1.0 ([known limits](docs/ef-writer.md#known-limits)).
- **Make sure the process can read an existing JSONL lock file.** The JSONL writer now opens `.audit.lock` for reading and writing, and its constructor throws `UnauthorizedAccessException` for one that the process may not read.
- **On Unix, give the JSONL writer a directory that others may not write to.** Its constructor now throws `IOException` for a directory that others may write to, and for one that its group may write to unless you set `AllowGroupWritableDirectory`: run `chmod go-w` on it (a directory made under a umask of `0002` or `0007` has the group bit), or give a subdirectory of a world-writable mount for the writer to create. Where the mount options fix the modes (SMB/CIFS, vfat, NTFS, WSL `/mnt`), change the mount options instead ([permissions](docs/jsonl-writer.md#permissions)).
- **Read JSONL files in sequence order.** The number at the end of the name, not the timestamp before it, now gives the order of writing ([the file format](docs/jsonl-writer.md#the-file-format)).
- **Expect a JSONL retry after a restart to write nothing.** The writer now reads recent keys back from its files, so a retry is `DuplicateRetry` and a different event with the same key is `Conflict`, where 0.1.0 wrote both as new lines ([the window after a restart](docs/jsonl-writer.md#the-window-after-a-restart)).
- **Expect a new warning if you alert on warnings.** With a `Logger` set, the JSONL writer logs `JsonlQuotaDeleted` (2003) when its quota deletes a file, which is routine where the quota is the retention policy ([Logging](docs/logging.md#quota-deletion)).
- **Check log sinks that read a list field of the log mirror.** At the `Full` level the three list fields are no longer `ImmutableArray<string>`.

### Added

- `EfAuditReader<TContext>.IntegrityViolations`: how many reads met, among the rows they would return, one that does not match the request ([scope isolation](docs/reads.md#scope-isolation)).
- `LogMirrorAuditWriter.LoggingFailures`: how many writes the logger or a provider threw in, each answered UNKNOWN ([Logging](docs/logging.md#receipts)).
- `JsonlAuditWriterStatistics.OpenFilesChanged`: how often the JSONL writer found its open file removed or changed by another program ([a file changed under the writer](docs/jsonl-writer.md#a-file-changed-under-the-writer)).
- `JsonlAuditWriterOptions.AllowGroupWritableDirectory`, `false` by default: on Unix, use a directory that its group may write to ([permissions](docs/jsonl-writer.md#permissions)).

### Changed

- Identifiers reject the four Hangul fillers `U+115F`, `U+1160`, `U+3164` and `U+FFA0`, letters that look blank, which 0.1.0 accepts. This applies to events, to `WriterId` and `AuditReceipt`, to the arguments of the EF Core reader and, through its validated reads, to stored rows.
- The JSONL writer orders its files by the sequence in their names, and then by the timestamp, and numbers each new file above the greatest one present, so a system clock that steps backwards no longer makes the quota delete a newer file first. The shape of the names is unchanged. Age expiry still uses the clock.
- `JsonlAuditWriter.GetStatistics` no longer waits for a write in progress: it returns the values left by the last operation that finished.
- On Unix the JSONL writer refuses a directory that others may write to, and one that its group may write to unless `AllowGroupWritableDirectory` is set.
- On Unix the JSONL constructor's message for a permission failure, a read-only file system or a pipe names the full path and what to do. The exception types are as before.
- On Unix the JSONL writer checks before each write, and in `Dispose`, that its open file is still at its name. This adds two looks at file metadata to every write ([measured cost](docs/performance.md#the-jsonl-open-file-check)).
- A refused page of the EF Core reader can no longer be read as an empty result: its members that describe results throw `InvalidOperationException`. `Status` and `Dispose` work, the read call itself still throws for no run-time failure, and a successful page that matched nothing is as before. This breaks code that read a refused page's contents.
- The reader's integrity warning, `EfReaderIntegrity` (3001), has a `Query` field and names the query in its message.
- The EF Core writer no longer returns COMMITTED or ACCEPTED for a save that reports no row written: it reads the row, and returns UNKNOWN unless it is there. This tightens when COMMITTED is returned. The message of its `EfWriterUnknown` warning (2100) now says "The save threw" where it said "The save failed with", and `ExceptionType` is null when the save returned.
- The EF Core writer refuses a context that has changes that are not saved, before anything is added, where 0.1.0 committed them with the audit row.
- The EF Core writer refuses a context that EF Core reports as enlisted in a `System.Transactions` transaction, and sends no INSERT. With 0.1.0 such a write on PostgreSQL could be COMMITTED (with `AssertDurableCommit`) and its row removed by a rollback. This tightens when COMMITTED is returned.
- The EF Core writer sets `Database.AutoTransactionBehavior` to `WhenNeeded` on the context it saves with, so that `CommandTimeout` bounds a write of the audit row alone. This tightens when COMMITTED is returned.
- The read with which the EF Core writer resolves a failed save ignores the model's query filters. A retry that was UNKNOWN can now be COMMITTED, and a conflicting event is now reported as a conflict. This widens when COMMITTED is returned.
- A failure at a context's first use is now FAILED (`StorageUnavailable` or `Cancelled`) from the EF Core writer and a status from the reader. `InvalidOperationException` and `MissingMemberException` still throw.
- The EF Core reader refuses a column conversion that is declared by the provider type alone or added by EF Core for a column type, as it already refused a named converter. Some models that 0.1.0 read correctly are refused too. Under Native AOT, a conversion added for a column type is not refused with a compiled model generated without the Native AOT option.
- The log mirror hands `FindingCodes`, `GapCodes` and `EvidenceReferences` to the logger as a read-only list whose text is its items, where it handed over an `ImmutableArray<string>`, which formatters wrote as a type name.
- The `ArgumentOutOfRangeException` for a negative `itemOrdinal` no longer carries the number.
- On SQLite, the EF Core writer returns COMMITTED for a database in `delete` journal mode, SQLite's default mode, only with `synchronous=EXTRA`. At `FULL` the write and its retry are ACCEPTED, where 0.1.0 returned COMMITTED. `wal`, `truncate` and `persist` are as before. This tightens when COMMITTED is returned.
- On SQLite, the EF Core writer returns COMMITTED only when the audit table is in the main database. A table that is only in an attached database, or that a `TEMP` table or view of the same name shadows, gives ACCEPTED, where 0.1.0 returned COMMITTED on the main database's settings, also for an attached in-memory database. This tightens when COMMITTED is returned.
- The JSONL writer warns with `JsonlQuotaDeleted` (2003) when its quota deletes a file, which destroys evidence before its age; expiry by age is not warned about. A directory whose quota is its retention policy logs it at most once a minute while it deletes ([Logging](docs/logging.md#quota-deletion)).
- The JSONL writer rebuilds its recent-key window from the newest files when it is created, within `RecentKeyWindow` keys, as many files and 4,097 bytes a key, never more than `MaxTotalBytes`, so a retry after a restart is recognised. Construction reads those bytes ([measured cost](docs/performance.md#constructing-the-jsonl-writer)).

### Fixed

- A JSONL write after another program deleted, renamed, truncated or replaced the open file goes to a new file, and the writer reports itself degraded and warns (`JsonlWriterDegraded`, cause `OpenFileChanged`). With 0.1.0 such a write is ACCEPTED into a file that no reader finds, or behind NUL bytes. A truncation that lands between the writer's check and its write is still not detected.
- The JSONL writer expires files that are older than `MaxFileAge` while every write fails with nothing written, as on a full disk. With 0.1.0 such a writer does not free the space its own files take.
- The JSONL writer leaves out an audit file that another program removes while it lists its directory, instead of failing the constructor or a retention pass.
- The JSONL writer leaves one empty file, not one for each failed write, while writes fail and the empty file cannot be deleted: it writes to that file next.
- The JSONL writer checks the tail of the newest file that is not empty, so an empty file or a link that leads nowhere no longer hides an incomplete line before it, and reads a followed link by the length of its target, where 0.1.0 used the length of the link and could report a tail that was not there.
- The JSONL writer no longer reports itself degraded when another program removes the newest file after the writer listed it, and no longer counts a file removed that way as expired or as deleted for the quota.
- The JSONL writer's constructor no longer waits for ever on a named pipe at its lock file, or behind a link under the newest audit name that is not empty: it throws `IOException`, for a pipe the process may read and write, also where only empty files follow the link and 0.1.0 starts. For one it may not, the lock file gives `UnauthorizedAccessException` and that audit name leaves the writer started with `IsDegraded`. It now opens the lock file for reading and writing, so an existing lock file must be readable too, and it reports `IsDegraded` for a newest link to a file that the process may only read.
- The JSONL writer no longer throws `ArgumentOutOfRangeException`, from its constructor or from `WriteAsync`, for an audit file with a time outside the years 1 to 9999. Such a file is not expired by age; the quota still applies to it.
- A read with a logger whose `Warning` level is enabled allocates less. With 0.1.0 it took about 360 B more a read on PostgreSQL than a read without one, which could put a point lookup over its 4 KiB budget; it now takes 64 B more. What is logged is unchanged.
- A read of rows that fails as its data reader or command is disposed now clears the filled page's pooled buffers and gives them back. With 0.1.0 they are left, uncleared, to the garbage collector.

### Documentation and package

- The JSONL reading sample skips and reports a line that it cannot parse, where it threw.
- Limits that hold for 0.1.0 and 0.2.0 alike are now stated: do not [delete the JSONL lock file](docs/jsonl-writer.md#ownership) or [truncate its files](docs/jsonl-writer.md#known-limits); a [rewriting interceptor, a transaction left open in plain SQL, an enlistment on the ADO.NET connection, EF Core proxies and the transaction of a save to which your code adds rows, which `CommandTimeout` does not bound (the strict PostgreSQL check's `COMMIT` excepted)](docs/ef-writer.md#known-limits); [model-wide conventions](docs/migrations.md#what-the-helper-does-not-follow) (the SQL scripts follow none of them, while the migration helper's table takes its column types, though not its names, from the host's model); [`Max Auto Prepare` behind a transaction-mode pooler](docs/ef-writer.md#a-transaction-mode-pooler); the [globalisation mode of a reading process](docs/reads.md#paging); and the [identifier shape the index budgets assume](docs/performance.md#client-cpu-throughput-cold-reads-and-index-cost).
- Statements that did not match the code are corrected, among them which record a resolution read compares with, the meanings of `DuplicateRetry`, ACCEPTED and `StorageUnavailable`, what a changed paging cursor does and what the in-memory EF Core provider does.
- The package README links to the files of this version's tag.
- `CHANGELOG.md` and `SECURITY.md` are new.
- Each pack is checked for public API compatibility with the published 0.1.0 package.
- The release workflow packs in a job that runs no test code, runs the large PostgreSQL tests before publishing, and checks the package's commit, documentation, assembly version and symbols.
- More of the writers', the reader's and the release checks' safeguards are held by tests.

## 0.1.0

The first release, on 28 December 2026.

- `Web3AuditEvent`, an immutable, validated audit event with a canonical encoding and fingerprint, and `AuditReceipt`, bound to the exact event.
- `IAuditWriter`, with four writers: JSONL files (the default), EF Core (the only one that can return COMMITTED; tested on SQLite and PostgreSQL 18), a bounded in-memory writer and a log mirror.
- A reader for the EF Core table, a migration helper and SQL scripts, and optional warnings through `ILogger`.
- Targets `net10.0`, with three runtime dependencies: `Microsoft.EntityFrameworkCore`, `Microsoft.EntityFrameworkCore.Relational` and `Microsoft.Extensions.Logging.Abstractions`.
- Licensed GPL-3.0-only.
