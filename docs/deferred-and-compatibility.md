# Deferred features and compatibility

## In this package

- `Web3AuditEvent`: an immutable, validated record for verification, decision and linked outcome events.
- `AuditReceipt`, `AuditReceiptStatus`, `AuditReceiptReason`: a compact receipt bound to writer, scope and event ID.
- `IAuditWriter`: `Task<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken)`.
- `MemoryAuditWriter`, its options and its statistics: one bounded in-memory writer.
- The canonical encoded-size model.

## Deferred

These are deliberately not in this package. They are later work in the verification design (v3), where the package list says what each destination keeps and leaves out.

| Deferred | Why it is not here | Notes |
| --- | --- | --- |
| JSONL file writer | Later destination in the same package. | Must write one bounded UTF-8 record per line using the [encoded-size model](encoded-size-model.md), with one serialising owner per file, rotation under a storage quota and detection of an incomplete tail. Neither a file write nor a queue receipt meets mandatory durability. |
| EF Core integration (`EccentricWare.Web3.Auditing.EntityFrameworkCore`) | A separate companion package, so this package never depends on EF. | Initially the only writer that can qualify for required pre-action evidence, because it can return `Committed`. Staging an entity never yields a committed receipt. |
| `ILogger` adapter | Diagnostics stay separate from the audit trail. | Logging filters and rate limits cannot account for every decision. |
| Integrity checkpoints and signing | Need independent retention and gap verification. | The base design gives no full tamper-evidence guarantee. |
| The Security engine and its projection to `Web3AuditEvent` | A separate package, `EccentricWare.Web3.Security`. | It will call this package through an explicit, optional projection. This package has no dependency on it. |
| An adapter for the RPC event sink | Lives in the host. | Keeps the RPC package unchanged. |
| Host integration and live traffic | The first runs use synthetic, no-key fixtures. | Nothing here dispatches a transaction. |
| `ValueTask` receipts | The baseline is `Task`, as v3 specifies. | Revisit before freezing the API only if profiling shows a significant allocation saving. See [Performance](performance.md). |

If you need something from this list, build it outside the package against the public contract, and do not widen the event with arbitrary data to fit. A new field should go through the [change checklist](agents/change-checklist.md).

## Compatibility

| Aspect | Position |
| --- | --- |
| Target framework | `net10.0`. |
| Runtime dependencies | None beyond the .NET base class library. No DataTypes, RPC, EF Core, Security or logging package. The nuspec has an empty dependency group. `dotnet list package` also shows two build-time packages for the shipping project: the private PublicApiAnalyzers and the implicit `Microsoft.NET.ILLink.Tasks` that `IsAotCompatible` adds from the SDK's `library-packs` source. Neither flows to consumers. |
| Version | **Unset.** No release version, tag or package validation baseline exists. The first release version is a human decision. |
| Public API tracking | `PublicAPI.Unshipped.txt` lists every public member and the Roslyn public API analyzer enforces it in the build. `PublicAPI.Shipped.txt` is empty until a release. |
| Event schema | `SchemaVersion` is `1`. The [canonical record](encoded-size-model.md) is versioned by the `v` member. A change to fields or names must raise it. |
| Trimming and AOT | The project sets `IsAotCompatible`, which turns on the trim and AOT analysers, and the build passes with warnings as errors. No native AOT publish has been run for this package. |
| Thread safety | `MemoryAuditWriter` is safe for concurrent use. `Web3AuditEvent`, `AuditReceipt` and the statistics are immutable. |
| EF Core | The core package does not use EF APIs. The DataTypes package is reported to pull EF Core in transitively. This package does not reference DataTypes, so it does not inherit that. A future EF companion is a coordinated, separate release. |

## Delivery order

The verification design lists the order of work. The first increment is this package's contract and memory writer with synthetic fixtures. Adapters and storage (JSONL, `ILogger`, optional EF) come next. Host shadow mode comes after that. Each step is a separate, reviewed change.
