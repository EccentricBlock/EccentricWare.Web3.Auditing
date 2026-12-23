# Requiring durable evidence

Some routes must not act unless the audit record is durable. This page is for the host that makes that decision. The memory writer cannot satisfy such a route, and the package is built so that it never appears to. Terms are in the [glossary](glossary-and-context.md).

## The rule

A route that requires durable evidence may proceed only when `receipt.IsCommittedFor(authoritativeWriterId, decision)` is true. That means all of:

1. `Status == Committed`;
2. the receipt carries the **configured identity of the authoritative writer**. The ID printed on a receipt is a claim, not proof (see [Concepts](concepts.md#receipts-are-only-as-trustworthy-as-their-source));
3. the receipt is for this event: scope, event ID, kind, operation, item, attempt and content fingerprint all match. A receipt for an older attempt, a different item or the same key with different content fails (apart from a deliberately constructed collision of the 64-bit fingerprint).

Anything else withholds the action: ACCEPTED, FAILED, UNKNOWN, a cancelled write, a receipt from a mirror, another event or other content, and a missing receipt.

<!-- sample: durable-gate -->
```csharp
public static bool MayDispatch(AuditReceipt receipt, string authoritativeWriterId, Web3AuditEvent decision)
{
    // Only a COMMITTED receipt, issued under the authoritative writer's identity, for exactly this event, counts.
    // A memory writer never satisfies this, so a route that needs durable evidence withholds the action.
    return receipt.IsCommittedFor(authoritativeWriterId, decision);
}
```

Where `authoritativeWriterId` comes from: it is the identity you configured for the writer instance you hold. For a `MemoryAuditWriter` it is the `WriterId` property (generated per instance, or set through the options). For a durable writer it is that writer's own configured identity. Read it from the writer you configured, never from a receipt.

`IsBoundTo` alone is not enough: it ignores the status. A durable writer must itself reject conflicting content for a reused key and read stored content back before it claims COMMITTED for an identical retry ([Implementing a writer](implementing-a-writer.md)).

## Choosing and checking the authoritative writer

`IAuditWriter` has one method. It exposes no writer identity and no way to ask "can you produce `Committed`?". The interface has one method in 0.1.0, so the package cannot tell a host which writer is suitable. The host has to say so:

1. **Configure the authoritative writer identity explicitly.** The host holds one writer instance for each route that requires durable evidence, and the writer ID it expects on that writer's receipts. Give each writer a unique identity: two writers with the same ID bind each other's receipts.
2. **Reject unsuitable writers at configuration time.** Keep an allow-list of writer types trusted for durable routes. Reject `MemoryAuditWriter` with a type check (`writer is MemoryAuditWriter`) and any type not on the list. Refuse to start, or to enable the route, instead of finding out on a request.
3. **Check every receipt** from the instance you hold, as in the rule above.

If the route requires durable evidence and the only writer is a `MemoryAuditWriter`, the host **withholds** the action. The writer never returns COMMITTED, so the gate can never pass. The type check in step 2 makes that visible when the host starts.

This allow-list, configured ID and type check is the **interim approach**. `IAuditWriter` is planned to gain a writer identity and a durability level as default interface members when the first durable writer is built, which will let a host ask the writer instead of keeping a list. That is decided and tracked as roadmap item [R-1](agents/roadmap.md#r-1-iauditwriter-capability-members-writer-identity-and-durability-level); it is not part of this package yet.

## Testing a gate: obtaining a COMMITTED receipt

A test cannot get a COMMITTED receipt from `MemoryAuditWriter`. Build one with a test-only fake durable writer that constructs the receipt from the event:

<!-- sample: fake-durable-writer -->
```csharp
// A test-only stand-in for a durable writer, so a gate test can obtain a COMMITTED receipt.
public sealed class FakeDurableWriter(string writerId) : IAuditWriter
{
    public Task<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken) =>
        Task.FromResult(new AuditReceipt(AuditReceiptStatus.Committed, AuditReceiptReason.Retained, writerId, entry));
}
```

The repository's own tests use this pattern (`StubDurableWriter` in `test/EccentricWare.Web3.Auditing.Tests/Flows/SyntheticHost.cs`) together with a mirror writer, a writer that acknowledges the wrong event and a failing writer, to show that only the authoritative writer's receipt for the exact event opens the gate.

## Denied, incomplete and withheld decisions

A decision that is `Deny`, `Unknown` or incomplete stays withheld even if the audit write fails. Audit failure never turns a refusal into an allowance. Record the evidence gap through a separate health signal.

## Recording a late withholding

When the decision is `Allow` but the host then withholds because the receipt does not qualify, do not rewrite the decision. Append a separate `Outcome` event linked to it, with `ObservedOutcome.NotDispatched` and a gap code such as `AUDIT_NOT_COMMITTED`. The decision stays what policy said and the outcome says what the host did. The no-key flow tests (`NoKeyFlowTests`, synthetic inputs, no keys) exercise this for a matching approval on a best-effort route, a finite amount mismatch, and a matching approval withheld because only the memory writer is available. If the writer is down you cannot record the late withholding. The withholding still holds, and the gap is a health signal.

## What this package does not do for you

- It does not know your routes or decide which require durable evidence.
- It does not bound the number of callers waiting for a durable writer. Admit work before you build events and before you wait: a semaphore with unlimited waiters still retains requests.
- It does not provide a durable writer. EF Core and JSONL writers are later work.
- It does not make a decision single-use. Atomic single-use ownership of an attempt belongs to the enforcing host.
- It does not prove tamper evidence.
