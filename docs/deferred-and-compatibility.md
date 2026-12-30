# Deferred features

## In this package

- `Web3AuditEvent`: an immutable, validated record for verification, decision and linked outcome events.
- `AuditReceipt`, `AuditReceiptStatus`, `AuditReceiptReason`: a compact receipt bound to the writer and the exact event.
- `IAuditWriter`: `ValueTask<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken)`, plus the default members `WriterId` and `Durability` (`AuditWriterDurability`) that describe a writer.
- `JsonlAuditWriter`, its options and its statistics: the default writer, a file writer that appends one canonical record per line, with rotation, a storage quota and expiry ([JSONL writer](jsonl-writer.md)). It reports `BestEffortPersistent` and never returns COMMITTED.
- `EfAuditWriter<TContext>`, its options, `Web3AuditRecord`, `AddWeb3Auditing` and `StageWeb3Audit`: the EF Core writer, in the namespace `EccentricWare.Web3.Auditing.EntityFrameworkCore` of this same package ([EF Core writer](ef-writer.md)). It reports `Durable` and can return COMMITTED, only when its durability checks pass or, where it makes none, on the host's assertion (`AssertDurableCommit`). SQLite and [PostgreSQL 18](ef-writer.md#postgresql) are tested.
- `CreateWeb3AuditTable` and `DropWeb3AuditTable` for a host's own migrations, and SQL scripts in the repository, for SQLite and PostgreSQL ([Migrations](migrations.md)).
- `EfAuditReader<TContext>`: reads of the audit table on SQLite and PostgreSQL, by event ID, operation or time, as rows or validated events ([Reading the audit table](reads.md)).
- `MemoryAuditWriter`, its options and its statistics: one bounded in-memory writer.
- `LogMirrorAuditWriter`, its options and `LogMirrorContent`: a copy of each event to `ILogger`, never evidence ([Logging](logging.md)).
- The canonical encoded-size model and the content fingerprint.
- Optional `ILogger` warnings from the JSONL writer, the EF Core writer and the reader ([Logging](logging.md#warnings-from-the-writers-and-the-reader)).

## Deferred

These are deliberately not in this package. Each row says whether it is planned later work (the notes link the roadmap item), out of scope for this package, or not planned.

| Deferred | Why it is not here | Notes |
| --- | --- | --- |
| EF Core writer statistics | The writer counts nothing for a host yet. It can [log warnings](logging.md#warnings-from-the-writers-and-the-reader). | [Roadmap R-18](agents/roadmap.md#other-items). |
| Providers other than SQLite and PostgreSQL, and a claim that a standby holds a PostgreSQL row | The writer checks durability on SQLite and, with `StrictDurabilityCheck`, [PostgreSQL 18](ef-writer.md#postgresql) only, and on PostgreSQL only for the server it writes to. No other provider, SQL Server among them, is tested; another provider is ACCEPTED unless the host asserts durable commit. | [Roadmap R-15](agents/roadmap.md#other-items). |
| Retention and purge of the audit table | Deleting evidence is a policy decision of the host, and a table partitioned by time would break the writer's duplicate and conflict detection ([growth and retention](migrations.md#growth-and-retention)). | Not planned. |
| Other queries over the table: by parent, in descending order, by any other column, or a total count | No requirement; a by-parent query needs an index of its own, and a total count costs a scan. | A host can query the table itself, and scopes every such query. |
| Following new rows of the table (tailing) | `observed_at_ms` is the host's statement and can be older than the insert, so a walk cannot promise to see new rows ([paging](reads.md#paging)). | Not planned. |
| Statistics for the reader | Nothing counts reads by outcome for a host yet; from version 0.2.0 the reader counts [integrity violations](reads.md#scope-isolation) only. The reader can [log warnings](logging.md#warnings-from-the-writers-and-the-reader). | With the writer's, [roadmap R-18](agents/roadmap.md#other-items). |
| A read, tail or archive API over the JSONL files | The host reads its own files; the data file is opened so that readers may read it on Unix. | [Roadmap R-24](agents/roadmap.md#other-items). |
| A `DbContext`, a migrations history and applying a migration | The host owns its context and its history. The package never calls `EnsureCreated` or `Migrate`. | Use the helper or a script ([Migrations](migrations.md)); for another provider, the migration your tooling generates from the model. |
| The EF code in its own package | One package, one assembly was decided. A host that uses only JSONL still receives EF Core. | [Roadmap R-16](agents/roadmap.md#other-items). |
| A logger as the audit trail | Logging filters and rate limits cannot account for every decision, so the [log mirror](logging.md) is a copy that never returns COMMITTED. | Not planned. |
| Integrity checkpoints and signing | Need independent retention. Events carry no sequence number or chain, so no check for missing events exists. | The base design gives no tamper-evidence guarantee. |
| The Security engine and its projection | A separate package, `EccentricWare.Web3.Security`. | It will call this package through an explicit, optional projection. |
| An adapter for the RPC event sink | Lives in the host. | Keeps the RPC package unchanged. |
| Host integration and live traffic | The first runs use synthetic, no-key fixtures. | Nothing here dispatches a transaction. |
| An omission flag for oversized optional detail | The event rejects instead of omitting. | An additive schema change, if wanted. See [Event reference](event-reference.md#the-event-never-omits-it-rejects). |

If you need one of these, build it outside the package against the public contract ([Implementing a writer](implementing-a-writer.md)) and do not widen the event with arbitrary data. For versions, dependencies and compatibility see [Compatibility and versioning](compatibility-and-versioning.md).
