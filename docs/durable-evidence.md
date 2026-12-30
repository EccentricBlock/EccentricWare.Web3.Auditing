# Requiring durable evidence

Some routes must not act unless the audit record is durable. This page is for the host that makes that decision. The JSONL file writer (the default), the memory writer and the log mirror cannot satisfy such a route, and the package is built so that none of them ever appears to. The EF Core writer is the one writer in this package that can, and only for a write whose durability it has established: by checking the settings or, where it makes no check (PostgreSQL by default, and any provider other than SQLite and PostgreSQL), on the host's assertion (see [what is available today](#what-is-available-today)). It cannot check the file system or the disk's write cache. Terms are in the [glossary](glossary-and-context.md).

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

Where `authoritativeWriterId` comes from: it is the identity you configured for the writer instance you hold. For a `MemoryAuditWriter` it is the `WriterId` property (generated per instance, or set through the options). For a durable writer it is that writer's own configured identity. Read it from your own configuration, never from a receipt. The writer's `WriterId` member lets you check at start-up that the writer you hold reports the identity you configured ([below](#choosing-and-checking-the-authoritative-writer)).

`IsBoundTo` alone is not enough: it ignores the status. A durable writer must itself reject conflicting content for a reused key and read stored content back before it claims COMMITTED for an identical retry ([Implementing a writer](implementing-a-writer.md)).

## Choosing and checking the authoritative writer

`IAuditWriter` can describe itself through two members: `WriterId` (the identity it stamps on its receipts, or `null`) and `Durability` (what it says it can promise). They are default interface members, so a writer written before they existed reports `null` and `Unspecified` until it is updated ([implementing a writer](implementing-a-writer.md#describing-the-writer)). The levels, in `AuditWriterDurability`:

| Level | Value | Meaning | May return COMMITTED |
| --- | ---: | --- | --- |
| `Unspecified` | 0 | The writer does not say. Every older one-method writer reports this. | Not by this rule: it is not `Durable`. |
| `Volatile` | 1 | In process memory only, or handed to a pipeline whose persistence the writer cannot see: nothing is promised to survive the process (`MemoryAuditWriter`, [`LogMirrorAuditWriter`](logging.md)). | No |
| `BestEffortPersistent` | 2 | Survives the process exiting when the operating system flushes, but the writer does not establish durable commit. For file evidence on routes that accept best effort (`JsonlAuditWriter`). | No |
| `Durable` | 3 | May return COMMITTED, and does so only for an append whose durability it has established: by checking the settings or, where it makes no check, on the host's assertion; otherwise it answers ACCEPTED (`EfAuditWriter<TContext>`). | Yes, when durability is established |

The invariant `only-durable-writers-commit` ([architecture and invariants](agents/architecture-and-invariants.md#only-durable-writers-commit)) is the rule behind the last column: a writer that does not report `Durable` never returns COMMITTED. A writer that returns COMMITTED while reporting a lower level breaks it.

The host does three things for a route that requires durable evidence:

1. **Configure the authoritative writer identity explicitly.** The host holds one writer instance for each such route, and the writer ID it expects on that writer's receipts. Give each writer a unique identity: two writers with the same ID bind each other's receipts.
2. **Reject an unsuitable writer at configuration time.** Ask the writer through the interface, and refuse to start, or to enable the route, instead of finding out on a request:

<!-- sample: require-durable-writer -->
```csharp
public static void RequireDurableWriter(IAuditWriter writer, string configuredWriterId)
{
    // Run once when the route is configured, so a wrong writer stops the host from starting instead of surprising a request.
    // The members describe the writer. They do not prove anything: a writer can report any level, so MayDispatch below
    // (receipt.IsCommittedFor) stays the gate on every action.
    if (writer.Durability != AuditWriterDurability.Durable)
    {
        // Unspecified (an older writer), Volatile (memory) and BestEffortPersistent (a file) can never satisfy this route.
        throw new InvalidOperationException($"A route that requires durable evidence cannot use a writer that reports {writer.Durability}.");
    }

    if (!string.Equals(writer.WriterId, configuredWriterId, StringComparison.Ordinal))
    {
        throw new InvalidOperationException("The writer does not report the identity configured for this route.");
    }
}
```

3. **Check every receipt** from the instance you hold with `IsCommittedFor`, as in [the rule](#the-rule).

**The gate stays `IsCommittedFor`.** The members are a guard against misconfiguration, not proof. A writer can report any identity or level, a receipt can be created by any code in the process ([Concepts](concepts.md#receipts-are-only-as-trustworthy-as-their-source)), and a `Durable` writer still answers ACCEPTED when it could not establish durability for an append. Passing the configuration check never replaces the check on each receipt.

### What is available today

- `JsonlAuditWriter` reports `BestEffortPersistent`: file evidence for routes that accept best effort ([JSONL writer](jsonl-writer.md)). It returns ACCEPTED once a line is written and flushed to the operating system, never COMMITTED, because it does not call `fsync` or verify anything about the disk. It is persistent evidence, not durable evidence, and **it is never a durable route**: a receipt from it never passes `IsCommittedFor`, and a host that configures it for a route that requires durable evidence is rejected by the check above. The memory and JSONL writers **cannot** return COMMITTED; the EF Core writer can, under the conditions below.
- **`EfAuditWriter<TContext>` reports `Durable`** ([EF Core writer](ef-writer.md)). `Durable` is a capability: the writer cannot know its provider without creating a context, so it reports the level it can reach and decides each write. **It returns COMMITTED only when durability is established**:
  - **SQLite:** a save succeeded, `PRAGMA synchronous` is 2 (`FULL`) or 3 (`EXTRA`) on the connection the save used, the journal mode is `DELETE`, `TRUNCATE`, `PERSIST` or `WAL`, the main database is a file, and the audit table is in that database. With a `DELETE` journal, SQLite's default mode, `synchronous` must be `EXTRA` ([how a host gets there](ef-writer.md#getting-committed-on-a-database-in-delete-mode)). Any of these gives ACCEPTED, and no option overrides it: an in-memory database, a `synchronous` setting of `OFF` or `NORMAL`, a journal mode of `MEMORY` or `OFF`, a `DELETE` journal with `synchronous` `FULL`, or an audit table that is only in an attached database or is shadowed by a `TEMP` table or view. These are the settings the writer can read. It cannot check the file system or the disk's write cache.
  - **PostgreSQL with `EfAuditWriterOptions.StrictDurabilityCheck`:** a save succeeded and, read in the transaction that saved it, `synchronous_commit` was `on`, `local`, `remote_write` or `remote_apply`, and `fsync` and `full_page_writes` were `on`. Anything else gives ACCEPTED, and `AssertDurableCommit` is ignored. **The option is off by default**, and a durable route on PostgreSQL turns it on unless it accepts the host's word instead. This is durability on the one server written to: it says nothing about a standby or a failover, about hardware that does not flush what it reports flushed, or about a setting changed after the read, for example by a trigger of the host's ([what the check does not say](ef-writer.md#the-postgresql-check)).
  - **Any other provider, and PostgreSQL without that option:** only when the host sets `EfAuditWriterOptions.AssertDurableCommit`, which says the host has verified the provider's durable commit settings. The writer cannot check them. Otherwise it returns ACCEPTED.
  - An identical retry after a save that failed or reported no row written is COMMITTED / `DuplicateRetry` only after one read found a stored record equal to the record of the row that this write saved (the event's canonical record, unless code of the host's rewrote it), and only when durability is established as above. The checks are of the connection that made this attempt, not of the one that stored the row ([known limits](ef-writer.md#known-limits)).
  - SQLite and PostgreSQL 18 are tested ([EF Core writer: PostgreSQL](ef-writer.md#postgresql)). On every provider, a host's interceptor that suppresses the save and reports rows written, or deletes the row after it, leaves no row and a successful receipt: the writer does not detect it (a save that reports no row written is resolved by that read instead, from version 0.2.0). Nor does it detect an interceptor that rewrites the row, a transaction begun in plain SQL and left open, or an enlistment made on the ADO.NET connection, the last two of which the strict PostgreSQL check refuses ([known limits](ef-writer.md#known-limits)).
  A host therefore configures an `EfAuditWriter<TContext>` for a durable route, checks `Durability` and `WriterId` at start-up with the configuration check above, **and still checks every receipt with `IsCommittedFor`**: an ACCEPTED receipt from this writer is not durable evidence, and an action that needs it is withheld. A writer from another package can also satisfy a route if it reports `Durable` and returns COMMITTED only when it has established durability.
- `MemoryAuditWriter` reports `Volatile`. It never returns COMMITTED, so a route that requires durable evidence and holds only a memory writer **withholds** the action. The check above makes that visible when the host starts.

## Combining the JSONL and EF Core writers

A host can keep a best-effort JSONL copy of its evidence next to a durable EF Core record, by writing each event to both. `WriterSwitchingTests` runs these rules against the real writers.

1. **Make one writer authoritative.** The EF Core writer is the only one that can be. Keep its configured identity (`authoritativeWriterId`) in your own configuration, as in [the rule](#the-rule).
2. **Gate on the authoritative receipt only.** The route proceeds only when `receipt.IsCommittedFor(authoritativeWriterId, entry)` is true for the EF Core receipt. The JSONL receipt is ACCEPTED at best and carries another `WriterId`, so it never opens the gate, and it cannot stand in for an EF Core receipt that is FAILED, UNKNOWN or ACCEPTED. The synthetic host checks each receipt against the identity it was configured with, so a COMMITTED receipt issued under any other identity leaves the action withheld (`EfWriter_AMirrorsCommittedReceipt_DoesNotOpenTheGate`).
3. **Idempotency is per writer.** Each writer recognises only a retry of an event it stored itself, so the same event object sent to both is stored once in each. Keep the one event object and retry each write with it. Send a rebuilt event and each writer answers `Conflict` on its own (the JSONL writer only while the key is inside its recent-key window).
4. **Which receipt counts.** For the action: the EF Core receipt. The JSONL receipt says only that a copy was handed to the operating system. A failed mirror write does not change the EF Core receipt, and what it means for the route is the host's decision.

Moving from one writer to the other is a different case: see [Switching writers](concepts.md#switching-writers).

## Testing a gate: obtaining a COMMITTED receipt

A test cannot get a COMMITTED receipt from the JSONL or memory writer. Run the [EF Core writer](ef-writer.md) on a SQLite file for a real one, or build one with a test-only fake durable writer that constructs the receipt from the event. It reports `Durable` and its identity, so it also passes the configuration check above:

<!-- sample: fake-durable-writer -->
```csharp
// A test-only stand-in for a durable writer, so a gate test can obtain a COMMITTED receipt.
// It reports Durable and its identity, so it also passes the configuration check.
public sealed class FakeDurableWriter(string writerId) : IAuditWriter
{
    public string? WriterId => writerId;

    public AuditWriterDurability Durability => AuditWriterDurability.Durable;

    public ValueTask<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken) =>
        ValueTask.FromResult(new AuditReceipt(AuditReceiptStatus.Committed, AuditReceiptReason.Retained, writerId, entry));
}
```

The repository's own tests use this pattern (`StubDurableWriter` in [SyntheticHost.cs](https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/main/test/EccentricWare.Web3.Auditing.Tests/Flows/SyntheticHost.cs)) together with a mirror writer, a writer that acknowledges the wrong event and a failing writer, to show that only the authoritative writer's receipt for the exact event opens the gate. `WriterBackedFlowTests` runs the same synthetic host over the EF Core writer on a real SQLite file and over the JSONL writer: a matching approval is dispatched exactly once on a COMMITTED receipt, a denied or unknown decision stays withheld, an injected audit failure withholds the action, an UNKNOWN receipt withholds it and the retry of the same event resolves as COMMITTED / `DuplicateRetry`, and a JSONL receipt, being ACCEPTED, never opens a gate that requires COMMITTED.

## Denied, incomplete and withheld decisions

A decision that is `Deny`, `Unknown` or incomplete stays withheld even if the audit write fails. Audit failure never turns a refusal into an allowance. Record the evidence gap through a separate health signal.

## Recording a late withholding

When the decision is `Allow` but the host then withholds because the receipt does not qualify, do not rewrite the decision. Append a separate `Outcome` event linked to it, with `ObservedOutcome.NotDispatched` and a gap code such as `AUDIT_NOT_COMMITTED`. The decision stays what policy said and the outcome says what the host did. The no-key flow tests (`NoKeyFlowTests` and `WriterBackedFlowTests`, synthetic inputs, no keys) exercise this for a matching approval on a best-effort route, a finite amount mismatch, and a matching approval withheld because the writer available (memory, or JSONL) can only answer ACCEPTED. If the writer is down you cannot record the late withholding. The withholding still holds, and the gap is a health signal.

An UNKNOWN receipt withholds the action too, because the event may or may not be stored. Keep the decision event and send the same object again. A retry cannot create a second row: the table holds one row for the key, so the EF Core writer stores the record (`Retained`) or finds the identical one (`DuplicateRetry`), and the retry resolves once the database answers. The host may act only on a COMMITTED receipt from the retry (`IsCommittedFor`): the retry can still be ACCEPTED if durability is not verified, or UNKNOWN again if the database still does not answer, and the action stays withheld in both cases. Give the outcome events of the retry their own event IDs: an earlier late-withholding outcome already owns its ID, and a different outcome under it is a conflict.

## What this package does not do for you

- It does not know your routes or decide which require durable evidence.
- It does not bound the number of callers waiting for a durable writer. Admit work before you build events and before you wait: a semaphore with unlimited waiters still retains requests.
- It does not make the EF Core writer durable by itself: that depends on the database settings (SQLite `synchronous` and journal mode, PostgreSQL `synchronous_commit`, `fsync` and `full_page_writes` when `StrictDurabilityCheck` is set, or the host's assertion otherwise) and on a file system that keeps its promises. The JSONL writer is not durable ([what is available today](#what-is-available-today)).
- It does not make a decision single-use. Atomic single-use ownership of an attempt belongs to the enforcing host.
- It does not prove tamper evidence.
