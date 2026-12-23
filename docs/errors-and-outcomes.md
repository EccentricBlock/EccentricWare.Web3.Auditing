# Errors and outcomes

Two kinds of failure exist, and they are reported differently.

- **A caller or programming error** throws. It happens while building an event, configuring a writer or passing a null. Nothing is created or stored.
- **A write outcome** is a receipt. The writer reports cancellation, conflict and oversize as `Failed` receipts, not exceptions, so the caller can tell that nothing was stored without a `try` block.

## Exceptions

### `Web3AuditEvent` constructor

| Condition | Exception | `ParamName` | What to do |
| --- | --- | --- | --- |
| A required string (`scope`, `producer`, `eventId`, `operationId`, `attemptId`) is `null` | `ArgumentNullException` | The parameter | Fix the caller. |
| `kind` is `None` or an undefined value; `disposition`, `comparison`, `observedOutcome` or `expectationLink` is undefined | `ArgumentOutOfRangeException` | The parameter | Fix the caller. |
| `itemOrdinal` is negative | `ArgumentOutOfRangeException` | `itemOrdinal` | Fix the caller. |
| `observedAt` is `default` or precedes 1970-01-01 UTC | `ArgumentOutOfRangeException` | `observedAt` | Supply the real observation time. |
| An identifier is empty, longer than 64 UTF-8 bytes, outside the allowlist, or sensitive-looking | `ArgumentException` | The parameter | Mint a valid identifier. The message does not contain the value. |
| An optional identifier is an empty string | `ArgumentException` | The parameter | Pass `null` for absent. |
| A code or evidence list has more elements than allowed, a `null` element or a duplicate | `ArgumentException` | `findingCodes`, `gapCodes` or `evidenceReferences` | Shorten or correct the list. Nothing is truncated for you. |
| A code is empty, longer than 48 characters, not ASCII or sensitive-looking | `ArgumentException` | The list parameter | Use a valid code. |
| `parentEventId` equals `eventId` | `ArgumentException` | `parentEventId` | An event cannot be its own parent. |
| Verification with a disposition other than `None` or `NotRun` | `ArgumentException` | `disposition` | Use a `Decision`. |
| Decision with `Disposition.None` | `ArgumentException` | `disposition` | A decision needs a disposition. |
| Outcome without `parentEventId` | `ArgumentException` | `parentEventId` | Link the outcome to its decision. The constructor checks the form, not that the parent exists or is retained. |
| Outcome without an `observedOutcome` | `ArgumentException` | `observedOutcome` | Say what was observed. |
| Non-outcome with an `observedOutcome` | `ArgumentException` | `observedOutcome` | Only an outcome carries one. |
| Non-decision with `actionWithheld: true` | `ArgumentException` | `actionWithheld` | Only a decision can be withheld. |
| Outcome with a disposition, comparison, expectation link or expectation, policy, facts, engine or pack reference | `ArgumentException` | `kind` | Those belong on the decision. |

A rejected event is never created, so a rejected value can never reach a writer.

If the failure is on a hot path you cannot allow to throw, check the inputs first or catch `ArgumentException` at the boundary:

```csharp
// sample: reject-invalid
public static bool TryBuildVerification(string scope, string eventId, out Web3AuditEvent? entry)
{
    try
    {
        entry = new Web3AuditEvent(
            Web3AuditEventKind.Verification,
            scope,
            "security.engine",
            eventId,
            "op-0003",
            0,
            "attempt-1",
            DateTimeOffset.UtcNow);
        return true;
    }
    catch (ArgumentException)
    {
        // Nothing was created. The rejected value is not in the exception message.
        entry = null;
        return false;
    }
}
```

Dropping the audit record because the event could not be built is an evidence gap. Surface it through a separate health signal, and for a route that requires audit, withhold the action.

### `MemoryAuditWriter`

| Condition | Exception |
| --- | --- |
| `options` is `null` | `ArgumentNullException` |
| `MaxEvents` or `MaxTotalBytes` is zero or negative, or `MaxEventBytes` is below 128 (`MinimumEventBytes`) | `ArgumentOutOfRangeException` |
| `MaxEventBytes` is larger than `MaxTotalBytes` | `ArgumentOutOfRangeException` (parameter `options`) |
| `WriterId` is not a valid identifier | `ArgumentException` |
| `WriteAsync` with a `null` entry | `ArgumentNullException`, thrown before a task is returned |

`WriteAsync` does not throw for cancellation, duplicates, conflicts or size. It returns a receipt.

### `AuditReceipt`

The public constructor, for writers that implement `IAuditWriter`, validates its arguments: `ArgumentNullException`, `ArgumentOutOfRangeException` for an undefined status or reason, and `ArgumentException` (parameter `reason`) when the reason does not fit the status or `ArgumentException` for an invalid identifier. Coherent pairs: `Failed` with `None`, `Cancelled`, `Conflict` or `EventTooLarge`; `Accepted` or `Committed` with `None`, `Retained` or `DuplicateRetry`; `Unknown` with `None`. Anything else, such as `Committed` with `Cancelled`, is rejected. The message names only the two enum values. `IsBoundTo` throws `ArgumentNullException` for a null argument.

## Receipt outcomes from the memory writer

| Status | Reason | Retained? | Meaning | What the caller should do |
| --- | --- | --- | --- | --- |
| `Accepted` | `Retained` | Yes, newly | Held in volatile memory. | Treat as best-effort evidence only. |
| `Accepted` | `DuplicateRetry` | Already was | An identical event (same object, or equal in every field including `ObservedAt` to the millisecond) with this scope and event ID is retained. No second record was made. | Treat as success for an idempotent retry. Retry with the same event object. Remember that eviction ends this protection. |
| `Failed` | `Cancelled` | No | The token was already cancelled. | The action must not rely on this record. Retry with a live token if the route needs one. |
| `Failed` | `Conflict` | No | A different event owns this scope and event ID. That includes the same event rebuilt for a retry with a new `ObservedAt`. | Fix the caller: reusing an event ID for different content is an error. Retry with the original event object, not a rebuilt copy. Mint a new event ID for a genuinely new event. Never retry unchanged. |
| `Failed` | `EventTooLarge` | No | The canonical size exceeds `MaxEventBytes`. Nothing was evicted. | Reduce the event or raise the limit. Do not retry unchanged. |

`Failed` always means "this append stored nothing", not "no copy exists": a pre-cancelled retry of an already-retained event is `Failed` with reason `Cancelled` while the original stays retained. The memory writer never returns `Committed` or `Unknown`. A durable writer may also return `Failed` with reason `None`, and `Unknown` after a timeout or lost acknowledgement. Handle `Unknown` as "may or may not be stored": do not assume either. Reconcile by scoped event identity on an authoritative store.

```csharp
// sample: handle-receipt
public static string Describe(AuditReceipt receipt)
{
    return receipt.Reason switch
    {
        AuditReceiptReason.Retained => "retained in memory (volatile)",
        AuditReceiptReason.DuplicateRetry => "identical event already retained; nothing added",
        AuditReceiptReason.Conflict => "a different event owns this scope and event ID; fix the caller",
        AuditReceiptReason.EventTooLarge => "larger than the per-event limit; nothing was stored or evicted",
        AuditReceiptReason.Cancelled => "cancelled before retention; nothing was stored",
        _ => "other writer-specific reason",
    };
}
```

Always check the binding as well as the status: see [Concepts and delivery semantics](concepts.md#binding).
