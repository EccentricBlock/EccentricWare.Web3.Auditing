# Implementing a writer

For authors of durable writers (EF Core, JSONL, others) and of test doubles. The contract is one method:

```text
Task<AuditReceipt> IAuditWriter.WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken)
```

One event in, one receipt out. Terms are in the [glossary](glossary-and-context.md).

## Building the receipt

- Construct it from the event: `new AuditReceipt(status, reason, writerId, entry)`. The receipt copies the scope, event ID, kind, operation ID, item ordinal, attempt ID and `ContentFingerprint`, so it binds only to an event with the same identity and fingerprint (a deliberately constructed collision of the 64-bit FNV-1a fingerprint is the one case it cannot exclude).
- The constructor rejects incoherent pairs. The status and reason matrix:

| Status | Allowed reasons |
| --- | --- |
| COMMITTED | `None`, `Retained`, `DuplicateRetry` |
| ACCEPTED | `None`, `Retained`, `DuplicateRetry` |
| FAILED | `None`, `Cancelled`, `Conflict`, `EventTooLarge` |
| UNKNOWN | `None` |

- Use the memory writer's meanings for the reasons: `Retained` newly stored, `DuplicateRetry` an identical event already stored, `Cancelled` stopped before anything was dispatched, `Conflict` different content for a stored key, `EventTooLarge` over a size limit.
- Claim COMMITTED only for the exact event you stored durably, after the storage layer confirmed it.

## Behaviour to implement

- **Idempotency by (scope, event ID).** The same event again is not a second record. Decide that two events have the same content by comparing them with `Web3AuditEvent.Equals`, or by comparing the stored canonical record with the event's record. `ContentFingerprint` is only an index key or a quick reject: FNV-1a is not collision-resistant, so a matching fingerprint is never the proof of identical content.
- **Content conflict.** Different content for a stored key is FAILED with `Conflict`, never an overwrite.
- **Verify prior content before COMMITTED on an identical retry.** Read the stored record back and compare it with the event (`Equals`, or the canonical record) before answering COMMITTED / `DuplicateRetry`. A retry after an ambiguous failure may find a different record or nothing.
- **UNKNOWN on ambiguity.** A timeout or a lost acknowledgement after you may have dispatched the write is UNKNOWN. Do **not** report `Cancelled` after dispatch: cancellation is a known failure only when nothing was dispatched. Resolve UNKNOWN by looking up the scoped event identity on an authoritative connection.
- **Cancellation.** If the token is already cancelled and nothing was dispatched, return FAILED / `Cancelled`. After dispatch the token is not a hard I/O deadline.
- **`WriterId` stability and uniqueness.** The identity must be stable across restarts of the same logical writer and unique across writers: two writers with one ID bind each other's receipts, and a host compares the ID with its configured one. Validate it like an identifier (the receipt constructor does).
- **`ContentFingerprint`.** It is FNV-1a 64 over the canonical record ([encoded-size model](encoded-size-model.md#content-fingerprint)). You may store it as an index key, use it to reject quickly, and recompute it from a stored canonical record. It is neither tamper evidence nor proof of identical content.
- **Thread safety.** `WriteAsync` is called concurrently. Do not call into a shared database context in parallel. Bound concurrency and waiters before you build or wait: unbounded waiters retain requests.
- **Never store borrowed memory.** Events are immutable and own their data. Do not keep a `Span` or a rented buffer.
- **Null entry** throws `ArgumentNullException` before any task is returned.
- **Do not widen the event.** Store what the event holds. Do not add payloads or free text.

## A sketch

This sketch shows the shape. It keeps events in a dictionary, which stands in for durable storage, so its COMMITTED claims are only as good as that stand-in:

<!-- sample: writer-skeleton -->
```csharp
// The shape of a writer: idempotent by (scope, event ID), conflict on different content, a receipt built from the event.
// This sketch keeps events in a dictionary and claims COMMITTED only because the dictionary stands in for durable storage.
public sealed class SketchWriter(string writerId) : IAuditWriter
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Scope, string EventId), Web3AuditEvent> _stored = [];

    public Task<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (cancellationToken.IsCancellationRequested)
        {
            // Nothing was dispatched, so this is a known failure, not UNKNOWN.
            return Task.FromResult(new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled, writerId, entry));
        }

        lock (_gate)
        {
            if (_stored.TryGetValue((entry.Scope, entry.EventId), out Web3AuditEvent? existing))
            {
                // A durable writer reads the stored content back before it claims COMMITTED for a retry.
                return Task.FromResult(existing.Equals(entry)
                    ? new AuditReceipt(AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry, writerId, entry)
                    : new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.Conflict, writerId, entry));
            }

            _stored.Add((entry.Scope, entry.EventId), entry);
            return Task.FromResult(new AuditReceipt(AuditReceiptStatus.Committed, AuditReceiptReason.Retained, writerId, entry));
        }
    }
}
```

## What to test

The repository's tests show the shapes to reuse (see `test/EccentricWare.Web3.Auditing.Tests`, folders `Writer/`, `Flows/` and `TestSupport/`). A checklist:

- A new event is stored and answered `Retained`. The same instance and an equal rebuilt event answer `DuplicateRetry` and add no record.
- A different event with the same scope and event ID is `Conflict` and the stored one is untouched. Distinct scopes with one event ID do not collide.
- A pre-cancelled token returns `Cancelled` and stores nothing.
- Receipts bind: `IsBoundTo` holds for the event and fails for the same key with different content, attempt, item, operation or kind.
- Concurrent producers (see `MemoryAuditWriterConcurrencyTests`): bounds and counters hold under contention, identical concurrent retries store one record, conflicting concurrent writes have one winner.
- A randomised differential test against a naive model (see `MemoryAuditWriterDifferentialTests`).
- An ambiguous failure returns UNKNOWN, and the retry resolves it by reading the stored record.
- Nothing retains a caller's span or array.
