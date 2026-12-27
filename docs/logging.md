# Logging

How to copy audit events into your log with `LogMirrorAuditWriter`: what it claims, what each content level puts into the log, the event IDs, and what a log pipeline changes about the data. Terms are in the [glossary](glossary-and-context.md).

## What the mirror is for

`LogMirrorAuditWriter` is an `IAuditWriter` that hands each event to `Microsoft.Extensions.Logging` as one structured entry. It is a copy for diagnostics, **beside** the writer that holds the evidence and never in its place. It never returns COMMITTED, so its receipt never opens a gate that requires durable evidence.

- **ACCEPTED means only that the logger call returned.** The event was handed to the logging pipeline, which may filter, sample, buffer or drop it without the writer seeing that. It is not proof that anything is stored. So the writer reports `AuditWriterDurability.Volatile` ([the levels](durable-evidence.md#choosing-and-checking-the-authoritative-writer)).
- **It keeps no key set.** The same event again, or different content under the same key, is logged again and answered ACCEPTED / `Retained`: never `DuplicateRetry` and never `Conflict`.
- **It runs on the caller's thread.** A write returns a completed value task after the logger call. A provider that blocks, blocks the caller. The writer has no queue, timer or thread, and opens no log scope.

## Setting it up

Give the writer your `ILoggerFactory`. It creates its one logger under the category `EccentricWare.Web3.Auditing.Mirror` (the constant `LogMirrorAuditWriter.CategoryName`), so you can give the mirrored events their own sink, access control and retention. It takes a factory and not a logger for that reason: the category is always that one. The package registers nothing with a container: construct the writer and register it yourself.

<!-- sample: log-mirror -->
```csharp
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
- A list field holds the event's list, and an absent identifier or reference is `null`.
- The mirror's event IDs are in the range 1000 to 1099. An ID or a name is not reused or renamed.

## Privacy

`Outcome`, the default, carries no scope, identifier, code, reference, fingerprint or record. `Keys` and `Full` **copy the tenant identity and identifiers out of the table's or the directory's access control into your log pipeline**, with that pipeline's access control, retention and backups, and identifiers can carry personal data. `Full` copies the whole event. Choose the level for the people and systems that can read the log ([privacy and data handling](privacy-and-data-handling.md#the-log-mirror)). The values were validated when the event was built, which is a typo guard and not a security control.

## Cost

With `Information` disabled for the category, or at `Outcome` or `Keys`, a write allocates its receipt and nothing else in the package; what your providers allocate to format and keep an entry is theirs. `Full` also builds the record text and the fingerprint text on every write. No latency or throughput is claimed: it is the cost of your logger.
