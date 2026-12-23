# Architecture and invariants

The design in one page, and the rules that must never break, each with its reason and the tests that hold it. User-facing behaviour is in [docs/README.md](../README.md). This page is about why the code is shaped as it is. Entry point: [agent-start-here.md](../../agent-start-here.md).

## Shape

```mermaid
flowchart LR
    H[Host: trusted scope, minted event ID] --> C[Web3AuditEvent constructor]
    C -- validates: allowlist, limits, kind rules --> E[Immutable event]
    E --> W[IAuditWriter.WriteAsync]
    W --> M[MemoryAuditWriter]
    M -- ACCEPTED or FAILED --> R[AuditReceipt bound to writer, scope, event ID]
    R --> G[Host gate: requires COMMITTED from the authoritative writer?]
```

- **Event.** A sealed class with get-only properties. All validation lives in the constructor and in `AuditFieldRules`. There is no way to build an invalid event, so a writer never validates content.
- **Writer.** `IAuditWriter` has one method. `MemoryAuditWriter` is one lock, one `Queue<RetainedEntry>` (event plus cached encoded size) for order and one `HashSet<Web3AuditEvent>` with a comparer on scope and event ID for the key. Nothing else.
- **Receipt.** A sealed class: status, reason, writer ID, scope, event ID. Its public constructor exists so other writers (durable ones, later) can issue receipts. The memory writer uses an internal path that skips re-validating strings a validated event already holds.
- **Size.** `AuditEncodedSize` adds up the canonical encoded size in one pass. The writer calls it once per write, outside the lock, and stores the result with the event so eviction never re-measures.

## Why the retention model is "event object plus size"

The decision (see [decision-log](decision-log.md)) is to retain the immutable event plus its encoded size, rather than exact-sized encoded byte arrays. v3 offers byte arrays as one way to enforce a byte budget ("store exact-sized owned bytes if enforcing an encoded byte budget"). Retaining the object avoids serialising on every write and avoids a second copy, and the accounting figure stays exact because the size is calculated by the same canonical model a JSONL writer will use. The trade-off is that encoded size and managed memory diverge, which is documented prominently and measured ([performance](../performance.md)).

## Invariants

### 1. The memory writer never claims `COMMITTED`, and never `UNKNOWN`

Why: memory is volatile. A false `COMMITTED` would let a host dispatch an action with no durable evidence, which defeats the "required pre-action" route. `UNKNOWN` is reserved for ambiguity a durable writer can have; the memory writer is never ambiguous.
Held by: `EveryOutcomePath_NeverClaimsCommittedOrUnknown`, the concurrent mixed-traffic test, `MemoryAuditWriter_IsAnAuditWriter...`, the no-key flow tests. A mutation that returns `Committed` fails 8 tests.

### 2. Bounds hold at every instant and are enforced before eviction

Why: the memory budget is the point of the writer. An oversized event must not cost a valid entry, and a conflict or duplicate must not evict anything. The oversize check precedes the eviction loop; `MaxEventBytes <= MaxTotalBytes` is validated so the loop always terminates.
Held by: the exact count and byte boundary tests, `OversizedEvent_DoesNotEvictValidEntries`, `DuplicatesConflictsAndRejections_NeverEvict`, the concurrency tests that read bounds from other threads while producers run.

### 3. No borrowed memory

Why: v3: "No result, event, closure or asynchronous operation may retain a borrowed slice." The event constructor takes code lists as `ReadOnlySpan<string>` and copies them to `ImmutableArray<string>`, so it cannot keep a caller's array. Strings are immutable.
Held by: `MutatingTheInputArrays_AfterConstruction...`, `NoFieldOrProperty_CanHoldBorrowedMemoryOrMutableBuffers`, `EveryPublicInstanceMember_IsReadOnly`.

### 4. A client RPC ID is never the audit key

Why: a client can reuse or choose it. The key is scope plus a host-minted event ID. The event has no field for a client ID. Tests prove repeated client IDs produce distinct, non-colliding records.
Held by: `RepeatedClientRpcId...` tests in `Events/`, `Writer/` and `Flows/`.

### 5. No runtime package dependencies

Why: the package is a shared contract. It must not drag EF Core, DataTypes or logging into every consumer. DataTypes 2.1.0 is reported to pull EF Core in transitively; avoiding it avoids that.
Held by: `TheAssembly_ReferencesOnlyTheBaseClassLibrary`, and the restore check (`dotnet list package`).

### 6. Allowlist validation before retention

Why: v3 "Data handling": allowlist stable fields; no credentials, secrets, raw signed bytes, signatures, unrestricted bodies, URLs, untrusted error text or arbitrary dictionaries. The character allowlist excludes almost everything dangerous by construction. The hex-run and marker checks are a backstop.
Held by: the identifier and code rejection tests (control characters, format characters, whitespace, URLs, JSON, lone surrogates, combining marks, secrets, hex runs) and `RejectedValues_NeverAppearInTheExceptionMessage`.

### 7. Unknown codes are kept, invalid lists are rejected whole

Why: v3: "Never drop an unknown reason silently." Codes are validated ASCII strings, not enums, so a newer rule pack works without a library change. Truncating, deduplicating or filtering would hide a finding, so the constructor throws instead.
Held by: `UnknownCodes_AreKeptVerbatimAndInOrder`, `Lists_RejectDuplicatesAndNullElements...`, the exact count and length boundary tests.

### 8. Receipts bind to writer, scope and event ID

Why: v3: "A receipt from a mirror, another item or an old attempt cannot satisfy this check." `IsBoundTo` compares the issuing writer's identity, scope and event ID ordinally. It does not compare content, so a durable writer must reject conflicting content for a reused key itself. Anyone can create a receipt: the public constructor only rejects incoherent status and reason pairs, so a host must take receipts only from the writer instance it holds and compare `WriterId` with its configured identity.
Held by: `Receipt_IsBoundToItsWriterScopeAndEvent...`, the status and reason coherence tests in `AuditReceiptTests`, `ACommittedReceiptFromAMirrorOrForAnotherItem_DoesNotSatisfyTheGate`.

### 9. Eviction is counted and ends local deduplication

Why: losses must be visible, and the documentation must not overstate deduplication. The statistics are read under the same lock as writes, so `accepted - evicted == retained` holds for events and bytes at every read.
Held by: the counter tests, the sustained eviction test, the concurrency tests, `AfterEviction_...` tests that prove deduplication and conflict detection end at eviction.

### 10. Cancellation is a receipt

Why: a caller must be able to tell that nothing was stored without catching an exception. A pre-cancelled token returns `Failed` with reason `Cancelled`, retains nothing and does not change deduplication. A token cancelled after retention cannot unretain.
Held by: the cancellation tests.

### 11. `deps/` is not a build input

Why: v3 and the task specification forbid a cross-package reference and any local source. The sibling checkouts are for reading. No project, props or script mentions the folder, and the SDK's default globs only look under each project's own directory.
Held by: the restore and `-getItem:Compile` checks in [testing and measurement](testing-and-measurement.md), and the build logs.

### 12. No release inputs

Why: the first version is a human decision. There is no `Version`, `VersionPrefix`, tag, validation baseline or publishing workflow.

## Concurrency

One `Lock` guards the queue, the hash set and every counter. Measuring the encoded size and building the receipt happen outside it. The held section is a hash lookup, at most a few queue operations and counter updates. Readers (`GetRetainedEvents`, `GetStatistics`) take the same lock and copy. Do not add a second lock or lock-free reads without a measured reason and tests that run readers beside writers.

## The encoded-size model

Defined in [the model page](../encoded-size-model.md). The code is `AuditEncodedSize`; an independent naive encoder in `test/.../TestSupport/ReferenceEncoder.cs` builds the actual text, and tests compare the two over fixed cases and 2,000 random events. The two share no name table, so agreement is evidence. If you change one, change both and the page, and raise `CurrentSchemaVersion` if existing records would change.

## Complexity and allocation

Append is O(fields) for the size pass plus O(1) expected for the lookup and eviction. At steady state an append allocates one `AuditReceipt` and one completed `Task<AuditReceipt>` (120 bytes). Retention and eviction allocate nothing once the queue and hash set have grown to their working size. Construction of an event is more expensive than an append and is outside the writer.
