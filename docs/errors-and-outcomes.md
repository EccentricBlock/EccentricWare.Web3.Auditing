# Errors and outcomes

Two kinds of failure exist, and they are reported differently.

- **A caller or programming error** throws. It happens while building an event, configuring a writer or passing a null. Nothing is created or stored.
- **A write outcome** is a receipt. The writer reports cancellation, conflict and oversize as FAILED receipts, not exceptions, so the caller can tell that nothing was stored without a `try` block.

For question-led help see [Troubleshooting](troubleshooting.md).

## Exceptions

### `Web3AuditEvent` constructor

| Condition | Exception | `ParamName` |
| --- | --- | --- |
| A required string (`scope`, `producer`, `eventId`, `operationId`, `attemptId`) is `null` | `ArgumentNullException` | The parameter |
| `kind` is `None` or undefined; `disposition`, `comparison`, `observedOutcome` or `expectationLink` is undefined | `ArgumentOutOfRangeException` | The parameter |
| `itemOrdinal` is negative | `ArgumentOutOfRangeException` | `itemOrdinal` |
| `observedAt` is `default` or precedes 1970-01-01 UTC | `ArgumentOutOfRangeException` | `observedAt` |
| An identifier is empty, over 64 UTF-8 bytes, outside the allowlist, not in Normalization Form C, long-hex-like or credential-marker-like (non-ASCII identifiers also fail under invariant globalization) | `ArgumentException` | The parameter |
| An optional identifier is an empty string | `ArgumentException` | The parameter (pass `null` for absent) |
| A code or evidence list has too many elements, a `null` element or a duplicate | `ArgumentException` | `findingCodes`, `gapCodes` or `evidenceReferences` |
| A code is empty, over 48 characters, not ASCII or long-hex-like (credential markers are not checked in codes) | `ArgumentException` | The list parameter |
| `parentEventId` equals `eventId` | `ArgumentException` | `parentEventId` |
| Verification with a disposition other than `None` or `NotRun` | `ArgumentException` | `disposition` |
| Decision with `Disposition.None` | `ArgumentException` | `disposition` |
| Outcome without `parentEventId` (the constructor checks the form, not that the parent exists) | `ArgumentException` | `parentEventId` |
| Outcome without an `observedOutcome`; a non-outcome with one | `ArgumentException` | `observedOutcome` |
| A non-decision with `actionWithheld: true` | `ArgumentException` | `actionWithheld` |
| An outcome with a disposition, comparison, expectation link or expectation, policy, facts, engine or pack reference | `ArgumentException` | `kind` |

A rejected event is never created, so a rejected value can never reach a writer. The messages never contain the value. If a hot path cannot allow a throw, validate first or catch `ArgumentException` at the boundary:

<!-- sample: reject-invalid -->
```csharp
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

Dropping the audit record because the event could not be built is an evidence gap. Surface it through a separate health signal and, for a route that requires audit, withhold the action.

### `MemoryAuditWriter`

| Condition | Exception |
| --- | --- |
| `options` is `null` | `ArgumentNullException` |
| `MaxEvents` or `MaxTotalBytes` is zero or negative, or `MaxEventBytes` is below 128 | `ArgumentOutOfRangeException` (parameter names the setting) |
| `MaxEventBytes` is larger than `MaxTotalBytes` | `ArgumentOutOfRangeException` (parameter `options`) |
| `WriterId` is not a valid identifier | `ArgumentException` |
| `WriteAsync` with a `null` entry | `ArgumentNullException`, thrown before a task is returned |

`WriteAsync` does not throw for cancellation, duplicates, conflicts or size. It returns a receipt.

### `AuditReceipt`

The public constructor is for writers: `AuditReceipt(status, reason, writerId, entry)`. It throws `ArgumentNullException` for a null `writerId` or `entry`, `ArgumentOutOfRangeException` for an undefined status or reason, and `ArgumentException` for an invalid `writerId` or an incoherent pair (parameter `reason`). The message names only the two enum values. `IsBoundTo` and `IsCommittedFor` throw `ArgumentNullException` for a null argument.

#### Which reasons each status allows

This table is the single source for the coherence matrix, and `DocumentationTests` checks it against the constructor. The rule behind it: FAILED means **this append stored nothing**, so it allows every reason that says so. UNKNOWN means the append **may** have been stored, so it carries no reason. ACCEPTED and COMMITTED mean it was stored (or an identical event already was).

| Status | Allowed reasons |
| --- | --- |
| COMMITTED | `None`, `Retained`, `DuplicateRetry` |
| ACCEPTED | `None`, `Retained`, `DuplicateRetry` |
| FAILED | `None`, `Cancelled`, `Conflict`, `EventTooLarge`, `Saturated`, `StorageUnavailable` |
| UNKNOWN | `None` |

## Receipt outcomes from the memory writer

| Status | Reason | Stored by this append? | What the caller should do |
| --- | --- | --- | --- |
| ACCEPTED | `Retained` | Yes | Treat as best-effort evidence only. |
| ACCEPTED | `DuplicateRetry` | No, already held | Treat as success for an idempotent retry. Remember that eviction ends this protection. The retry rule is in [Memory writer](memory-writer.md#retrying-safely). |
| FAILED | `Cancelled` | No | The action must not rely on this record. Retry with a live token if the route needs one. |
| FAILED | `Conflict` | No | A different event owns this scope and event ID. Fix the caller. Retry with the original event object, or mint a new event ID for a genuinely new event. Never retry unchanged. |
| FAILED | `EventTooLarge` | No | Reduce the event or raise the limit. Do not retry unchanged. |

The memory writer never returns the next two reasons: it has no admission limit and no storage to lose. A writer with a bounded queue or real storage can.

| Status | Reason | Stored by this append? | What the caller should do |
| --- | --- | --- | --- |
| FAILED | `Saturated` | No | The writer is at its admission limit and refused the append before building or touching anything. Retry later with backoff, or withhold if the route requires audit. Do not retry in a tight loop. |
| FAILED | `StorageUnavailable` | No | The storage could not be used (a file or connection failed before anything was sent). Nothing was stored. Withhold if the route requires audit, raise a health signal and retry later. A failure after a write may have reached the storage is UNKNOWN, not this. |

A durable writer may also return FAILED with reason `None`, and UNKNOWN after a timeout or a lost acknowledgement. Handle UNKNOWN as "may or may not be stored": do not assume either. Reconcile by scope and event ID on an authoritative store.

Always check the binding as well as the status. In this sample `authoritativeWriterId` is the identity of the writer instance you hold (`MemoryAuditWriter.WriterId`, or a durable writer's configured identity), never a value read from the receipt. It checks the binding, then reads the status and reason together:

<!-- sample: handle-receipt -->
```csharp
public static string Describe(AuditReceipt receipt, string authoritativeWriterId, Web3AuditEvent entry)
{
    if (!receipt.IsBoundTo(authoritativeWriterId, entry))
    {
        return "not a receipt for this event from the authoritative writer: ignore it";
    }

    if (receipt.IsCommittedFor(authoritativeWriterId, entry))
    {
        return "durably committed";
    }

    return (receipt.Status, receipt.Reason) switch
    {
        (AuditReceiptStatus.Accepted, AuditReceiptReason.Retained) => "held by a volatile writer (not durable)",
        (AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry) => "an identical event is already held by a volatile writer",
        (AuditReceiptStatus.Failed, AuditReceiptReason.Conflict) => "a different event owns this scope and event ID: fix the caller",
        (AuditReceiptStatus.Failed, AuditReceiptReason.EventTooLarge) => "larger than the writer's per-event limit: this append stored nothing",
        (AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled) => "cancelled: this append stored nothing",
        (AuditReceiptStatus.Failed, AuditReceiptReason.Saturated) => "the writer is at its admission limit: this append stored nothing, so retry later with backoff",
        (AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable) => "the storage could not be used: this append stored nothing",
        (AuditReceiptStatus.Unknown, _) => "ambiguous: it may or may not be stored, so reconcile by scope and event ID",
        _ => "this append stored nothing, or the writer gave no reason",
    };
}
```
