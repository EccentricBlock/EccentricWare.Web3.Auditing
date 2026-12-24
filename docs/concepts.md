# Concepts and delivery semantics

Terms are defined in the [glossary](glossary-and-context.md).

## The audit key

An event is identified by its **scope** and its **event ID**, compared ordinally. Both come from the host: the scope is the trusted tenant or account boundary the host has already authorised, and the event ID is minted by the host for this record.

A client-supplied JSON-RPC ID is never the audit key. A client can reuse `1` on every request, repeat IDs on purpose and choose the value. The event has no field for it, so it cannot be used by mistake. To keep a link to a request, store a host-minted reference to the captured request evidence in `RequestReference`.

## Three kinds of event

| Kind | Records | Typical count |
| --- | --- | --- |
| `Verification` | What was compared and found: comparison, finding codes, gap codes, evidence references. No policy decision. | One standalone append. |
| `Decision` | A policy decision (`Allow`, `Deny`, `Review`, `Unknown`, `NotRun`), whether the host withheld the action, and the inputs it used. | One append. A denied or incomplete request is one withheld decision. |
| `Outcome` | What was independently observed after a planned action: `NotDispatched` (including a late withholding), `Succeeded`, `Failed`, `Unknown`. It names its decision in `ParentEventId`. | One append, only for a planned dispatch. |

For a planned dispatch, write the decision first, then the outcome. Never merge a decision and an outcome across an external side effect: a decision with no outcome cannot prove whether downstream was called. Record a late withholding as an outcome of `NotDispatched`. The decision stays what policy said.

## Receipts

`IAuditWriter.WriteAsync` returns one `AuditReceipt` per append. It carries a status, a reason, the writer ID and a copy of the identity and fingerprint of the event it is for.

| Status | Meaning | Returned by |
| --- | --- | --- |
| COMMITTED | The exact event is durably committed by an authoritative writer. | A durable writer only: `EfAuditWriter<TContext>`, and only when it has verified durability. `MemoryAuditWriter` and `JsonlAuditWriter` never return it. |
| ACCEPTED | A volatile or best-effort destination holds the event. Not durable evidence. | `MemoryAuditWriter`, on retention and on an identical retry. `JsonlAuditWriter`, once the line is written and flushed to the operating system, and on an identical retry. `EfAuditWriter<TContext>`, when the row is stored but durability could not be verified. |
| FAILED | **This append stored nothing.** A copy from an earlier append can still be retained: a pre-cancelled retry of a retained event is FAILED while the original stays. | `MemoryAuditWriter`, on cancellation, conflict and oversize. `JsonlAuditWriter` and `EfAuditWriter<TContext>` also on a full admission limit and on storage that could not be used before anything was sent. |
| UNKNOWN | The result is ambiguous: a timeout or a lost acknowledgement. This is also `default(AuditReceiptStatus)`, so an unset status never reads as success. | `JsonlAuditWriter`, on a failure during or after the write, and `EfAuditWriter<TContext>`, when a save failed and one read could not find the row. `MemoryAuditWriter` never returns it. |

The reason (`Retained`, `DuplicateRetry`, `Cancelled`, `Conflict`, `EventTooLarge`, `Saturated`, `StorageUnavailable`, `None`) says why. FAILED means this append stored nothing and UNKNOWN means it may have. [Errors and outcomes](errors-and-outcomes.md) says which pairs are valid and what to do with each.

### Binding

A receipt copies its event's scope, event ID, kind, operation ID, item ordinal, attempt ID and content fingerprint.

- `receipt.IsBoundTo(writerId, entry)` is true only when the receipt was issued under that writer identity **for that event's identity and fingerprint**: all of those fields match (a deliberately constructed collision of the 64-bit FNV-1a fingerprint is the one case it cannot exclude). A receipt for event A does not bind to event B that has the same key but different content, attempt, item, operation or kind. It does not look at the status.
- `receipt.IsCommittedFor(writerId, entry)` is `Status == Committed && IsBoundTo(...)`. **Use it to gate an action on durable evidence.** `IsBoundTo` alone is not proof of commit.

### Receipts are only as trustworthy as their source

This section is the single source for receipt trust.

- Anyone in the process can create an `AuditReceipt` with any status, because writers in other packages must be able to. A receipt proves nothing about its issuer beyond the `WriterId` string it carries.
- Two writers with the same `WriterId` bind each other's receipts. Give each writer a unique identity.
- The fingerprint catches mix-ups. It is neither tamper evidence nor proof of identical content: FNV-1a is not a cryptographic hash, so equal content is decided by `Equals` or by comparing canonical records.
- So a host takes receipts only from the writer **instance it holds** and configured as authoritative, compares `WriterId` with that writer's configured identity (never with a value read from a receipt to choose whom to believe), and uses `IsCommittedFor`.

## Writer capabilities

A writer can describe itself through `IAuditWriter.WriterId` (the identity on its receipts, or `null`) and `IAuditWriter.Durability`: `Unspecified` (it does not say, as with every older one-method writer), `Volatile` (memory only), `BestEffortPersistent` (survives the process, but never claims COMMITTED) or `Durable` (may return COMMITTED when it has established durability). Only a writer that reports `Durable` returns COMMITTED (the invariant `only-durable-writers-commit`). The members let a host reject an unsuitable writer when it starts. They are claims, not proof, so the gate on an action stays `IsCommittedFor`. See [Requiring durable evidence](durable-evidence.md#choosing-and-checking-the-authoritative-writer).

## What the memory writer can and cannot claim

It can claim that it retained the event now, or that it recognised an identical event it already holds. It cannot claim durability: the data lives in process memory and can be lost to eviction, process exit or a crash. So it reports `Volatile` and returns ACCEPTED or FAILED, never COMMITTED or UNKNOWN. Its failures are `Cancelled`, `Conflict` and `EventTooLarge` only. It suits tests, local inspection and routes that explicitly accept best-effort evidence, and it never satisfies a route that requires durable evidence ([Requiring durable evidence](durable-evidence.md)). Eviction is counted, never silent, and an earlier ACCEPTED receipt does not promise that the event is still retained.

## What the JSONL writer can and cannot claim

It can claim that it wrote the line and flushed it to the operating system (ACCEPTED), that it stored nothing (FAILED, including `Saturated` and `StorageUnavailable`), or that it cannot tell (UNKNOWN, after a failure during or after the write). It cannot claim durability: it does not call `fsync`, it does not check the disk and a deduplication window of recent keys is its only memory, so it reports `BestEffortPersistent` and never returns COMMITTED. Its evidence survives the process exiting, and an operating-system crash or power loss can still lose it. It suits routes that accept best-effort evidence and it never satisfies a route that requires durable evidence. Details: [JSONL writer](jsonl-writer.md).

## What the EF Core writer can and cannot claim

It can claim COMMITTED when a save succeeded **and** it has established that the save is durable: for SQLite, `PRAGMA synchronous` is FULL or EXTRA on the connection it saved with and the main database is a file; for any other provider, only when the host asserts it (`AssertDurableCommit`). It claims ACCEPTED when the row is stored but durability is not established, FAILED when this append stored nothing, and UNKNOWN when a save failed and one read of the stored row could not settle it. It reports `Durable` as a capability, not as a promise about one write, so a host still gates every action on `IsCommittedFor`. It cannot claim durability it did not verify: an in-memory SQLite database, `synchronous` of `OFF` or `NORMAL` and any unasserted provider give ACCEPTED. Only SQLite is tested. Details: [EF Core writer](ef-writer.md).

## Routes and what to expect

| Route | Writer | If the write does not succeed |
| --- | --- | --- |
| Local inspection | None, or memory | No effect on the request. |
| Explicit best effort | JSONL (evidence kept in files) or memory | Continue within the route's policy. Expose the losses and degraded health. Do not retry in a loop on the request thread. |
| Required pre-action | A writer that reports `Durable` and returns COMMITTED (the EF Core writer, on a verified-durable database) | Withhold the action and alert independently. A memory writer is not enough. |
| Denied or incomplete | Any | Keep the action withheld even if audit fails. Surface the evidence gap through a separate health signal. |

The EF Core writer is the one writer in this package that reports `Durable` and can return COMMITTED, and only for a write whose durability it established ([EF Core writer](ef-writer.md#receipts)). The file writer (JSONL, `BestEffortPersistent`) is for best-effort routes: see the [JSONL writer](jsonl-writer.md), [Requiring durable evidence](durable-evidence.md) and [Implementing a writer](implementing-a-writer.md).

## Scope, attempts and retries

The same event ID in two scopes is two different events. Two attempts of one operation need two event IDs and each carries its own `AttemptId`. Reusing an event ID for different content in the same scope is a conflict, not a new attempt. The retry rule is in [Memory writer](memory-writer.md#retrying-safely).

## Evidence references and gaps

`EvidenceReferences` names independently retained evidence (a captured request, a facts snapshot). If the evidence is not retained, record it first or say so with a gap code. `GapCodes` records missing or unavailable evidence and `FindingCodes` records what was found. Neither the event nor a writer checks that a parent or an evidence reference exists. For the check-state convention see [Event reference](event-reference.md#check-states).
