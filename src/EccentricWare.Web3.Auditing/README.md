# EccentricWare.Web3.Auditing

An immutable, validated audit event, a compact receipt, an `IAuditWriter` and one bounded in-memory writer, for recording EVM verification and decision evidence. No runtime package dependencies. Targets `net10.0`.

**Status.** No version has been released. This page describes the source; the first release version is a human decision.

## Usage

```csharp
// sample: quick-start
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
```

## The contract

```text
Task<AuditReceipt> IAuditWriter.WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken)
```

One event in, one receipt out. Cancellation, conflicts and oversize come back as receipts, not exceptions.

### Public types

`Web3AuditEvent`, `Web3AuditEventKind`, `AuditDisposition`, `AuditComparison`, `AuditObservedOutcome`, `AuditExpectationLink`, `AuditReceipt`, `AuditReceiptStatus`, `AuditReceiptReason`, `IAuditWriter`, `MemoryAuditWriter`, `MemoryAuditWriterOptions`, `MemoryAuditWriterStatistics`.

## Delivery semantics

| Status | Meaning |
| --- | --- |
| `Committed` | The exact event is durably committed by an authoritative writer. |
| `Accepted` | A volatile or best-effort destination holds it. Not durable. |
| `Failed` | This append stored nothing. An earlier copy may still be retained (a pre-cancelled retry of a retained event returns `Failed` while the original stays). |
| `Unknown` | Ambiguous (a timeout, a lost acknowledgement). Also `default`, so an unset status never reads as success. |

`MemoryAuditWriter` returns `Accepted` only when it retains an event or recognises an identical retry, and `Failed` otherwise. **It never returns `Committed`** (or `Unknown`). A route that needs durable evidence cannot use it and must withhold the action. Check `receipt.IsBoundTo(writerId, entry)` before relying on a status: a receipt is bound to its writer, scope and event ID, and a receipt from another writer or for another event does not satisfy the check. Anyone can create a receipt, so a receipt proves nothing about its issuer beyond the `WriterId` string: take receipts only from the writer instance you hold and compare `WriterId` with its configured identity. The audit key is the scope plus the host-minted event ID. A client-supplied JSON-RPC ID is never the key and is not a field.

## Limits

| Limit | Value |
| --- | --- |
| Per encoded event (memory writer default) | 4 KiB (minimum accepted: 128 bytes, the smallest valid event) |
| Events retained (default) | 256 |
| Total encoded payload retained (default) | 1 MiB |
| Identifier or reference | 64 UTF-8 bytes (not characters) |
| Finding code or gap code | 48 ASCII characters, 16 per list |
| Evidence references | 8 |

The writer limits are trial values from the verification design, not measured requirements. Smaller values are allowed. Impossible settings (non-positive values, a per-event limit larger than the total or below 128 bytes) are rejected. When a new event would break the count or byte limit the writer evicts the oldest events first and counts them in `MemoryAuditWriterStatistics`. An oversized event is rejected without evicting anything. An identical retry inside the retained window returns `Accepted` with reason `DuplicateRetry` and adds no record. "Identical" means the same event object, or equal in every field including `ObservedAt` to the millisecond, so keep the event and retry with it: an event rebuilt with a fresh timestamp conflicts. Different content for a retained scope and event ID is rejected with reason `Conflict`. **Eviction ends local deduplication**: after an event is evicted a retry, or a conflicting rewrite, is accepted as new.

## Encoded size

The writer enforces its byte limits on the **canonical encoded size**: the UTF-8 length of one compact JSON object with a fixed member order, absent optional members omitted, values never escaped (validation guarantees none needs it) and no trailing newline. `Web3AuditEvent.GetCanonicalEncodedSize()` computes it in one non-allocating pass. A later JSONL writer must produce the same record. The model is in [docs/encoded-size-model.md](../../docs/encoded-size-model.md). The smallest valid event is 128 bytes. The largest valid event is 3,332 bytes.

**Encoded size is not managed memory.** The writer retains the immutable event object, not encoded bytes, and the .NET heap cost per event depends on object overhead, UTF-16 strings and how many strings events share. Do not derive a process memory budget from the encoded limit.

## Privacy exclusions

An event holds identifiers, enums, short codes and one timestamp, and nothing else. There is no payload bag, free-text field, URL, secret, signature, raw request, exception text or borrowed memory (`Span`, `Memory`, `ReadOnlySequence`). Strings must pass an allowlist (letters and digits of any script plus `_ - . :`, no control, format or whitespace characters) and a heuristic backstop that rejects long hexadecimal runs and credential-like markers (which can also reject vocabulary such as `AUTHORIZATION_MISSING`). Codes are validated ASCII strings, not enums, and an unknown code is kept, never dropped. Everything is validated before retention. A full 64-digit hex digest is rejected as a reference; use a truncated digest, base32 or base64url with a prefix, or a scoped revision identifier. `ParentEventId` is checked for form only, not for existence. See [docs/privacy-and-data-handling.md](../../docs/privacy-and-data-handling.md).

## Deferred

Not in this package yet: a JSONL file writer, EF Core integration (a separate companion package), an `ILogger` adapter, integrity checkpoints and signing, the Security engine and its projection, RPC adapters, and host integration. See [docs/deferred-and-compatibility.md](../../docs/deferred-and-compatibility.md).

## More documentation

[docs/README.md](../../docs/README.md) indexes the full documentation: getting started, concepts, the event field reference, the encoded-size model, the memory writer, privacy, errors and outcomes, requiring durable evidence, deferred features and measured performance.
