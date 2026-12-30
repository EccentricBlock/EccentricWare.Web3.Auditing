# Implementing a writer

For authors of durable writers and of test doubles. The package's own writers are worked examples of both kinds. [JsonlAuditWriter](jsonl-writer.md) reports `BestEffortPersistent`, never returns COMMITTED, and uses `Saturated`, `StorageUnavailable` and UNKNOWN. [EfAuditWriter](ef-writer.md) is the durable example: it reports `Durable`, returns COMMITTED only when it has established durability (by its own check or, where it makes none, the host's assertion) and ACCEPTED otherwise, bounds concurrency and waiting before it touches the database, resolves any uncertain save with one bounded read that compares the stored record, and rejects an ambient transaction loudly. The contract is one method and two descriptive members:

```text
ValueTask<AuditReceipt> IAuditWriter.WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken)
string? IAuditWriter.WriterId                       // default interface member, default null
AuditWriterDurability IAuditWriter.Durability       // default interface member, default Unspecified
```

`WriteAsync` returns a `ValueTask<AuditReceipt>`. A writer that has its receipt at once returns `ValueTask.FromResult(receipt)`, which allocates no task. A caller awaits the value exactly once, and calls `AsTask()` once to keep it or to combine it with other work.

One event in, one receipt out. `WriterId` and `Durability` say who the writer is and what it can promise ([Describing the writer](#describing-the-writer)). Terms are in the [glossary](glossary-and-context.md).

## Building the receipt

- Construct it from the event: `new AuditReceipt(status, reason, writerId, entry)`. The receipt copies the scope, event ID, kind, operation ID, item ordinal, attempt ID and `ContentFingerprint`, so it binds only to an event with the same identity and fingerprint (a deliberately constructed collision of the 64-bit FNV-1a fingerprint is the one case it cannot exclude).
- The constructor rejects incoherent pairs. The [status and reason matrix](errors-and-outcomes.md#which-reasons-each-status-allows) is owned by the errors page. The rule behind it: FAILED means this append stored nothing, UNKNOWN means it may have.
- Use the memory writer's meanings for the reasons: `Retained` newly stored, `DuplicateRetry` an identical event already stored, `Cancelled` stopped before anything was dispatched, `Conflict` different content for a stored key, `EventTooLarge` over a size limit.
- Two more reasons are for writers with a bounded queue or real storage, always with FAILED: `Saturated` (the writer is at its admission limit, so nothing was built or touched) and `StorageUnavailable` (the file or connection failed before anything that could leave the event stored was sent). Use them only when you are certain nothing was stored. A failure after a write may have reached the storage is UNKNOWN.
- Claim COMMITTED only for the exact event you stored durably, after the storage layer confirmed it, and only when you report `Durable` ([next section](#describing-the-writer)).

## Describing the writer

Override `WriterId` and `Durability` so a host can reject your writer at configuration time ([Requiring durable evidence](durable-evidence.md#choosing-and-checking-the-authoritative-writer)).

- **`WriterId`** returns the identity you stamp on every receipt, the same string every time. A host compares it with the identity it configured.
- **`Durability`** returns the weakest level that is true, and `Durable` only if you may return COMMITTED. The levels and what each means are defined in [durable evidence](durable-evidence.md#choosing-and-checking-the-authoritative-writer).
- **The invariant `only-durable-writers-commit`** ([architecture and invariants](agents/architecture-and-invariants.md#only-durable-writers-commit)): a writer that does not report `Durable` never returns COMMITTED, so a writer that does return it reports `Durable`. A `Durable` writer returns COMMITTED only when it has established durability for that append, and ACCEPTED otherwise.
- **These members are claims, not proof.** A host still gates every action on `IsCommittedFor`.

Caveats of default interface members, verified by experiment ([roadmap R-1](agents/roadmap.md#r-1-iauditwriter-capability-members-writer-identity-and-durability-level)) and pinned by tests:

- A writer compiled against the one-method interface keeps working, and reports `null` and `Unspecified` through an `IAuditWriter` reference until you update it.
- The members are visible only through an `IAuditWriter` reference, not through your class type unless your class declares them. Test what your writer reports through an interface reference.
- A same-named member of a **different type** does not implement the interface member. The default silently stays in force (a public `int Durability` is ignored and the writer reports `Unspecified`). Use exactly `string? WriterId` and `AuditWriterDurability Durability`.
- A same-named member that already exists is not picked up until you recompile against the new interface, and then only when its name and type match.
- An explicit implementation must name the interface: `string? IAuditWriter.WriterId => ...`.
- Native AOT and mocking frameworks were not tested.

## Behaviour to implement

One writer of the package does not meet the first two points: [the log mirror](logging.md) keeps no key set, because it stores nothing, so it answers ACCEPTED to a repeat and to different content alike. That is acceptable only for a copy that no gate and no reader of evidence relies on.

- **Idempotency by (scope, event ID).** The same event again is not a second record. Decide that two events have the same content by comparing them with `Web3AuditEvent.Equals`, or by comparing the stored canonical record with the event's record. `ContentFingerprint` is only an index key or a quick reject: FNV-1a is not collision-resistant, so a matching fingerprint is never the proof of identical content.
- **Content conflict.** Different content for a stored key is FAILED with `Conflict`, never an overwrite.
- **Verify prior content before COMMITTED on an identical retry.** Read the stored record back and compare it with the event (`Equals`, or the canonical record) before answering COMMITTED / `DuplicateRetry`. A retry after an ambiguous failure may find a different record or nothing. The EF Core writer does this with one read on a fresh context, ordinally comparing the stored `record` text with that of the row it saved (the event's canonical record, unless an interceptor of the host's rewrote it: [known limits](ef-writer.md#known-limits)), and answers `Failed` / `Conflict` for a different record and UNKNOWN for an absent one ([the rule](ef-writer.md#the-one-resolution-rule)).
- **COMMITTED only when durability is established.** Check the settings that make a commit durable. Where you cannot, require the host to assert them explicitly, and say in your documentation that COMMITTED then rests on that assertion. A writer that reports `Durable` still answers ACCEPTED for a write whose durability it could not verify (the EF Core writer reads SQLite's `synchronous` and journal mode on its own connection, when `StrictDurabilityCheck` is set PostgreSQL's `synchronous_commit`, `fsync` and `full_page_writes` in the transaction that saves, and otherwise needs the host to assert it).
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

    // Describe the writer. The types must match the interface exactly (string? and AuditWriterDurability), or the
    // member silently falls back to the default. A writer that returns COMMITTED reports Durable, and no other level may.
    public string? WriterId => writerId;

    public AuditWriterDurability Durability => AuditWriterDurability.Durable;

    public ValueTask<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (cancellationToken.IsCancellationRequested)
        {
            // Nothing was dispatched, so this is a known failure, not UNKNOWN.
            return ValueTask.FromResult(new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled, writerId, entry));
        }

        lock (_gate)
        {
            if (_stored.TryGetValue((entry.Scope, entry.EventId), out Web3AuditEvent? existing))
            {
                // A durable writer reads the stored content back before it claims COMMITTED for a retry.
                return ValueTask.FromResult(existing.Equals(entry)
                    ? new AuditReceipt(AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry, writerId, entry)
                    : new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.Conflict, writerId, entry));
            }

            _stored.Add((entry.Scope, entry.EventId), entry);
            return ValueTask.FromResult(new AuditReceipt(AuditReceiptStatus.Committed, AuditReceiptReason.Retained, writerId, entry));
        }
    }
}
```

## What to test

The repository's tests show the shapes to reuse (see [the test project](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/main/test/EccentricWare.Web3.Auditing.Tests), folders `Writer/`, `Flows/` and `TestSupport/`). A checklist:

- A new event is stored and answered `Retained`. The same instance and an equal rebuilt event answer `DuplicateRetry` and add no record.
- A different event with the same scope and event ID is `Conflict` and the stored one is untouched. Distinct scopes with one event ID do not collide.
- A pre-cancelled token returns `Cancelled` and stores nothing.
- Receipts bind: `IsBoundTo` holds for the event and fails for the same key with different content, attempt, item, operation or kind.
- Concurrent producers (see `MemoryAuditWriterConcurrencyTests`): bounds and counters hold under contention, identical concurrent retries store one record, conflicting concurrent writes have one winner.
- A randomised differential test against a naive model (see `MemoryAuditWriterDifferentialTests`).
- An ambiguous failure returns UNKNOWN, and the retry resolves it by reading the stored record. A real storage layer cannot fail on demand, so inject the failure: `FaultInjector` in `TestSupport/` wraps the JSONL writer's file stream and fails a chosen write before, part way through or after its bytes (the writer has an internal seam for it; keep any seam of yours minimal and internal). For a database writer an EF Core interceptor needs no seam in the writer: `CommandScript` in `TestSupport/EfTestKit.cs` fails or blocks a command by its text, before or after it runs, which models a save that never ran, a row that landed with a lost acknowledgement and a cancellation after dispatch.
- Nothing retains a caller's span or array.
- The writer reports a non-null `WriterId` and a `Durability` other than `Unspecified` **through an `IAuditWriter` reference**, and its receipts carry that identity.
- If the writer reports `Durable`, add tests that COMMITTED appears only when durability is established, with the same battery run against it unverified (the EF tests do: `EfAuditWriterBatteryTests`). If the writer does not report `Durable`, a battery of outcomes (new, duplicate, conflict, oversize, pre-cancelled) never returns COMMITTED, and every receipt it returns satisfies `IsBoundTo` for the event just written (a receipt built from the stored event after a conflict does not). The repository does this for every writer it ships (see `OutcomeBattery` and `AuditWriterRegistry` in `TestSupport/`). A writer that owns files or other resources builds a fresh one per test with its cleanup in the registry entry (`WriterFixture`): the JSONL entry creates a temporary directory and deletes it when the fixture is disposed, even when the test fails.
- A host-style configuration check (`RequireDurableWriter` in [durable evidence](durable-evidence.md#choosing-and-checking-the-authoritative-writer)) accepts the writer only if it is meant to be durable.
