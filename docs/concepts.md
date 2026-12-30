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

`IAuditWriter.WriteAsync` returns one `AuditReceipt` per append, as a `ValueTask<AuditReceipt>` that the caller awaits exactly once (`AsTask()` to keep or combine it). The receipt carries a status, a reason, the writer ID and a copy of the identity and fingerprint of the event it is for.

| Status | Meaning | Returned by |
| --- | --- | --- |
| COMMITTED | The exact event is committed to a store by an authoritative writer that had established that the commit is durable: it checked the settings that make it so or, where it makes no check, took the host's assertion (`AssertDurableCommit`). It is a claim bounded by what the writer can check, not proof that the bytes are on the disk. | A durable writer only: `EfAuditWriter<TContext>`, and only when its durability checks pass or, where it makes none, the host asserts durability. `MemoryAuditWriter`, `JsonlAuditWriter` and `LogMirrorAuditWriter` never return it. |
| ACCEPTED | The event is stored or handed on, but not verified durable: a volatile or best-effort destination holds it, a durable writer stored it and could not verify durability, or the log mirror handed it to a pipeline it cannot see. Not durable evidence. | `JsonlAuditWriter`, once the line is written and flushed to the operating system, and on an identical retry. `EfAuditWriter<TContext>`, when the row is stored but durability could not be verified. `MemoryAuditWriter`, on retention and on an identical retry. `LogMirrorAuditWriter`, when the logger call returned, **which says nothing about whether anything was stored**. |
| FAILED | **This append stored nothing.** A copy from an earlier append can still be retained: a pre-cancelled retry of a retained event is FAILED while the original stays. | `JsonlAuditWriter` and `EfAuditWriter<TContext>`, on cancellation, conflict and oversize, on a full admission limit and on storage that failed before anything that could leave the event stored was sent. `MemoryAuditWriter`, on cancellation, conflict and oversize only. `LogMirrorAuditWriter`, on cancellation and when its log level is disabled. |
| UNKNOWN | The result is ambiguous: the event may or may not be stored. For a database it is a save that failed, or reported no row written, and that one read could not settle (a timeout, a lost acknowledgement); for a file it is a write that failed during or after the call (the line may be complete, partial or absent). This is also `default(AuditReceiptStatus)`, so an unset status never reads as success. | `JsonlAuditWriter`, on a failure during or after the write, and `EfAuditWriter<TContext>`, when a save failed, or reported no row written, and one read could not find the row. `LogMirrorAuditWriter`, when the logger threw. `MemoryAuditWriter` never returns it. |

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

A writer can describe itself through `IAuditWriter.WriterId` (the identity on its receipts, or `null`) and `IAuditWriter.Durability` (what it says it can promise). The four levels, and which may return COMMITTED, are defined once in [Requiring durable evidence](durable-evidence.md#choosing-and-checking-the-authoritative-writer). Only a writer that reports `Durable` returns COMMITTED (the invariant `only-durable-writers-commit`). The members let a host reject an unsuitable writer when it starts. They are claims, not proof, so the gate on an action stays `IsCommittedFor`.

## What the JSONL writer can and cannot claim

It can claim that it wrote the line and flushed it to the operating system (ACCEPTED), that it stored nothing (FAILED, including `Saturated` and `StorageUnavailable`), or that it cannot tell (UNKNOWN, after a failure during or after the write). It cannot claim durability: it does not call `fsync`, it does not check the disk and a deduplication window of recent keys is its only memory, so it reports `BestEffortPersistent` and never returns COMMITTED. Its evidence survives the process exiting, and an operating-system crash or power loss can still lose it. It suits routes that accept best-effort evidence and it never satisfies a route that requires durable evidence. Details: [JSONL writer](jsonl-writer.md).

## What the EF Core writer can and cannot claim

It can claim COMMITTED when a save succeeded **and** durability is established for that write: it has checked, on every write, the settings that make that commit durable or, where it makes no check, the host has asserted it (`AssertDurableCommit`). The check for SQLite is: `PRAGMA synchronous` is 2 (FULL) or 3 (EXTRA) on the connection it saved with, the journal mode is DELETE, TRUNCATE, PERSIST or WAL (MEMORY and OFF give ACCEPTED), the main database is a file, and the audit table is in that database, not an attached one and not shadowed by a TEMP table or view; with a DELETE journal only EXTRA counts. For PostgreSQL with `StrictDurabilityCheck` (opt-in, off by default) it is: `synchronous_commit` other than `off` and `fsync` and `full_page_writes` on, read in the transaction that saves, which is a claim about that one server and no replica. For any other provider, and for PostgreSQL without that option, it is only the host's assertion (`AssertDurableCommit`), which the writer does not check. It claims ACCEPTED when the row is stored but durability is not verified, FAILED when this append stored nothing, and UNKNOWN when a save or its commit failed, or the save reported no row written, and one read of the stored row could not settle it. It reports `Durable` as a capability, not as a promise about one write, so a host still gates every action on `IsCommittedFor`. It cannot check the file system, a network file system or the disk's write cache, so a checked COMMITTED means the settings were right, not that the bytes reached the platter, and an asserted one rests on the host's word. It cannot claim durability it did not verify: an in-memory SQLite database, a `synchronous` setting of OFF or NORMAL, a journal mode of MEMORY or OFF, a DELETE journal with `synchronous` FULL, an audit table outside the SQLite main database, with the strict check a PostgreSQL server or session that is not set to flush each commit, and without a check any provider without the assertion give ACCEPTED. A host's interceptor that suppresses the save and reports rows written, or deletes the row after it, leaves no row and a successful receipt, on every provider ([known limits](ef-writer.md#known-limits)). SQLite and PostgreSQL 18 are tested. Details: [EF Core writer](ef-writer.md).

## What the memory writer can and cannot claim

It can claim that it retained the event now, or that it recognised an identical event it already holds. It cannot claim durability: the data lives in process memory and can be lost to eviction, process exit or a crash. So it reports `Volatile` and returns ACCEPTED or FAILED, never COMMITTED or UNKNOWN. Its failures are `Cancelled`, `Conflict` and `EventTooLarge` only. It suits tests, local inspection and routes that explicitly accept best-effort evidence, and it never satisfies a route that requires durable evidence ([Requiring durable evidence](durable-evidence.md)). Eviction is counted, never silent, and an earlier ACCEPTED receipt does not promise that the event is still retained.

## What the log mirror can and cannot claim

It can claim that the logger call returned (ACCEPTED), that nothing was handed over (FAILED, for a cancelled token or a disabled log level) or that it cannot tell (UNKNOWN, when the logger threw). **Its ACCEPTED does not mean that the event is stored**: the logging pipeline can filter, sample, buffer or drop it. So it reports `Volatile`, never returns COMMITTED, and is a copy beside the writer that holds the evidence, never in its place. It keeps no key set, so it never answers `DuplicateRetry` or `Conflict`. Details: [Logging](logging.md).

## Routes and what to expect

| Route | Writer | If the write does not succeed |
| --- | --- | --- |
| Local inspection | None, or memory | No effect on the request. |
| Explicit best effort | JSONL (evidence kept in files) or memory | Continue within the route's policy. Expose the losses and degraded health. Do not retry in a loop on the request thread. |
| Required pre-action | A writer that reports `Durable` and returns COMMITTED (the EF Core writer, on a database it verified, or the host asserted, to be durable) | Withhold the action and alert independently. A memory writer is not enough. |
| Denied or incomplete | Any | Keep the action withheld even if audit fails. Surface the evidence gap through a separate health signal. |

The EF Core writer is the one writer in this package that reports `Durable` and can return COMMITTED, and only for a write whose durability checks pass or, where it makes no check, on the host's assertion ([EF Core writer](ef-writer.md#receipts)). The file writer (JSONL, `BestEffortPersistent`) is for best-effort routes: see the [JSONL writer](jsonl-writer.md), [Requiring durable evidence](durable-evidence.md) and [Implementing a writer](implementing-a-writer.md).

## Switching writers

The three writers that store events (memory, JSONL and EF Core) keep the same receipt contract, but they do not behave the same way. Check this section before you move a host from one writer to another, or run two side by side. `WriterSwitchingTests` runs each statement below against the real writers. The [log mirror](logging.md) stores nothing and is not one to move to.

**The order in which each writer looks at a write.** The first check that applies decides the receipt.

| Writer | Order |
| --- | --- |
| `MemoryAuditWriter` | Cancelled token, then the key (identical event, or a different one under the same key), then the size, then retention. It has no admission limit. |
| `JsonlAuditWriter` | Admission limit, then cancelled token, then the key in the recent-key window, then the size, then the file. |
| `EfAuditWriter<TContext>` | An ambient `TransactionScope` (an exception, before anything is returned), then cancelled token, then the size, then admission, then the database (the key is decided by the save and one read). |

**What that changes for the same call.**

| The call | `MemoryAuditWriter` | `JsonlAuditWriter` | `EfAuditWriter<TContext>` |
| --- | --- | --- | --- |
| An oversized event whose key was already written with different content | FAILED / `Conflict` | FAILED / `Conflict` | FAILED / `EventTooLarge` |
| A pre-cancelled token while the writer is saturated | FAILED / `Cancelled` (it is never saturated) | FAILED / `Saturated` | FAILED / `Cancelled` |
| A pre-cancelled retry of a stored event | FAILED / `Cancelled` | FAILED / `Cancelled` | FAILED / `Cancelled` |
| The same event twice | ACCEPTED / `DuplicateRetry`, until it is evicted | ACCEPTED / `DuplicateRetry`, only inside the recent-key window | COMMITTED or ACCEPTED / `DuplicateRetry`, found by one read of the table |
| A stored event | ACCEPTED | ACCEPTED | COMMITTED, or ACCEPTED when durability is neither verified nor asserted |
| An ambient `TransactionScope` | Not looked at | Not looked at | `InvalidOperationException` |

An oversized event with a key nobody wrote is FAILED / `EventTooLarge` in all three.

**What is not carried over.**

- **Deduplication state.** Each writer recognises only what it stored itself. An event that JSONL or memory holds is new to the EF writer, and the reverse. Sending one event to two writers is two independent stores, with two receipts.
- **Stored evidence.** There is no import path from JSONL files into the EF table: the package has no member that reads the files back into events or rows. Reading and collapsing the files is the host's work ([Reading the files](jsonl-writer.md#reading-the-files)), and so is any import. The old files stay as they are until retention deletes them.
- **Identity and receipts.** Each writer stamps its own `WriterId` (`jsonl:`, `ef:` or `memory:` plus a GUID unless you set one). A receipt binds only to the identity it was issued under, so a host that switches writer must also switch the identity it configured as authoritative. With distinct identities, a receipt from the old writer does not pass `IsCommittedFor` for the new one (two writers given the same identity would bind each other's receipts, which is why each needs its own).
- **Statuses.** The JSONL and memory writers answer ACCEPTED for a stored event. The EF writer answers COMMITTED when its checks pass, or on the host's assertion where it makes none, so host code that treated ACCEPTED as "stored" needs a decision for each of COMMITTED and ACCEPTED.
- **A host that mirrors one writer into another** needs one of them to be the authoritative writer for `IsCommittedFor`, and gates on its receipt only: see [Combining the JSONL and EF Core writers](durable-evidence.md#combining-the-jsonl-and-ef-core-writers).

## Scope, attempts and retries

The same event ID in two scopes is two different events. Two attempts of one operation need two event IDs and each carries its own `AttemptId`. Reusing an event ID for different content in the same scope is a conflict, not a new attempt. The retry rule is in [Memory writer](memory-writer.md#retrying-safely).

## Evidence references and gaps

`EvidenceReferences` names independently retained evidence (a captured request, a facts snapshot). If the evidence is not retained, record it first or say so with a gap code. `GapCodes` records missing or unavailable evidence and `FindingCodes` records what was found. Neither the event nor a writer checks that a parent or an evidence reference exists. For the check-state convention see [Event reference](event-reference.md#check-states).

## What is not guaranteed

One list, one line each. The page named in each bullet owns the detail.

- **COMMITTED is a checked or asserted claim, not proof of durability.** Where the EF writer makes no check, it rests on the host's `AssertDurableCommit`. Where it checks, it cannot check the file system, a network file system or the disk's write cache ([EF Core writer: known limits](ef-writer.md#known-limits)).
- **The JSONL writer does not call `fsync`.** ACCEPTED survives the process exiting, not a power loss ([JSONL writer: receipts](jsonl-writer.md#receipts)).
- **The memory writer loses data by design**, and eviction ends its deduplication ([Memory writer](memory-writer.md#eviction-ends-local-deduplication)).
- **The log mirror's ACCEPTED does not mean stored.** It means the event was handed to logging, whose persistence the writer cannot see ([Logging](logging.md)).
- **Exactly-once is not promised across a restart or past a window.** The JSONL writer reads only recent keys back after a restart, so its files can hold an event twice ([JSONL writer: deduplication and its limits](jsonl-writer.md#deduplication-and-its-limits)).
- **Nothing is carried between writers**: no shared deduplication, no import of JSONL files ([Switching writers](#switching-writers)).
- **SQLite and PostgreSQL 18 are tested** ([EF Core writer: PostgreSQL](ef-writer.md#postgresql)), and the writer verifies durability on SQLite, and on PostgreSQL only with `StrictDurabilityCheck`. Windows is untested ([JSONL writer: ownership](jsonl-writer.md#ownership)). EF Core versions other than 10.0.15 are unverified ([compatibility](compatibility-and-versioning.md#compatibility-with-the-other-packages)), and the EF types are not trim or Native AOT safe ([trimming and Native AOT](compatibility-and-versioning.md#trimming-and-native-aot)).
- **The JSONL directory lock is advisory**, so it does not stop a program that ignores it ([JSONL writer: ownership](jsonl-writer.md#ownership)).
- **There is no tamper evidence.** Anyone who can write to the directory or the table can change evidence, and the fingerprint is not a signature ([privacy and data handling](privacy-and-data-handling.md#the-jsonl-file), [receipts and trust](#receipts-are-only-as-trustworthy-as-their-source)).
- **A receipt is a claim bound to a writer identity.** Any code in the process can create one ([receipts and trust](#receipts-are-only-as-trustworthy-as-their-source)).
- **A read proves nothing about durability or order**, and a walk over pages is not a snapshot ([Reading the audit table](reads.md)). There is no read API for the JSONL files; the memory writer offers only a snapshot of what it retains (`GetRetainedEvents()`).
- **Retention deletes evidence.** The JSONL writer deletes files by age and quota, which is not secure erasure ([JSONL writer: rotation, quota and expiry](jsonl-writer.md#rotation-quota-and-expiry)). The EF writer deletes nothing.
- **The content checks are a typo guard, not a security control.** They miss encoded secrets, and letters of different scripts that look alike are not told apart ([privacy and data handling](privacy-and-data-handling.md#the-sensitive-input-backstop), [event reference: identifiers](event-reference.md#identifiers)).
- **A parent or an evidence reference is not checked to exist** ([event reference](event-reference.md#fields)).
- **The package does not decide which routes need durable evidence, or make a decision single-use** ([requiring durable evidence](durable-evidence.md#what-this-package-does-not-do-for-you)).
- **JSONL age expiry follows the clock, and several processes writing one SQLite file through the EF writer are untested** ([JSONL writer: known limits](jsonl-writer.md#known-limits), [EF Core writer: known limits](ef-writer.md#known-limits)).
- **The measured costs come from one shared machine** and are not a guarantee ([performance](performance.md#limits-of-these-measurements)).
