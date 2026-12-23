# Concepts and delivery semantics

## The audit key

An event is identified by its **scope** and its **event ID**, compared ordinally. Both come from the host. The scope is the trusted tenant or account boundary the host has already authorised. The event ID is minted by the host for this record.

A client-supplied JSON-RPC ID is never the audit key. A client can reuse `1` on every request, can send duplicates on purpose and can choose the value. The event has no field for it, so it cannot be used by mistake. If you need to keep a link to a request, store a host-minted reference to the captured request evidence in `RequestReference`.

## Three kinds of event

| Kind | Records | Typical count |
| --- | --- | --- |
| `Verification` | What was compared and found: comparison, finding codes, gap codes, evidence references. No policy decision. | One standalone append. |
| `Decision` | A policy decision (`Allow`, `Deny`, `Review`, `Unknown`, `NotRun`), whether the host withheld the action, and the inputs it used by immutable revision or scoped reference. | One append. A denied or incomplete request is a single withheld decision. |
| `Outcome` | What was independently observed after a planned action: `NotDispatched` (including a late withholding), `Succeeded`, `Failed`, `Unknown`. It names its decision in `ParentEventId`. | One append, only for a planned dispatch. |

For a planned dispatch, write the decision first, then the outcome. Never merge a decision and an outcome across an external side effect: a decision with no outcome cannot prove whether downstream was called. Record a late withholding as an outcome of `NotDispatched`.

## Receipts

`IAuditWriter.WriteAsync` returns one `AuditReceipt` per append. The receipt carries a **status**, a **reason**, the **writer ID**, the event's **scope** and the event's **event ID**.

| Status | Meaning | Returned by |
| --- | --- | --- |
| `Committed` | The exact event is durably committed by an authoritative writer. | A durable writer only. `MemoryAuditWriter` never returns it. |
| `Accepted` | A volatile or best-effort destination holds the event. Not durable evidence. | `MemoryAuditWriter` on retention and on an identical retry. |
| `Failed` | This append stored nothing. A copy from an earlier append can still be retained: a pre-cancelled retry of an already-retained event is `Failed` with reason `Cancelled` while the original stays. | `MemoryAuditWriter` on cancellation, conflict and oversize. |
| `Unknown` | The result is ambiguous: a timeout or a lost acknowledgement. This is also the value of `default(AuditReceiptStatus)`, so an unset status never reads as success. | A durable writer. `MemoryAuditWriter` never returns it. |

The reason (`Retained`, `DuplicateRetry`, `Cancelled`, `Conflict`, `EventTooLarge`, `None`) says why. See [Errors and outcomes](errors-and-outcomes.md) for what to do with each.

### Receipts are only as trustworthy as their source

Anyone can create an `AuditReceipt` with any status, because writers in other packages must be able to. A receipt therefore proves nothing about its issuer beyond the `WriterId` string it carries. A host must take receipts only from the writer **instance it holds** and configured as authoritative, and compare `WriterId` with that writer's configured identity. Never accept a receipt that arrived by another route, and never use the identity printed on a receipt to decide which writer to believe. The constructor rejects incoherent pairs (for example `Committed` with `Cancelled`), which stops a careless writer but not a dishonest one.

### Binding

A receipt is bound to its writer, scope and event ID. `receipt.IsBoundTo(writerId, entry)` is true only when the receipt came from the writer with that ID and names the same scope and event ID as `entry`. It does not compare event content. A receipt from a mirror, for another item, or from another scope returns `false`. Always check the binding before you rely on a status, and always check it against the identity of the writer you consider authoritative, not the writer ID printed on the receipt itself.

## What the memory writer can and cannot claim

It can claim that it retained the event now, or that it recognised an identical event it already holds. It cannot claim durability, because the data lives in process memory and can be lost to eviction, process exit or a crash. So:

- It returns `Accepted` or `Failed`, never `Committed` and never `Unknown`.
- It is suitable for tests, local inspection and routes that explicitly accept best-effort evidence.
- It does not satisfy a route that requires durable evidence. See [Requiring durable evidence](durable-evidence.md).
- Eviction is counted in the statistics. It is never silent. A receipt that was `Accepted` earlier does not promise the event is still retained later.

## Routes and what to expect

| Route | Writer | If the write does not succeed |
| --- | --- | --- |
| Local inspection | None, or memory | No effect on the request. |
| Explicit best effort | Memory is acceptable | Continue within the route's policy. Expose the losses and degraded health. Do not retry in a loop on the request thread. |
| Required pre-action | A durable writer that can return `Committed` | Withhold the action and alert independently. A memory writer is not enough. |
| Denied or incomplete | Any | Keep the action withheld even if audit fails. Surface the evidence gap through a separate health signal. |

The package supplies the memory writer and the contract. Durable writers (EF Core, JSONL) are later work. See [Deferred features and compatibility](deferred-and-compatibility.md).

## Scope and attempts

The same event ID in two scopes is two different events. Two attempts of one operation need two event IDs, and each attempt carries its own `AttemptId`. Reusing an event ID for different content in the same scope is a conflict, not a new attempt: the writer rejects it. That includes retrying with an event rebuilt at a later `ObservedAt`: keep the event and retry with the same object.

## Evidence references and gaps

`ParentEventId` is checked for form only. Neither the event nor a writer checks that the parent exists or is retained: resolving the chain is the reader's job.

`EvidenceReferences` names independently retained evidence (a captured request, a facts snapshot). If the evidence is not retained, record it first or say so with a gap code. `GapCodes` records missing or unavailable evidence. `FindingCodes` records what was found. Codes are short ASCII strings, not enums, so a newer rule pack can add codes without a library change. Unknown codes are kept verbatim and never dropped.
