# Requiring durable evidence

Some routes must not act unless the audit record is durable. This page is for the host that makes that decision. The memory writer cannot satisfy such a route, and the package is built so that it never appears to.

## The rule

A route that requires durable evidence before an action may proceed only when it holds a receipt that is all of:

1. `Status == Committed`;
2. issued by the **authoritative writer instance the host holds**, whose configured writer ID matches `receipt.WriterId`. The ID printed on a receipt is a claim, not proof: anyone can create a receipt;
3. for **this exact scope and event ID**;
4. for **this attempt**, not an earlier one.

Anything else withholds the action. That includes `Accepted`, `Failed`, `Unknown`, a cancelled write, a receipt from a mirror or another writer, a receipt for another event, and a missing receipt.

```csharp
// sample: durable-gate
public static bool MayDispatch(AuditReceipt receipt, string authoritativeWriterId, Web3AuditEvent decision)
{
    // Only a COMMITTED receipt, from the authoritative writer, for this exact scope and event ID, counts.
    // A memory writer never satisfies this, so a route that needs durable evidence withholds the action.
    return receipt.Status == AuditReceiptStatus.Committed
        && receipt.IsBoundTo(authoritativeWriterId, decision);
}
```

`IsBoundTo` checks the writer, scope and event ID. It does not compare event content, so a durable writer must itself reject conflicting content for a reused key. Checking the attempt is the host's job: an attempt has its own event ID and `AttemptId`, so a receipt for an older attempt names an older event ID and fails the binding.

## Choosing and checking the authoritative writer

`IAuditWriter` has one method. It exposes no writer identity and no way to ask "can you produce `Committed`?". The v3 design fixes that shape, so the package cannot tell a host which writer is suitable. The host has to say so itself:

1. **Configure the authoritative writer identity explicitly.** The host holds one writer instance for each route that requires durable evidence, and one configured writer ID string that it expects on that writer's receipts (a durable writer takes its identity from its own configuration; `MemoryAuditWriter` exposes `WriterId`).
2. **Reject unsuitable writers at configuration time.** Keep an allow-list of writer types the host trusts for durable routes. Reject `MemoryAuditWriter` with a type check (`writer is MemoryAuditWriter`) and reject any writer type that is not on the list. Refuse to start, or refuse to enable the route, rather than discover the mismatch on a request.
3. **Check every receipt.** Take it from the instance you hold, compare `WriterId` with the configured identity and call `IsBoundTo` as in the gate above. A receipt is only as trustworthy as its source: see [Concepts](concepts.md#receipts-are-only-as-trustworthy-as-their-source).

**Cancellation in a durable writer.** `Failed` with `Cancelled` means the token was cancelled before any write began. A durable writer that sees cancellation after it has dispatched a write cannot know whether the record was stored, so it should return `Unknown` with no reason. The host withholds on anything except a bound `Committed` receipt either way.

If the route requires durable evidence and the only writer is a `MemoryAuditWriter`, the host **withholds** the action. Memory is volatile, and `Accepted` means the event is held in a process that can lose it. The writer never returns `Committed`, so the gate can never pass, which is the intended behaviour. The type check in step 2 makes that visible when the host starts instead of on the first request.

A future capability member on `IAuditWriter` (for example a durability level or a writer ID) would let a host ask the writer instead of keeping a list. That is an open follow-up, recorded in the [decision log](agents/decision-log.md). It is not part of this package.

## Denied, incomplete and withheld decisions

A decision that is `Deny`, `Unknown` or incomplete stays withheld even if the audit write fails. Audit failure never turns a refusal into an allowance. Record the evidence gap through a separate health signal.

## Recording a late withholding

When the decision is `Allow` but the host then withholds the action because the receipt does not qualify, do not rewrite the decision. Append a separate `Outcome` event linked to it, with `ObservedOutcome.NotDispatched` and a gap code such as `AUDIT_NOT_COMMITTED`. The decision stays what policy said. The outcome says what the host did. The test suite exercises exactly this flow with synthetic inputs and no keys (`NoKeyFlowTests`), including a matching approval on a best-effort route, a finite amount mismatch and a matching approval that is withheld because only the memory writer is available.

Whether you can write that outcome event also depends on the writer. If the writer is down, the withholding still holds. You cannot record it, and that is a health signal, not a reason to proceed.

## What this package does not do for you

- It does not know your routes or decide which require durable evidence.
- It does not bound the number of callers waiting for a durable writer. Admit work before you build events and before you wait. A semaphore with unlimited waiters still retains requests.
- It does not provide a durable writer. EF Core and JSONL writers are later work.
- It does not make a decision single-use. Atomic single-use ownership of an attempt belongs to the enforcing host.
- It does not prove tamper evidence. Signed checkpoints and gap verification are later work.

See [Deferred features and compatibility](deferred-and-compatibility.md) and [Concepts and delivery semantics](concepts.md).
