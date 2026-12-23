# Deferred features

## In this package

- `Web3AuditEvent`: an immutable, validated record for verification, decision and linked outcome events.
- `AuditReceipt`, `AuditReceiptStatus`, `AuditReceiptReason`: a compact receipt bound to the writer and the exact event.
- `IAuditWriter`: `Task<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken)`, plus the default members `WriterId` and `Durability` (`AuditWriterDurability`) that describe a writer.
- `MemoryAuditWriter`, its options and its statistics: one bounded in-memory writer.
- The canonical encoded-size model and the content fingerprint.

## Deferred

These are deliberately not in this package. They are later work in the verification design.

| Deferred | Why it is not here | Notes |
| --- | --- | --- |
| JSONL file writer | A later destination in this package. | One bounded UTF-8 record per line using the [canonical record](encoded-size-model.md), one serialising owner per file, rotation under a storage quota, detection of an incomplete tail. A file write alone does not meet mandatory durability. |
| EF Core integration (`EccentricWare.Web3.Auditing.EntityFrameworkCore`) | A separate companion package, so this package never depends on EF. | Initially the only writer that can qualify for required pre-action evidence, because it can return COMMITTED. |
| `ILogger` adapter | Diagnostics stay separate from the audit trail. | Logging filters and rate limits cannot account for every decision. |
| Integrity checkpoints and signing | Need independent retention and gap verification. | The base design gives no tamper-evidence guarantee. |
| The Security engine and its projection | A separate package, `EccentricWare.Web3.Security`. | It will call this package through an explicit, optional projection. |
| An adapter for the RPC event sink | Lives in the host. | Keeps the RPC package unchanged. |
| Host integration and live traffic | The first runs use synthetic, no-key fixtures. | Nothing here dispatches a transaction. |
| `ValueTask` receipts | The baseline is `Task`. | Revisit before the API is frozen, only if profiling shows a significant allocation saving. |
| An omission flag for oversized optional detail | The event rejects instead of omitting. | An additive schema change, if wanted. See [Event reference](event-reference.md#the-event-never-omits-it-rejects). |

If you need one of these, build it outside the package against the public contract ([Implementing a writer](implementing-a-writer.md)) and do not widen the event with arbitrary data. For versions, dependencies and compatibility see [Compatibility and versioning](compatibility-and-versioning.md).
