# EccentricWare.Web3.Auditing

An immutable, validated audit event, a receipt bound to the exact event, an `IAuditWriter`, a JSONL file writer and a bounded in-memory writer, for recording EVM verification and decision evidence. No runtime package dependencies. Targets `net10.0`.

## Usage

<!-- sample: quick-start -->
```csharp
using EccentricWare.Web3.Auditing;

namespace MyHost;

public static class AuditExamples
{
    public static async Task<AuditReceipt> RecordADeniedRequestAsync(MemoryAuditWriter writer)
    {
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

        // A memory writer answers ACCEPTED (retained) or FAILED for this append, never COMMITTED.
        return receipt;
    }
}
```

## The contract

```text
Task<AuditReceipt> IAuditWriter.WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken)
string? IAuditWriter.WriterId                       // default interface member, default null
AuditWriterDurability IAuditWriter.Durability       // default interface member, default Unspecified
```

One event in, one receipt out. Cancellation, conflicts, oversize, a full writer (`Saturated`) and unusable storage (`StorageUnavailable`) come back as receipts, not exceptions. `WriterId` and `Durability` say who a writer is and what it can promise (`Unspecified`, `Volatile`, `BestEffortPersistent` or `Durable`), so a host can reject an unsuitable writer when it starts. They are claims, not proof: gate every action on `IsCommittedFor`.

Public types: `Web3AuditEvent`, `Web3AuditEventKind`, `AuditDisposition`, `AuditComparison`, `AuditObservedOutcome`, `AuditExpectationLink`, `AuditReceipt`, `AuditReceiptStatus`, `AuditReceiptReason`, `AuditWriterDurability`, `IAuditWriter`, `JsonlAuditWriter`, `JsonlAuditWriterOptions`, `JsonlAuditWriterStatistics`, `MemoryAuditWriter`, `MemoryAuditWriterOptions`, `MemoryAuditWriterStatistics`.

## Delivery semantics

- **COMMITTED:** the exact event is durably committed by an authoritative writer.
- **ACCEPTED:** a volatile or best-effort destination holds it. Not durable.
- **FAILED:** this append stored nothing (see [Concepts](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/main/docs/concepts.md#receipts) for what that does not say).
- **UNKNOWN:** ambiguous, a timeout or a lost acknowledgement. Also `default`, so an unset status never reads as success.
- **The memory writer never returns COMMITTED.** It reports `Volatile`, returns ACCEPTED when it retains an event or recognises an identical retry, and FAILED otherwise. A route that needs durable evidence cannot use it and must withhold the action. **Only a writer that reports `Durable` returns COMMITTED**, and no writer in this package does yet.
- **The JSONL writer never returns COMMITTED either.** It reports `BestEffortPersistent`: it appends one canonical record per line to files in a directory it owns, with rotation, a storage quota and expiry, and returns ACCEPTED once the line is written and flushed to the operating system (not `fsync`ed). It returns UNKNOWN for a failure during or after the write, and FAILED / `Saturated` or `StorageUnavailable` only when nothing was stored. Its files can hold the same event twice, so a reader skips an incomplete last line and collapses duplicates by scope and event ID. See the [JSONL writer page](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/main/docs/jsonl-writer.md).
- **Receipts bind to the exact event.** Gate on `receipt.IsCommittedFor(writerId, entry)`, not on the status alone. A receipt can be created by any code in the process, so take receipts only from the writer instance you hold and configured as authoritative. [Concepts](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/main/docs/concepts.md) explains the trust model.
- **The audit key is scope plus a host-minted event ID.** A client JSON-RPC ID is never the key and is not a field.
- **A retry must be the same event.** Keep the event object. A rebuilt event with a new `ObservedAt` is different content and conflicts. See [Memory writer](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/main/docs/memory-writer.md#retrying-safely).

## Limits

The table is checked against the constants in code. The writer defaults are trial starting limits, not measured requirements, and smaller values are allowed.

| Limit | Value | Constant |
| --- | ---: | --- |
| Writer default: events retained | 256 | `MemoryAuditWriterOptions.DefaultMaxEvents` |
| Writer default: per-event limit, canonical encoded bytes (4 KiB) | 4,096 | `MemoryAuditWriterOptions.DefaultMaxEventBytes` |
| Writer default: total retained, canonical encoded bytes (1 MiB) | 1,048,576 | `MemoryAuditWriterOptions.DefaultMaxTotalBytes` |
| Smallest accepted per-event limit (the smallest valid event) | 128 | `MemoryAuditWriterOptions.MinimumEventBytes` |
| Identifier or reference, in UTF-8 bytes | 64 | `Web3AuditEvent.MaxIdentifierUtf8Bytes` |
| Finding or gap code, in ASCII characters | 48 | `Web3AuditEvent.MaxCodeLength` |
| Finding codes, and gap codes, per event | 16 | `Web3AuditEvent.MaxCodesPerList` |
| Evidence references per event | 8 | `Web3AuditEvent.MaxEvidenceReferences` |
| Schema version | 1 | `Web3AuditEvent.CurrentSchemaVersion` |
| Canonical size of the largest valid event, in bytes | 3,332 | `largest valid event` |

- Every valid event fits the default per-event limit.
- Impossible settings (non-positive values, a per-event limit above the total, a per-event limit below 128 bytes) are rejected.
- When a new event would break the count or byte limit the writer evicts the oldest events first and counts them. An oversized event is rejected without evicting anything. **Eviction ends local deduplication.**
- Details: the [event reference](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/main/docs/event-reference.md#limits) and the [memory writer page](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/main/docs/memory-writer.md#options-and-limits).

## Encoded size and fingerprint

- The writer enforces its byte limits on the **canonical encoded size**: the UTF-8 length of one compact JSON record with a fixed member order and absent optional members omitted. `GetCanonicalEncodedSize()` computes it once and caches it.
- `ContentFingerprint` is the FNV-1a 64-bit hash of those bytes. Receipts carry it. It guards against mix-ups and is not tamper evidence.
- **Encoded size is not managed memory.** The writer retains the event object, not bytes.
- Details and worked examples: [encoded-size model](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/main/docs/encoded-size-model.md).

## Privacy exclusions

- An event holds identifiers, enums, short codes and one timestamp, and nothing else: no payload bag, free text, secret, signature, raw request, exception text or borrowed memory.
- Strings pass an allowlist (Unicode letters and decimal digits in Normalization Form C, plus `_ - . :`) and a backstop for long hexadecimal runs and credential-like markers. The backstop is a typo guard, not a security control.
- Do not put personal data in identifiers.
- Details and what the checks cannot catch: [privacy and data handling](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/main/docs/privacy-and-data-handling.md).

## Deferred

EF Core integration (a separate companion package), an `ILogger` adapter, integrity checkpoints and signing, the Security engine and its projection, RPC adapters and host integration are not in this package yet. See [deferred features](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/main/docs/deferred-and-compatibility.md).

## More documentation

The [documentation index](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/main/docs/README.md) covers getting started, concepts, the event reference, the encoded-size model, the JSONL and memory writers, privacy, errors, troubleshooting, durable evidence, implementing a writer, compatibility and measured performance.

## Licence

GNU General Public License, version 3 only (GPL-3.0-only). Copyright (C) 2026 EccentricBlock. The licence text is the `LICENSE` file in this package.
