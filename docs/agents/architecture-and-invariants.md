# Architecture and invariants

The design in one page, and the one list of rules that must never break, each with its reason and what holds it. The entry document ([agent-start-here.md](../../agent-start-here.md)) refers to these invariants by name. User-facing behaviour is in [docs/README.md](../README.md).

## Shape

```mermaid
flowchart LR
    H[Host: trusted scope, minted event ID] --> C[Web3AuditEvent constructor]
    C -- copies lists, then validates: allowlist, NFC, limits, kind rules --> E[Immutable event, size and fingerprint cached on first use]
    E --> W[IAuditWriter.WriteAsync]
    W --> M[MemoryAuditWriter]
    W --> J[JsonlAuditWriter]
    M -- ACCEPTED or FAILED --> R[AuditReceipt: writer ID plus the event's identity and fingerprint]
    J -- ACCEPTED, FAILED or UNKNOWN, never COMMITTED --> R
    R --> G[Host gate: receipt.IsCommittedFor authoritative writer ID and event]
```

- **Event.** A sealed class with get-only properties. All validation lives in the constructor and in `AuditFieldRules`. There is no way to build an invalid event, so a writer never validates content. The code lists are copied first and the private copy is validated and exposed.
- **Size and fingerprint.** `AuditEncodedSize.Measure` walks the canonical record once, counting bytes and folding them into FNV-1a 64 as it goes, with no allocation. The event caches both lazily (a benign race of identical values).
- **Writer.** `IAuditWriter` has one required method and two default members, `WriterId` and `Durability`, that describe the writer (they default to `null` and `Unspecified`). `MemoryAuditWriter` implements both (`Volatile`). It is one `Lock`, one `Queue<RetainedEntry>` (event plus cached size) for order and one `HashSet<Web3AuditEvent>` with a comparer on scope and event ID for the key. Nothing else. `JsonlAuditWriter` implements both too (`BestEffortPersistent`): one `Lock`, one line buffer allocated at construction, one open file stream, a bounded queue and hash set of recent keys, an `Interlocked` admission counter and a lock file held for its lifetime. No queue of writes, no timer, no `Task.Run`.
- **Canonical encoder.** `AuditCanonicalEncoder` (internal) writes the canonical record into a caller's span. It mirrors `AuditEncodedSize.Measure`, member by member, and is what the writers that store the record use: the JSONL writer writes each line with it, and the EF writer (a later unit of this increment) will. It is a second implementation of one model, held to the first and to the independent `ReferenceEncoder` by tests.
- **Receipt.** A sealed class: status, reason, writer ID and a copy of the event's scope, event ID, kind, operation ID, item ordinal, attempt ID and fingerprint. The public constructor takes the event and validates; the memory writer uses an internal path that skips re-validating its own identity.

## Why the retention model is "event object plus size"

Decided by the maintainer ([decision log](decision-log.md)): retain the immutable event plus its encoded size, not exact-sized encoded byte arrays. That avoids serialising on every write and a second copy, and the accounting figure stays exact because the size comes from the same canonical model a JSONL writer will use. The cost is that encoded size and managed memory diverge, which the user documentation states and [performance](../performance.md) measures.

## Invariants

Each invariant has a name that other documents use. "Held by" names the tests, or says plainly where the hold is a check or a review.

### only-durable-writers-commit

A writer whose `Durability` is not `Durable` never returns COMMITTED. The memory writer (`Volatile`) and a file writer (`BestEffortPersistent`) never do. A `Durable` writer returns COMMITTED only when it has established durability for that append, and ACCEPTED otherwise. `Unspecified` (an old one-method writer) is not `Durable`, so such a writer must not return COMMITTED either, and a host rejects it for a durable route. Why: the level is what a host reads at configuration time to reject a writer, so a writer that commits while reporting less would defeat the check; and a lower-level writer that committed would let a host dispatch on evidence that was never made durable. The capability is a claim, so the gate on an action stays `IsCommittedFor`.
Held by: `OnlyDurableWritersCommit_NoRegisteredWriterThatIsNotDurable_EverReturnsCommitted`, which runs the reusable `OutcomeBattery` (new, duplicate, conflict, eviction, pre-cancelled, oversize) against every writer in `AuditWriterRegistry` that is not `Durable` (the memory writer and the JSONL writer, whose entry uses small files and a small quota so the battery also rotates and deletes); `NoOutcome_OfAnyKindOfWrite_IsEverCommitted_OrIncoherent` (JSONL, including UNKNOWN and refused writes); `EveryConcreteWriterInTheAssembly_HasAnEntryInTheRegistry` (reflection: a new writer type missing from the registry fails the suite); `EveryRegisteredWriter_ReportsANonNullWriterIdAndADurabilityOtherThanUnspecified_ThroughTheInterface`; the old-style implementer, same-named-member and interface-map tests (the default-member caveats); and `PublicSurfaceTests` (one abstract method, two default members, pinned enum values). A `Durable` writer's own tests must show it returns COMMITTED only when durability is established. A new writer adds one entry to `AuditWriterRegistry` and is covered. Self-checks that the battery can fail: `TheInvariantTest_CatchesAWriterThatReportsANonDurableLevelAndReturnsCommitted`.

### memory-writer-never-claims-committed

The memory writer returns ACCEPTED or FAILED, never COMMITTED and never UNKNOWN. Why: memory is volatile, and a false COMMITTED would let a host dispatch with no durable evidence.
Held by: `EveryReceiptTheMemoryWriterIssues_IsAcceptedOrFailed_AndCoherent`, `EveryOutcomePath_NeverClaimsCommittedOrUnknown`, the differential test, the concurrent mixed-traffic test and the no-key flow tests.

### bounds-before-eviction

The count and byte limits hold at every instant, the oversize check precedes the eviction loop, and an oversized event, a duplicate, a conflict or a cancelled write never evicts. `MaxEventBytes <= MaxTotalBytes` is validated so the loop terminates. Why: the memory budget is the point of the writer, and a rejected event must not cost a valid entry.
Held by: the exact count and byte boundary tests, `OversizedEvent_DoesNotEvictValidEntries`, `DuplicatesConflictsAndRejections_NeverEvict`, the differential test (including `MaxEventBytes == MaxTotalBytes == 128`) and the concurrency tests that read bounds while producers run.

### no-borrowed-memory

No `Span`, `Memory`, `ReadOnlySequence` or caller array reaches an event, a receipt or a writer, and caller memory is read exactly once. The code lists arrive as spans, are copied into a private array first, and only that copy is validated and kept. Why: a check-then-copy over the caller's span let another thread change an element between the two, which put an unvalidated string into an event (found in review and reproduced).
Held by: `Web3AuditEventRaceTests` (a flipping thread; on the old code it failed three runs out of three, with about a fifth to two fifths of the events built in 1.5 seconds holding a bad string), `ChangingTheCallersArraysSpansAndLists_AfterConstruction_LeavesTheEventUnchanged`, `NoFieldOrProperty_CanHoldBorrowedMemoryOrMutableBuffers` and `EveryPublicInstanceMember_IsReadOnly`. Strings are immutable, so they are not a risk.

### client-rpc-id-never-the-key

The key is scope plus a host-minted event ID and the event has no client RPC ID field. Why: a client can reuse or choose it.
Held by: the `RepeatedClientRpcId...` tests in `Events/`, `Writer/` and `Flows/`.

### jsonl-line-is-the-canonical-record

Each line the JSONL writer writes is the canonical record of the event followed by one `\n`: the bytes `AuditCanonicalEncoder` produces (so the length without the newline is the cached size and the FNV-1a of the line is the fingerprint), UTF-8, no byte order mark, valid JSON, in write order. Why: the file is the evidence, and a reader, a fingerprint check or another implementation must be able to reproduce it byte for byte.
Held by: `JsonlAuditWriterFormatTests` (fixed events, every variant and enum value, the largest valid events, non-ASCII events, random multibyte events and a long run: each file equals the concatenation of the independent `ReferenceEncoder` record and a newline, each line parses with `System.Text.Json`, its length is the cached size and its FNV-1a the fingerprint; the non-ASCII ones skip under invariant globalization) and `AuditCanonicalEncoderTests`.

### jsonl-one-owner-and-append-only

One JSONL writer owns a directory (an exclusive lock on `.audit.lock`, taken at construction, held until `Dispose`, released if construction fails), and the writer never modifies, truncates or repairs bytes that exist: each instance starts a new file, a failed write abandons its file, and an incomplete tail found at start is counted and reported as degraded but left exactly as it is. Why: a second writer would interleave lines, and an evidence file that is rewritten is not evidence.
Held by: `ASecondWriterOnTheSameDirectory_FailsWithAnIOException_WhileTheFirstIsAlive`, `TheOwnershipLasts_UntilDispose_...`, `AWriterThatFailsToStartAfterTakingTheLock_ReleasesIt`, `AnIncompleteTail_IsNeverModified_...` and `AWriterAlwaysStartsANewFile_...` (hashes of the directory before and after), `Dispose_NeverModifiesTheFiles`, `APartialWrite_LeavesAnIncompleteLineAtTheEndOfAClosedFile_...`. The lock holding **across processes** was observed by hand on Linux (and `DOTNET_SYSTEM_IO_DISABLEFILELOCKING=1` turns it off), not by an automated test. The Windows behaviour was not tested.

### jsonl-ambiguity-is-unknown

The JSONL writer answers ACCEPTED / `Retained` only after the line was written and flushed to the operating system, FAILED / `StorageUnavailable` only when no byte was written (the next file could not be opened), and UNKNOWN for **every** failure during or after the write call, which also sets degraded, abandons the file and keeps the key out of the window. It never answers COMMITTED. Why: FAILED must mean this append stored nothing, and a failed `Write` or `Flush` says nothing about what reached the file.
Held by: `JsonlAuditWriterFailureTests` (a write that throws before any byte, part way, after the whole line, and a flush that fails, each UNKNOWN with the file abandoned and a retry writing the event again; an unopenable file and a removed directory giving StorageUnavailable with nothing created), `TheLineIsReadableWhileTheWriterHoldsTheFile_AfterTheReceiptIsAccepted` (flushed before ACCEPTED) and the registry battery. The write failures are injected through an internal seam (`FaultInjector`), because a real file system cannot fail a write on demand.

### jsonl-admission-before-work

The JSONL writer checks its admission counter before it builds a line, takes the lock or touches a file, waiting is bounded by `MaxWaitingWrites`, cancellation is honoured before the write starts, and a write is synchronous: no queue of writes, no timer, no `Task.Run`. Why: a lock with unlimited waiters retains every blocked request, and a refused write must not cost a file or corrupt the shared line buffer.
Held by: `BeyondMaxWaitingWrites_AWriteIsFailedAsSaturated_BeforeAnythingIsBuiltOrTouched`, `ARefusedWrite_NeverTouchesTheLineBuffer_SoTheWriteInProgressIsWrittenIntact`, `WithNoWaitingPlaces_...`, `OnceTheHeldWriteFinishes_...`, `ATokenCancelledWhileTheCallWaits_...`, `ACallWaitingForTheLock_WhenTheWriterIsDisposed_...` (a waiter gets `ObjectDisposedException` and releases its admission), `WriteAsync_ReturnsAnAlreadyCompletedTask_...`, `MaxWaitingWrites_OfIntMaxValue_Works_...`, the two concurrent-producer tests and `JsonlAuditWriter_HasNoTimerThreadTaskOrQueueOfPendingWrites`. That the writer is not given a queue later is held by review.

### jsonl-retention-is-counted-and-bounded

At every rotation the JSONL writer deletes closed files older than `MaxFileAge` and then the oldest closed files until the closed files plus `MaxFileBytes` fit in `MaxTotalBytes`, so the audit files never exceed the quota. The current file is never deleted. Every deletion is counted (files and bytes, separately for age and quota), and a failed deletion is counted, sets degraded and never fails the append. The quota pass stops at the first failure so a newer file is not deleted while an older one remains. Why: retention deletes evidence, so it must be bounded, ordered and never silent.
Held by: `JsonlAuditWriterRotationTests` (exact size boundaries, the quota after every write, oldest first, a quota of one file, files from earlier runs, the age boundary with a manual clock, rotation only, the current file, names that are not the writer's, failed deletions and an unlistable directory).

### jsonl-dedup-is-bounded

The JSONL writer recognises an identical retry and rejects conflicting content only for the last `RecentKeyWindow` keys it wrote, compares events and never fingerprints alone, and adds a key only after its line was written. Outside the window and after a restart the file can hold duplicates, which a reader collapses by scope and event ID. Why: remembering every key would be unbounded memory, and a key remembered before the write would turn a failed write into a false duplicate.
Held by: `JsonlAuditWriterOutcomeTests` (duplicate and conflict inside the window, the window ending, a conflict outside it, a restart) and `AFailureAfterTheWholeLineWasWritten_IsStillUnknown_AndARetryWritesItAgainInTheNextFile`.

### no-runtime-dependencies

Only the .NET base class library at runtime. Why: the package is a shared contract and must not drag EF Core, DataTypes or logging into every consumer.
Held by: `TheAssembly_ReferencesOnlyTheBaseClassLibrary`, `TheShippingProject_HasNoRuntimePackageDependencyOtherThanThePrivateAnalyser` and the restore and `dotnet list package` check.

### allowlist-before-retention

Everything is validated by an allowlist when the event is built, before any writer sees it: identifiers (letters, decimal digits, `_ - . :`, NFC, 64 UTF-8 bytes), codes (ASCII, 48), the long-hex backstop (a single separator does not break a run), credential markers on identifiers and references only, and the kind rules. Rejection messages never echo the value. The checks are a typo guard, not a security control. Non-ASCII identifiers fail closed when the runtime cannot normalise (invariant globalization).
Held by: the identifier and code rejection tests, the false-positive corpus, the NFC and normalisation tests, the separator tests and `RejectedValues_NeverAppearInTheExceptionMessage_OnAnyRejectionPath`.

### unknown-codes-never-dropped

Codes are validated ASCII strings, not enums. An invalid list is rejected whole: nothing is truncated, deduplicated or filtered. Why: a dropped code hides a finding.
Held by: `UnknownCodes_AreKeptVerbatimAndInOrder`, `Lists_RejectDuplicatesAndNullElements...` and the boundary tests.

### receipts-bind-to-the-exact-event

A receipt copies the event's identity and `ContentFingerprint`. `IsBoundTo` compares the writer ID and all of it and ignores the status. `IsCommittedFor` adds `Status == Committed` and is what a durable-evidence gate uses. The public constructor rejects incoherent status and reason pairs. Anyone can create a receipt and two writers sharing an ID bind each other's receipts; the fingerprint is a mix-up guard, not tamper evidence. Hosts take receipts only from the writer they hold.
Held by: `AuditReceiptTests` (every status and reason pair, same-key events differing in each field, equal rebuilt events, the documented limits) and the no-key flow tests. The redundant field comparisons beside the fingerprint are defence against a fingerprint collision and are not individually killable by a test.

### eviction-counted-and-ends-dedup

Eviction is counted. Deduplication and conflict detection end at eviction. The counters balance (`AppendedEvents - EvictedEvents == RetainedEvents`, and for bytes) at every read because statistics are taken under the writer's lock.
Held by: the counter tests, the sustained eviction test, the differential test, the concurrency tests and the `AfterEviction_...` tests.

### cancellation-is-a-receipt

A pre-cancelled token returns FAILED / `Cancelled`, retains nothing and does not change deduplication. A token cancelled after retention cannot unretain.
Held by: the cancellation tests and the differential test.

### size-and-fingerprint-are-one-cached-pass

`GetCanonicalEncodedSize()` and `ContentFingerprint` come from one allocation-free pass, are cached, and equal an independent encoder's byte count and an independent FNV-1a over its bytes (with a pinned known-answer vector and 2,000 random multibyte events). The independent encoder uses a literal schema version, not the code under test.
Held by: `EncodedSizeTests`, `Web3AuditEventEqualityTests` (reflection-driven: a public property without a variant fails the suite).

### deps-is-not-a-build-input

No project, props or script references `deps/`, `docs/specs/` or another repository, and no project references anything but `src/`.
Held by: `BuildInputTests` (automated scan of build files) and the restore and `-getItem:Compile` checks in [testing and measurement](testing-and-measurement.md). That a dependency change goes to the dependency's own repository is held by review, not by a test.

### no-release-inputs

One version input only: `<Version>0.1.0</Version>` in `Directory.Build.props`. No `VersionPrefix`, `VersionSuffix`, tag-derived input, package validation baseline or tag-triggered or publishing workflow. Why: the version, tags and publication are the maintainer's gate, and a second version input could silently change what is packed.
Held by: `BuildInputTests` (exactly one `<Version>`, in `Directory.Build.props`, equal to 0.1.0; no other version, baseline, tag-derived or validation input; no tag-triggered or publishing workflow). Refraining from tags, pushes and releases is held by review.

## Concurrency

The JSONL writer is a second design with the same rule: one `Lock` guards its file, its line buffer, its window and almost every counter, and the I/O happens inside it, so a write blocks while an earlier one finishes. Admission is a compare-and-swap on a counter of writes in progress, outside the lock, and the two counters for writes refused before the lock (`SaturatedWrites`, `CancelledWrites`) are incremented with `Interlocked`, so `GetStatistics` (which takes the lock) can lag on those by the writes in progress. The key lookup and the oversize check run inside the lock, in the memory writer's order. Do not add a queue, a timer or a second lock without a measured requirement.

The memory writer: one `Lock` guards the queue, the hash set and every counter. Reading the cached size and building the receipt happen outside it (the first size pass for an event also runs outside the lock). The held section is a hash lookup, at most a few queue operations and counter updates. Readers (`GetRetainedEvents`, `GetStatistics`) take the same lock and copy. Throughput falls from one thread to eight ([performance](../performance.md)). Do not add a second lock or lock-free reads without a measured requirement and tests that run readers beside writers.

## The encoded-size model

Defined in [the model page](../encoded-size-model.md). The code is `AuditEncodedSize` (size and fingerprint) and `AuditCanonicalEncoder` (the bytes). An independent naive encoder in `test/EccentricWare.Web3.Auditing.Tests/TestSupport/ReferenceEncoder.cs` builds the actual text. If you change one, change all three, the page and the schema version.

## Complexity and allocation

The JSONL writer builds each line into one byte array allocated at construction (the largest possible record, or `MaxEventBytes` if smaller, plus one), so building a line allocates nothing. Nothing has been measured for a whole write, and no figure is claimed.

The memory writer: an append of an event whose size is already computed is a hash lookup, a few queue operations and counter updates. A first write pays one pass over the canonical bytes. At steady state an append allocates one `AuditReceipt` and one completed `Task<AuditReceipt>` (152 bytes). Retention and eviction allocate nothing once the queue and hash set have grown to their working size.
