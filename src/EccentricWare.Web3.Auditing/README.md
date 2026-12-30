# EccentricWare.Web3.Auditing

An immutable, validated audit event, a receipt bound to the exact event, an `IAuditWriter`, a JSONL file writer (the default), an EF Core writer, a bounded in-memory writer and a log mirror, for recording EVM verification and decision evidence. "Default" means the recommended starting point: the package registers no writer and selects none for you. Targets `net10.0`. Three runtime package dependencies, `Microsoft.EntityFrameworkCore`, `Microsoft.EntityFrameworkCore.Relational` and `Microsoft.Extensions.Logging.Abstractions` (minimum 10.0.15, no upper bound): **a host that uses only the JSONL and memory writers receives them too**, because there is one package, the EF code included. See the [EF Core writer page](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/v0.2.0/docs/ef-writer.md#dependencies-and-native-aot).

**Upgrading from 0.1.0** needs no migration, but some calls behave differently: for example, a SQLite database in `delete` journal mode, its default, now needs `synchronous=EXTRA` for COMMITTED. Read [what a host must do](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/v0.2.0/CHANGELOG.md#what-a-host-must-do) before you upgrade.

## Usage

The JSONL writer is the one to start with. It writes each event to a file in a directory it owns and answers ACCEPTED, never COMMITTED.

<!-- sample: quick-start -->
```csharp
using EccentricWare.Web3.Auditing;

namespace MyHost;

public static class AuditExamples
{
    public static async Task<AuditReceipt> RecordADeniedRequestAsync(string directory)
    {
        // One writer owns the directory for as long as it lives. A host creates it once, shares it and disposes it when it stops:
        // a second writer on the same directory fails with an IOException. This method creates and disposes one only to stay short.
        using JsonlAuditWriter writer = new(new JsonlAuditWriterOptions { DirectoryPath = directory });

        // Build the event once and keep it. To retry, send this same object again: an event rebuilt
        // with a fresh timestamp is different content, and the writer rejects it as a conflict.
        Web3AuditEvent decision = new(
            Web3AuditEventKind.Decision,
            scope: "tenant-a",
            producer: "chaindall.host",
            eventId: "evt-0001",
            operationId: "op-0001",
            itemOrdinal: 0,
            attemptId: "attempt-1",
            observedAt: DateTimeOffset.UtcNow,
            disposition: AuditDisposition.Deny,
            comparison: AuditComparison.Mismatch,
            actionWithheld: true,
            requestReference: "req:0001",
            findingCodes: ["AMOUNT_MISMATCH"]);

        AuditReceipt receipt = await writer.WriteAsync(decision, CancellationToken.None);

        // ACCEPTED with Retained: the line is in the file and handed to the operating system. The JSONL writer never says
        // COMMITTED, so a route that requires durable evidence cannot use it.
        return receipt;
    }
}
```

## The contract

```text
ValueTask<AuditReceipt> IAuditWriter.WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken)
string? IAuditWriter.WriterId                       // default interface member, default null
AuditWriterDurability IAuditWriter.Durability       // default interface member, default Unspecified
```

One event in, one receipt out. Await the returned `ValueTask` exactly once; call `AsTask()` once to keep it or to combine it with other work. Cancellation, conflicts, oversize, a full writer (`Saturated`) and unusable storage (`StorageUnavailable`) come back as receipts, not exceptions. A writer used wrongly throws: the EF Core writer refuses, with `InvalidOperationException`, a write inside a `TransactionScope` and a context that has a transaction or unsaved changes or is enlisted in a `System.Transactions` transaction (see [Errors and outcomes](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/v0.2.0/docs/errors-and-outcomes.md)). `WriterId` and `Durability` say who a writer is and what it can promise, so a host can reject an unsuitable writer when it starts. The four levels and what each allows are defined once, in [Requiring durable evidence](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/v0.2.0/docs/durable-evidence.md#choosing-and-checking-the-authoritative-writer). They are claims, not proof: gate every action on `IsCommittedFor`.

Public types: `Web3AuditEvent`, `Web3AuditEventKind`, `AuditDisposition`, `AuditComparison`, `AuditObservedOutcome`, `AuditExpectationLink`, `AuditReceipt`, `AuditReceiptStatus`, `AuditReceiptReason`, `AuditWriterDurability`, `IAuditWriter`, `JsonlAuditWriter`, `JsonlAuditWriterOptions`, `JsonlAuditWriterStatistics`, `MemoryAuditWriter`, `MemoryAuditWriterOptions`, `MemoryAuditWriterStatistics`, `LogMirrorAuditWriter`, `LogMirrorAuditWriterOptions`, `LogMirrorContent`, and, in the namespace `EccentricWare.Web3.Auditing.EntityFrameworkCore`, `EfAuditWriter<TContext>`, `EfAuditWriterOptions`, `EfAuditReader<TContext>`, `EfAuditReaderOptions`, `AuditRowPage`, `AuditRow`, `AuditEventPage`, `AuditReadStatus`, `Web3AuditRecord`, `Web3AuditModelBuilderExtensions`, `Web3AuditMigrationBuilderExtensions` and `Web3AuditDbContextExtensions`.

## Delivery semantics

- **COMMITTED:** the exact event is committed by an authoritative writer that had checked the settings that make a commit durable or, where it makes no check, took the host's assertion (`AssertDurableCommit`). It is a claim bounded by what the writer can check.
- **ACCEPTED:** stored or handed on, but not verified durable: a volatile or best-effort destination holds it, a durable writer stored it and could not verify durability, or the log mirror handed it to a logging pipeline it cannot see. Not durable evidence.
- **FAILED:** this append stored nothing (see [Concepts](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/v0.2.0/docs/concepts.md#receipts) for what that does not say).
- **UNKNOWN:** ambiguous: the event may or may not be stored (a database save that could not be settled, or a file write that failed during or after the call). Also `default`, so an unset status never reads as success.
- **The JSONL writer (the default) never returns COMMITTED.** It reports `BestEffortPersistent`: it appends one canonical record per line to files in a directory it owns, with rotation, a storage quota and expiry, and returns ACCEPTED once the line is written and flushed to the operating system (not `fsync`ed). It returns UNKNOWN for a failure during or after the write, and FAILED / `Saturated` or `StorageUnavailable` only when nothing was stored. Its files can hold the same event twice, so a reader skips an incomplete last line and collapses duplicates by scope and event ID. Never delete the directory's `.audit.lock` or truncate its files. See the [JSONL writer page](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/v0.2.0/docs/jsonl-writer.md).
- **The EF Core writer is the one writer that can return COMMITTED, and only when durability is established.** Only a writer that reports `Durable` returns COMMITTED. `EfAuditWriter<TContext>` stores one row per event in `web3_audit_events` through a host-supplied `IDbContextFactory<TContext>`, on its own clean context outside any business transaction. Where it checks, it returns COMMITTED only when it has checked, on every write, the settings that make a successful save durable: for SQLite, `PRAGMA synchronous` is FULL or EXTRA on its own connection (with a `delete` journal, SQLite's default mode, only EXTRA), the journal mode is `delete`, `truncate`, `persist` or `wal`, the database is a file, and the audit table is in that main database (not an attached one, and not shadowed by a `TEMP` table); for PostgreSQL with `StrictDurabilityCheck` (off by default), `synchronous_commit` is not `off` and `fsync` and `full_page_writes` are on, read in the transaction that saves, which says nothing about a replica. For another provider, and PostgreSQL without that option, it checks nothing: COMMITTED there rests on the host's assertion alone, and is returned only when the host sets `AssertDurableCommit`. It cannot check the file system or the disk's write cache. Otherwise it returns ACCEPTED. An uncertain save, or one that reports no row written, is resolved by one bounded read: the same stored record is a duplicate retry, a different one a conflict, an absent row UNKNOWN. `modelBuilder.AddWeb3Auditing()` maps the table and `db.StageWeb3Audit(entry)` stages a row in the host's own transaction (no receipt). **SQLite and PostgreSQL 18 are tested.** `AssertDurableCommit` is ignored where the writer checks: SQLite, and PostgreSQL with `StrictDurabilityCheck`. A host's interceptor that suppresses the save and reports rows written, or deletes the row after it, leaves a successful receipt and no row, and one that rewrites the row stores something other than the event; the [known limits](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/v0.2.0/docs/ef-writer.md#known-limits) list the others. The host owns the context and the migrations; `migrationBuilder.CreateWeb3AuditTable()` or a SQL script creates the table on SQLite or PostgreSQL ([Migrations](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/v0.2.0/docs/migrations.md)). See the [EF Core writer page](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/v0.2.0/docs/ef-writer.md).
- **The memory writer never returns COMMITTED either.** It reports `Volatile`, returns ACCEPTED when it retains an event or recognises an identical retry, and FAILED otherwise. A route that needs durable evidence cannot use it and must withhold the action.
- **Receipts bind to the exact event.** Gate on `receipt.IsCommittedFor(writerId, entry)`, not on the status alone. A receipt can be created by any code in the process, so take receipts only from the writer instance you hold and configured as authoritative. [Concepts](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/v0.2.0/docs/concepts.md) explains the trust model.
- **The audit key is scope plus a host-minted event ID.** A client JSON-RPC ID is never the key and is not a field.
- **A retry must be the same event.** Keep the event object. A rebuilt event with a new `ObservedAt` is different content and conflicts. See [Memory writer](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/v0.2.0/docs/memory-writer.md#retrying-safely).

## Reading the table

`EfAuditReader<TContext>` reads the EF table on SQLite and PostgreSQL, for one scope at a time: an event by ID, an operation's events by item, or a scope's events by time, in cursor pages. A read returns rows without the canonical record (a disposable `AuditRowPage`) or validated events, and a status in place of exceptions for failures at run time. **Check the status first:** a refused read is not an empty result, and reading its contents throws. **The host decides the scope**: derive it from the authenticated principal. A read is not a receipt. See [Reading the audit table](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/v0.2.0/docs/reads.md).

## Limits

The table is checked against the constants in code. The writer defaults are trial starting limits, not measured requirements, and smaller values are allowed.

| Limit | Value | Constant |
| --- | ---: | --- |
| JSONL writer default: per-event limit, canonical encoded bytes (4 KiB) | 4,096 | `JsonlAuditWriterOptions.DefaultMaxEventBytes` |
| JSONL writer default: file size, bytes including newlines (16 MiB) | 16,777,216 | `JsonlAuditWriterOptions.DefaultMaxFileBytes` |
| JSONL writer default: storage quota for the directory (256 MiB) | 268,435,456 | `JsonlAuditWriterOptions.DefaultMaxTotalBytes` |
| JSONL writer default: age in days after which a closed file expires at a rotation | 30 | `JsonlAuditWriterOptions.DefaultMaxFileAgeDays` |
| Memory writer default: events retained | 256 | `MemoryAuditWriterOptions.DefaultMaxEvents` |
| Memory writer default: per-event limit, canonical encoded bytes (4 KiB) | 4,096 | `MemoryAuditWriterOptions.DefaultMaxEventBytes` |
| Memory writer default: total retained, canonical encoded bytes (1 MiB) | 1,048,576 | `MemoryAuditWriterOptions.DefaultMaxTotalBytes` |
| Smallest accepted per-event limit (the smallest valid event) | 128 | `MemoryAuditWriterOptions.MinimumEventBytes` |
| Identifier or reference, in UTF-8 bytes | 64 | `Web3AuditEvent.MaxIdentifierUtf8Bytes` |
| Finding or gap code, in ASCII characters | 48 | `Web3AuditEvent.MaxCodeLength` |
| Finding codes, and gap codes, per event | 16 | `Web3AuditEvent.MaxCodesPerList` |
| Evidence references per event | 8 | `Web3AuditEvent.MaxEvidenceReferences` |
| Schema version | 1 | `Web3AuditEvent.CurrentSchemaVersion` |
| Canonical size of the largest valid event, in bytes | 3,332 | `largest valid event` |

- Every valid event fits the default per-event limit.
- Impossible settings (non-positive values, a per-event limit above the total, a per-event limit below 128 bytes) are rejected.
- When a new event would break the count or byte limit the memory writer evicts the oldest events first and counts them. An oversized event is rejected without evicting anything. **Eviction ends local deduplication.** The JSONL writer instead rotates files and deletes old ones by age and by quota, counted.
- Details: the [event reference](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/v0.2.0/docs/event-reference.md#limits), the [JSONL writer page](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/v0.2.0/docs/jsonl-writer.md#options-and-limits), the [EF Core writer page](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/v0.2.0/docs/ef-writer.md#options-and-limits) and the [memory writer page](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/v0.2.0/docs/memory-writer.md#options-and-limits).

## Encoded size and fingerprint

- The writer enforces its byte limits on the **canonical encoded size**: the UTF-8 length of one compact JSON record with a fixed member order and absent optional members omitted. `GetCanonicalEncodedSize()` computes it once and caches it.
- `ContentFingerprint` is the FNV-1a 64-bit hash of those bytes. Receipts carry it. It guards against mix-ups and is not tamper evidence.
- **Encoded size is not managed memory.** The writer retains the event object, not bytes.
- Details and worked examples: [encoded-size model](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/v0.2.0/docs/encoded-size-model.md).

## Privacy exclusions

- An event holds identifiers, enums, short codes and one timestamp, and nothing else: no payload bag, free text, secret, signature, raw request, exception text or borrowed memory.
- Strings pass an allowlist (Unicode letters and decimal digits in Normalization Form C, plus `_ - . :`, without the four Hangul filler letters, which look blank) and a backstop for long hexadecimal runs and credential-like markers. The backstop is a typo guard, not a security control.
- Do not put personal data in identifiers.
- Details and what the checks cannot catch: [privacy and data handling](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/v0.2.0/docs/privacy-and-data-handling.md).

## The log mirror

`LogMirrorAuditWriter` copies each event to `ILogger`, beside the writer that holds the evidence. It never returns COMMITTED, and its ACCEPTED means only that the logger call returned, not that anything is stored. Its default content level copies no scope or identifier. Apart from it, the JSONL writer, the EF Core writer and the reader warn about their own trouble when you give them an `ILogger`. See [Logging](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/v0.2.0/docs/logging.md).

## Deferred

Integrity checkpoints and signing, the Security engine and its projection, RPC adapters, host integration, EF Core statistics (the reader only counts integrity violations, in `IntegrityViolations`), a durability check for providers other than SQLite and PostgreSQL, a package-owned `DbContext` or applied migration, and a read API for the JSONL files are not in this package. See [deferred features](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/v0.2.0/docs/deferred-and-compatibility.md).

## More documentation

The [documentation index](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/v0.2.0/docs/README.md) covers getting started, concepts, the event reference, the encoded-size model, the JSONL, EF Core and memory writers, migrations, reads, logging, privacy, errors, troubleshooting, durable evidence, implementing a writer, compatibility and measured performance. The [changelog](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/v0.2.0/CHANGELOG.md) says what each version changes and what a host must do, and the [security policy](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/v0.2.0/SECURITY.md) how to report a vulnerability privately.

## Licence

GNU General Public License, version 3 only (GPL-3.0-only). Copyright (C) 2026 EccentricBlock. The licence text is the `LICENSE` file in this package.
