# Logging

What the package puts into your log, in two independent parts: the [log mirror](#what-the-mirror-is-for), a writer that copies audit events, and the [warnings](#warnings-from-the-writers-and-the-reader) of the JSONL writer, the EF Core writer and the reader. Neither is evidence. Terms are in the [glossary](glossary-and-context.md).

## What the mirror is for

`LogMirrorAuditWriter` is an `IAuditWriter` that hands each event to `Microsoft.Extensions.Logging` as one structured entry. It is a copy for diagnostics, **beside** the writer that holds the evidence and never in its place. It never returns COMMITTED, so its receipt never opens a gate that requires durable evidence.

- **ACCEPTED means only that the logger call returned.** The event was handed to the logging pipeline, which may filter, sample, buffer or drop it without the writer seeing that. It is not proof that anything is stored. So the writer reports `AuditWriterDurability.Volatile` ([the levels](durable-evidence.md#choosing-and-checking-the-authoritative-writer)).
- **It keeps no key set.** The same event again, or different content under the same key, is logged again and answered ACCEPTED / `Retained`: never `DuplicateRetry` and never `Conflict`.
- **It runs on the caller's thread.** A write returns a completed value task after the logger call. A provider that blocks, blocks the caller. The writer has no queue, timer or thread, and opens no log scope.

## Setting it up

Give the writer your `ILoggerFactory`. It creates its one logger under the category `EccentricWare.Web3.Auditing.Mirror` (the constant `LogMirrorAuditWriter.CategoryName`), so you can give the mirrored events their own sink, access control and retention. It takes a factory and not a logger for that reason: the category is always that one. The package registers nothing with a container: construct the writer and register it yourself.

<!-- sample: log-mirror -->
```csharp
using EccentricWare.Web3.Auditing;
using Microsoft.Extensions.Logging;

public static async Task<bool> RecordAndMirrorAsync(
    IAuditWriter authoritative, string authoritativeWriterId, LogMirrorAuditWriter mirror, Web3AuditEvent decision, CancellationToken cancellationToken)
{
    AuditReceipt receipt = await authoritative.WriteAsync(decision, cancellationToken);

    // A copy for the log. Its receipt is never COMMITTED, and the gate below does not look at it. It is not cancelled with the
    // request, so a decision that was recorded is also mirrored.
    _ = await mirror.WriteAsync(decision, CancellationToken.None);

    return receipt.IsCommittedFor(authoritativeWriterId, decision);
}

public static LogMirrorAuditWriter CreateMirror(ILoggerFactory loggerFactory) => new(new LogMirrorAuditWriterOptions
{
    LoggerFactory = loggerFactory,
    // Outcome is the default and copies no scope or identifier. Keys adds them, and Full adds the whole event.
    Content = LogMirrorContent.Keys,
});
```

| Setting | Type | Default | Rule |
| --- | --- | --- | --- |
| `LoggerFactory` | `ILoggerFactory` | required | Not null. The writer creates one logger from it and does not dispose it. |
| `Content` | `LogMirrorContent` | `Outcome` | `Outcome`, `Keys` or `Full` ([below](#content-levels-and-event-ids)). Fixed for the writer's life. |
| `WriterId` | `string?` | `null` | Validated like an event identifier. `null` generates `log:` plus a new GUID. Never give it the authoritative writer's identity: two writers with one identity bind each other's receipts. |

## Receipts

The first row that applies decides. Every receipt is bound to the writer and the exact event.

| Status | Reason | Emitted by this write? | When |
| --- | --- | --- | --- |
| FAILED | `Cancelled` | No | The token was already cancelled. The logger is not asked. |
| FAILED | `StorageUnavailable` | No | `Information` is not enabled for the category, so nothing was handed over. |
| UNKNOWN | `None` | Maybe | The logger or a provider threw. It may have emitted before it did. The exception does not reach the caller. |
| ACCEPTED | `Retained` | Yes | The logger call returned. |

A `null` entry throws `ArgumentNullException` before a task is returned. A token cancelled while the logger runs changes nothing. The writer has no size or admission limit of its own, so it never returns `EventTooLarge` or `Saturated`.

**Watch for a failing sink.** The mirror logs nothing about its own failures, so a sink that throws shows only in the UNKNOWN receipts and in `LogMirrorAuditWriter.LoggingFailures`, the number of writes in which the logger or a provider threw since the writer was created (from version 0.2.0). It does not count an entry that the pipeline filtered, sampled or dropped without throwing, nor a write answered FAILED because `Information` is disabled, so zero does not show that your log output is complete. The count belongs to one writer instance.

**A filter can turn every mirror write into a failure.** Log filters match category prefixes, and `EccentricWare.Web3.Auditing` is a prefix of the mirror's category. A rule that raises the level for `EccentricWare.Web3.Auditing` above `Information` covers the mirror too, unless a rule for `EccentricWare.Web3.Auditing.Mirror` says otherwise.

## Content levels and event IDs

Each level is one entry per event at `Information`, with its own event ID and name. The message templates are constants and every value is a structured argument under the field names below. A level holds the fields of the level above it.

| Event ID | Name | Level | Category | Content | Fields |
| --- | --- | --- | --- | --- | --- |
| 1000 | `AuditMirrorOutcome` | `Information` | `EccentricWare.Web3.Auditing.Mirror` | `Outcome` | `WriterId`, `Kind`, `Disposition`, `ObservedOutcome`, `ActionWithheld`, `EncodedSize` |
| 1001 | `AuditMirrorKeys` | `Information` | `EccentricWare.Web3.Auditing.Mirror` | `Keys` | `WriterId`, `Kind`, `Disposition`, `ObservedOutcome`, `ActionWithheld`, `EncodedSize`, `Scope`, `AuditEventId`, `OperationId`, `ItemOrdinal`, `AttemptId`, `Producer`, `ParentEventId` |
| 1002 | `AuditMirrorFull` | `Information` | `EccentricWare.Web3.Auditing.Mirror` | `Full` | `WriterId`, `Kind`, `Disposition`, `ObservedOutcome`, `ActionWithheld`, `EncodedSize`, `Scope`, `AuditEventId`, `OperationId`, `ItemOrdinal`, `AttemptId`, `Producer`, `ParentEventId`, `FindingCodes`, `GapCodes`, `EvidenceReferences`, `RequestReference`, `ExpectationReference`, `PolicyReference`, `FactsReference`, `EngineReference`, `PackReference`, `ContentFingerprint`, `CanonicalRecord` |

- The event's ID is the field `AuditEventId`, because some sinks already use `EventId` for the log event ID.
- `EncodedSize` is the [canonical encoded size](encoded-size-model.md) in bytes. `ContentFingerprint` is 16 lower-case hexadecimal digits, as in the audit table. `CanonicalRecord` is the [canonical record](encoded-size-model.md) as text, so it also holds what the other fields do not: the comparison, the expectation link and the observation time.
- A list field holds the event's items as a read-only list, and an absent identifier or reference is `null`. As text (`ToString()`) a list field is its items separated by a comma and a space, so a formatter that writes a value that way, as .NET's JSON console formatter does, writes the items. This applies from version 0.2.0: in 0.1.0 a list field is the event's `ImmutableArray<string>`, whose `ToString()` is the type name ([in 0.2.0](compatibility-and-versioning.md#in-020)).
- The mirror's event IDs are in the range 1000 to 1099. An ID or a name is not reused or renamed.

## Privacy

`Outcome`, the default, carries no scope, identifier, code, reference, fingerprint or record. `Keys` and `Full` **copy the tenant identity and identifiers out of the table's or the directory's access control into your log pipeline**, with that pipeline's access control, retention and backups, and identifiers can carry personal data. `Full` copies the whole event. Choose the level for the people and systems that can read the log ([privacy and data handling](privacy-and-data-handling.md#the-log-mirror)). The values were validated when the event was built, which is a typo guard and not a security control.

## Cost

With `Information` disabled for the category, or at `Outcome` or `Keys`, a write allocates its receipt and nothing else in the package; what your providers allocate to format and keep an entry is theirs. `Full` also allocates, on every write, the canonical record as bytes and as text, the fingerprint's text and the three list fields. No latency or throughput is claimed: it is the cost of your logger.

## Warnings from the writers and the reader

The JSONL writer, the EF Core writer and the reader can warn when something needs an operator. Each takes an optional `ILogger` in its options, `Logger`, which is `null` by default: then nothing is logged and nothing is spent. Create the logger under the category `EccentricWare.Web3.Auditing`, so that one filter covers the package's warnings. Read [the note on filters](#receipts) if you also use the mirror: that category is a prefix of the mirror's.

<!-- sample: log-warnings -->
```csharp
using EccentricWare.Web3.Auditing;
using Microsoft.Extensions.Logging;

public static JsonlAuditWriter CreateWriterThatWarns(string directory, ILoggerFactory loggerFactory) => new(new JsonlAuditWriterOptions
{
    DirectoryPath = directory,
    Logger = loggerFactory.CreateLogger("EccentricWare.Web3.Auditing"),
});
```

A warning reports a condition and never one write or read. Every entry is a `Warning`.

| Event ID | Name | Level | Logged by | When | Fields |
| --- | --- | --- | --- | --- | --- |
| 2000 | `JsonlWriterDegraded` | `Warning` | JSONL writer | A write failed during or after the call, a file could not be closed, another program removed, renamed, truncated or replaced the open file, or, when the writer started, the newest file that is not empty ended in an incomplete line or its end could not be read. | `WriterId`, `Cause`, `ExceptionType`, `Suppressed` |
| 2001 | `JsonlRetentionFailed` | `Warning` | JSONL writer | A file could not be deleted, or the files could not be listed: the directory can exceed its quota. | `WriterId`, `ExceptionType`, `Suppressed` |
| 2002 | `JsonlWriterUnavailable` | `Warning` | JSONL writer | It returned FAILED / `StorageUnavailable`: a new file could not be opened, so nothing was written. | `WriterId`, `ExceptionType`, `Suppressed` |
| 2003 | `JsonlQuotaDeleted` | `Warning` | JSONL writer | The quota deleted a file at a rotation ([quota deletion](#quota-deletion)). Not in 0.1.0. | `WriterId`, `Suppressed` |
| 2100 | `EfWriterUnknown` | `Warning` | EF Core writer | It returned UNKNOWN: a save failed, or reported no row written (`ExceptionType` is then null), and the one read could not settle it. | `WriterId`, `ExceptionType`, `ErrorCode`, `SqlState`, `ResolutionExceptionType`, `Suppressed` |
| 2101 | `EfWriterNotVerified` | `Warning` | EF Core writer | It returned ACCEPTED: the row is stored, by this write or, on a duplicate retry, possibly by an earlier one, and durability is not verified, so no gate that needs COMMITTED opens. | `WriterId`, `ProviderName`, `Suppressed` |
| 2102 | `EfWriterSaturated` | `Warning` | EF Core writer | It refused a write at its admission limit. | `WriterId`, `Suppressed` |
| 2103 | `EfWriterUnavailable` | `Warning` | EF Core writer | It returned FAILED / `StorageUnavailable`: something failed before the save began (the factory, the context's `OnConfiguring` or `OnModelCreating` (from version 0.2.0; in 0.1.0 that exception escapes unlogged), the connection, the durability check or, with the strict PostgreSQL check, the start of its transaction), so nothing was stored. A write its caller cancelled is not warned about. | `WriterId`, `ExceptionType`, `ErrorCode`, `SqlState`, `Suppressed` |
| 3000 | `EfReaderRefused` | `Warning` | Reader | A read returned nothing for any status but `Success`, `Cancelled` and `IntegrityViolation`. Each status is limited on its own. `StorageUnavailable` is one of them, so a read that cannot reach the database has no other warning. | `Query`, `Status`, `ExceptionType`, `ErrorCode`, `SqlState`, `Suppressed` |
| 3001 | `EfReaderIntegrity` | `Warning` | Reader | The database returned a row that does not match the request exactly, through a case-insensitive or non-deterministic collation or a changed row ([scope isolation](reads.md#scope-isolation)). One limit covers the three queries. `Query` is not there in 0.1.0. From version 0.2.0 the reader also counts these reads, with or without a logger: [`IntegrityViolations`](reads.md#scope-isolation). | `Query`, `ProviderName`, `Suppressed` |
| 3002 | `EfReaderSlowRead` | `Warning` | Reader | A read took more than one second, whatever its status. | `Query`, `ElapsedMilliseconds`, `Status`, `Suppressed` |

- **Rate limit.** Each condition logs at once, then at most once a minute: each event ID on its own, `JsonlWriterDegraded` for each `Cause` and `EfReaderRefused` for each `Status`. `Suppressed` is the number of occurrences since the last entry that have none of their own. There is no timer, so what was counted after the last entry is only logged when the condition happens again. While the level is disabled nothing is counted. If the logger throws from `Log`, that entry is lost, with the occurrences its `Suppressed` count would have reported. The limit belongs to one writer or reader instance.
- **`Cause`** is `IncompleteTail`, `TailUnreadable`, `WriteFailed` or `CloseFailed`. **`Query`** is `Point`, `Operation` or `Time`.
- **What a field can hold.** The writer's ID, names of enum values and of queries, numbers, the provider's name, the type name of an exception and, for a database exception, its `DbException.ErrorCode` and five-character `SqlState`. `ExceptionType` is the database exception inside whatever wrapped it, or else the type that was thrown (EF Core's `DbUpdateException` is looked through). On SQLite the provider sets no `SqlState`, and its `ErrorCode` is a general value and not SQLite's result code.
- **What never appears.** No scope, identifier, cursor or any other member of an event, receipt or row; no path, host, connection string or SQL text; and no exception object, message or data. A database error's text can quote stored values (PostgreSQL puts the key values of a unique violation in its detail), so none of it is passed on. This covers the package's own entries only: EF Core, the provider and your own code log what they are configured to log ([sensitive data logging](ef-writer.md#sensitive-data-logging)).
- **A logger changes no receipt and no read outcome.** Whatever it throws is swallowed. It runs on the caller's thread, so a slow one slows that call. A read is logged only if `Warning` is enabled when it starts, and a failed save's exception, or what stopped a write before its save, is kept only if it is enabled when that happens.
- **What a stuck sink can hold.** The writers and the reader call `Log` after they have given back their locks, admission places and connections, so a sink that never returns holds up no other write or read. It does hold the call that reached it: that caller gets no receipt or page until `Log` returns, with whatever the caller holds meanwhile (its own request, a page of rows with its pooled buffer), and no cancellation token or timeout of the package interrupts it. Each condition can catch one more caller every minute, so a sink that stays stuck keeps collecting threads. `IsEnabled` is also asked while the EF Core writer holds its place and, if it has one, its connection (when a save, or something before it, fails), and the log mirror calls your logger on every write.
- **Not warned about.** A file the JSONL writer deletes because it expired by age, `Conflict` and `EventTooLarge` from a writer, `Saturated` from the JSONL writer, and anything from the memory writer, the log mirror and the migration helper, which report through receipts, counters and exceptions. Alert on those from your own code.

### Quota deletion

**A quota deletion destroys evidence before its age.** When the closed files and the new one no longer fit in `MaxTotalBytes`, the JSONL writer deletes the oldest files, although they are younger than `MaxFileAge` and may never have been read or copied ([rotation, quota and expiry](jsonl-writer.md#rotation-quota-and-expiry)). No receipt changes and the writer is not degraded. `JsonlQuotaDeleted` (2003) says that it happens, with `Suppressed` counting the deleted files that have no entry of their own; `QuotaDeletedFiles` and `QuotaDeletedBytes` count them all. The warning is there from version 0.2.0; 0.1.0 logs nothing for a quota deletion, so there only the counters show it ([in 0.2.0](compatibility-and-versioning.md#in-020)).

A directory that has filled its quota deletes at its rotations from then on. If you mean the quota to be the retention policy, expect the warning at most once a minute for as long as that goes on, and filter it by its event ID; otherwise enlarge the quota or copy files out sooner ([sizing](jsonl-writer.md#sizing)). A file that expires by age is the policy you set and is not warned about.

### What warnings cost

Without a logger, or with `Warning` disabled, the warnings add no allocation to a write or read. With `Warning` enabled:

- a write whose save succeeds allocates no more;
- a write whose save fails, a duplicate retry and a conflict among them, also keeps the exception for the log (one small object, 32 bytes on SQLite in one measurement);
- a write refused as `StorageUnavailable` allocates no more, apart from the one that writes an entry (tested with a factory that fails and a file that cannot be opened);
- each read is also timed and keeps what it threw, in one small object: 64 bytes a read ([figures](performance.md#reads-with-a-logger)). With 0.1.0 it was about 360 bytes a read on PostgreSQL and 96 on SQLite ([raw output](performance-data/diagnostics-allocations.txt)).
