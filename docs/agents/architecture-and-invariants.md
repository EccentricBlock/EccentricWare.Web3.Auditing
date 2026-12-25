# Architecture and invariants

The design in one page, and the one list of rules that must never break, each with its reason and what holds it. The entry document ([agent-start-here.md](../../agent-start-here.md)) refers to these invariants by name. User-facing behaviour is in [docs/README.md](../README.md).

## Shape

```mermaid
flowchart LR
    H[Host: trusted scope, minted event ID] --> C[Web3AuditEvent constructor]
    C -- copies lists, then validates: allowlist, NFC, limits, kind rules --> E[Immutable event, size and fingerprint cached on first use]
    E --> W[IAuditWriter.WriteAsync]
    W --> J[JsonlAuditWriter, the default]
    W --> F[EfAuditWriter over a host IDbContextFactory]
    W --> M[MemoryAuditWriter]
    J -- ACCEPTED, FAILED or UNKNOWN, never COMMITTED --> R[AuditReceipt: writer ID plus the event's identity and fingerprint]
    F -- COMMITTED only when durability is verified, else ACCEPTED, FAILED or UNKNOWN --> R
    M -- ACCEPTED or FAILED --> R
    R --> G[Host gate: receipt.IsCommittedFor authoritative writer ID and event]
```

- **Event.** A sealed class with get-only properties. All validation lives in the constructor and in `AuditFieldRules`. There is no way to build an invalid event, so a writer never validates content. The code lists are copied first and the private copy is validated and exposed.
- **Size and fingerprint.** `AuditEncodedSize.Measure` walks the canonical record once, counting bytes and folding them into FNV-1a 64 as it goes, with no allocation. The event caches both lazily (a benign race of identical values).
- **Writer.** `IAuditWriter` has one required method and two default members, `WriterId` and `Durability`, that describe the writer (they default to `null` and `Unspecified`). `JsonlAuditWriter`, the default writer, implements both (`BestEffortPersistent`): one `Lock`, one line buffer allocated at construction, one open file stream, a bounded queue of recent keys and a dictionary from each key to its event and the name of the file that holds its line, an `Interlocked` admission counter and a lock file held for its lifetime. `EfAuditWriter<TContext>` implements both too (`Durable`): a counter for admission, a `SemaphoreSlim` for the running writes, a fresh context from the host's factory for every write and one resolution read after an uncertain save; it holds no database state, no queue and no thread. No queue of writes, no timer, no `Task.Run`. `MemoryAuditWriter` implements both too (`Volatile`). It is one `Lock`, one `Queue<RetainedEntry>` (event plus cached size) for order and one `HashSet<Web3AuditEvent>` with a comparer on scope and event ID for the key. Nothing else.
- **Canonical encoder.** `AuditCanonicalEncoder` (internal) writes the canonical record into a caller's span. It mirrors `AuditEncodedSize.Measure`, member by member, and is what the writers that store the record use: the JSONL writer writes each line with it, and the EF writer fills the `record` column with it. It is a second implementation of one model, held to the first and to the independent `ReferenceEncoder` by tests.
- **Receipt.** A sealed class: status, reason, writer ID and a copy of the event's scope, event ID, kind, operation ID, item ordinal, attempt ID and fingerprint. The public constructor takes the event and validates; the memory writer uses an internal path that skips re-validating its own identity.

## Why the retention model is "event object plus size"

Decided by the maintainer ([decision log](decision-log.md)): retain the immutable event plus its encoded size, not exact-sized encoded byte arrays. That avoids serialising on every write and a second copy, and the accounting figure stays exact because the size comes from the same canonical model a JSONL writer will use. The cost is that encoded size and managed memory diverge, which the user documentation states and [performance](../performance.md) measures.

## Invariants

Each invariant has a name that other documents use. "Held by" names the tests, or says plainly where the hold is a check or a review.

### only-durable-writers-commit

A writer whose `Durability` is not `Durable` never returns COMMITTED. The memory writer (`Volatile`) and a file writer (`BestEffortPersistent`) never do. The EF Core writer (`Durable`) does, only when it has verified durability ([`ef-commits-only-with-verified-durability`](#ef-commits-only-with-verified-durability)). A `Durable` writer returns COMMITTED only when it has established durability for that append, and ACCEPTED otherwise. `Unspecified` (an old one-method writer) is not `Durable`, so such a writer must not return COMMITTED either, and a host rejects it for a durable route. Why: the level is what a host reads at configuration time to reject a writer, so a writer that commits while reporting less would defeat the check; and a lower-level writer that committed would let a host dispatch on evidence that was never made durable. The capability is a claim, so the gate on an action stays `IsCommittedFor`.
Held by: `OnlyDurableWritersCommit_NoRegisteredWriterThatIsNotDurable_EverReturnsCommitted`, which runs the reusable `OutcomeBattery` (new, duplicate, conflict, eviction, pre-cancelled, oversize) against every writer in `AuditWriterRegistry` that is not `Durable` (the memory writer and the JSONL writer, whose entry uses small files and a small quota so the battery also rotates and deletes; the EF writer is `Durable`, so it is skipped here and `EfAuditWriterBatteryTests` runs the same battery against it, verified and unverified); `NoOutcome_OfAnyKindOfWrite_IsEverCommitted_OrIncoherent` (JSONL, including UNKNOWN and refused writes); `EveryConcreteWriterInTheAssembly_HasAnEntryInTheRegistry` (reflection: a new writer type missing from the registry fails the suite); `EveryRegisteredWriter_ReportsANonNullWriterIdAndADurabilityOtherThanUnspecified_ThroughTheInterface`; the old-style implementer, same-named-member and interface-map tests (the default-member caveats); and `PublicSurfaceTests` (one abstract method, two default members, pinned enum values). A `Durable` writer's own tests must show it returns COMMITTED only when durability is established. A new writer adds one entry to `AuditWriterRegistry` and is covered. Self-checks that the battery can fail: `TheInvariantTest_CatchesAWriterThatReportsANonDurableLevelAndReturnsCommitted`.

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

One JSONL writer owns a directory (an exclusive lock on `.audit.lock`, taken at construction, held until `Dispose`, released if construction fails), and the writer never modifies, truncates or repairs bytes that exist: each instance starts a new file, a failed write abandons its file, and an incomplete tail found at start is counted and reported as degraded but left exactly as it is. The only file the writer deletes other than by age or quota is its own abandoned file that holds no byte. Why: a second writer would interleave lines, and an evidence file that is rewritten is not evidence. Known gap: two writers on one directory with the lock bypassed delete each other's live files, because each spares only its own current file.
Held by: `ASecondWriterOnTheSameDirectory_FailsWithAnIOException_WhileTheFirstIsAlive`, `TheOwnershipLasts_UntilDispose_...`, `AWriterThatFailsToStartAfterTakingTheLock_ReleasesIt`, `AnIncompleteTail_IsNeverModified_...` and `AWriterAlwaysStartsANewFile_...` (hashes of the directory before and after), `Dispose_NeverModifiesTheFiles`, `APartialWrite_LeavesAnIncompleteLineAtTheEndOfAClosedFile_...`, `APartialLineInAFreshFile_IsKept_SoTheTornTailIsNotHidden_AndIsReportedAtTheNextStart` and, for the known gap, `RetentionDeletesAFileAnotherWriterHoldsOpen_BecauseItSparesOnlyItsOwnCurrentFile`. The lock holding **across processes** was observed by hand on Linux (and `DOTNET_SYSTEM_IO_DISABLEFILELOCKING=1` turns it off), not by an automated test. The Windows behaviour was not tested.

### jsonl-ambiguity-is-unknown

The JSONL writer answers ACCEPTED / `Retained` only after the line was written and flushed to the operating system, FAILED / `StorageUnavailable` only when no byte was written (the next file could not be opened), and UNKNOWN for **every** failure during or after the write call, which also sets degraded, abandons the file (removing it only when it holds no byte on disk) and keeps the key out of the window. It never answers COMMITTED. Why: FAILED must mean this append stored nothing, and a failed `Write` or `Flush` says nothing about what reached the file.
Held by: `JsonlAuditWriterFailureTests` (a write that throws before any byte, part way, after the whole line, and a flush that fails, each UNKNOWN with the file abandoned and a retry writing the event again; an unopenable file and a removed directory giving StorageUnavailable with nothing created), `TheLineIsReadableWhileTheWriterHoldsTheFile_AfterTheReceiptIsAccepted` (flushed before ACCEPTED) and the registry battery. `JsonlAuditWriterPersistentFailureTests` (a persistent failure leaves no empty file per attempt, a file with a whole or a partial line is kept, an empty file that cannot be deleted is counted, and the retention pass is not run again after an empty abandoned file). The write failures are injected through an internal seam (`FaultInjector`), because a real file system cannot fail a write on demand.

### jsonl-admission-before-work

The JSONL writer checks its admission counter before it builds a line, takes the lock or touches a file, waiting is bounded by `MaxWaitingWrites`, cancellation is honoured before the write starts, and a write is synchronous: no queue of writes, no timer, no `Task.Run`, no thread or parallel work. Why: a lock with unlimited waiters retains every blocked request, and a refused write must not cost a file or corrupt the shared line buffer.
Held by: `BeyondMaxWaitingWrites_AWriteIsFailedAsSaturated_BeforeAnythingIsBuiltOrTouched`, `ARefusedWrite_NeverTouchesTheLineBuffer_SoTheWriteInProgressIsWrittenIntact`, `WithNoWaitingPlaces_...`, `OnceTheHeldWriteFinishes_...`, `ATokenCancelledWhileTheCallWaits_...`, `ACallWaitingForTheLock_WhenTheWriterIsDisposed_...` (a waiter gets `ObjectDisposedException` and releases its admission), `WriteAsync_ReturnsAnAlreadyCompletedTask_...`, `MaxWaitingWrites_OfIntMaxValue_Works_...`, the two concurrent-producer tests, `JsonlAuditWriter_HasNoTimerThreadTaskOrQueueOfPendingWrites` (a scan of the field types, which cannot see a method body) and `TheJsonlAndMemoryWriters_NeverStartATaskThreadTimerOrParallelWork_InAnyMethodLambdaOrStateMachine` (an IL scan of every method, nested type, lambda and state machine of `JsonlAuditWriter` and `MemoryAuditWriter` for `Task.Run`, `StartNew`, threads, the thread pool, `Parallel`, timers and `TimeProvider.CreateTimer`, with a negative control that scans deliberately wrong code). The scan does not follow a call into another type or see reflection by name. That the writer is not given a queue later is held by review.

### jsonl-retention-is-counted-and-bounded

At every rotation that runs a pass (one that follows a removed empty abandoned file does not) the JSONL writer deletes closed files older than `MaxFileAge` and then the oldest closed files until the closed files plus `MaxFileBytes` fit in `MaxTotalBytes`, so the audit files stay within the quota provided every deletion succeeds (a failed deletion stops the pass, and files left by an earlier run exceed the quota until the first pass has run). Oldest is by the file-name timestamp, then by the suffix as a number, and a suffix is never reused within a timestamp. The current file is never deleted. Every deletion is counted (files and bytes, separately for age and quota), and a failed deletion is counted, sets degraded and never fails the append. The quota pass stops at the first failure so a newer file is not deleted while an older one remains. Why: retention deletes evidence, so it must be bounded, ordered and never silent.
Held by: `JsonlAuditWriterRotationTests` (exact size boundaries, the quota after every write, oldest first, a quota of one file, files from earlier runs, the age boundary with a manual clock, rotation only, the current file, names that are not the writer's, failed deletions and an unlistable directory), `JsonlAuditWriterFileOrderAndOverflowTests` (the quota at the top of the 64-bit range, a restart at the same timestamp, a seven-digit suffix, `UnauthorizedAccessException` from a deletion) and the retention-bound test `OnceTheQuotaHasStartedDeleting_TheBytesOnDisk_NeverFallBelowTheQuotaMinusTwoFiles`. The `jsonl-rotation` scenario in the benchmark project also lists the directory after every one of 200,000 writes and counts any write after which the bytes on disk exceed the quota (none did in six runs on 24 December 2026, the largest total seen being 261,232 bytes against a quota of 262,144); it is a measurement program, not a test.

### jsonl-dedup-is-bounded

The JSONL writer recognises an identical retry and rejects conflicting content only for the last `RecentKeyWindow` keys it wrote and only while the file that holds the key's line has not been deleted (retention forgets the keys of a file it deletes, so a retry of an event whose only copy was deleted is a new write), compares events and never fingerprints alone, and adds a key only after its line was written. Outside the window and after a restart the file can hold duplicates, which a reader collapses by scope and event ID. Why: remembering every key would be unbounded memory, and a key remembered before the write would turn a failed write into a false duplicate.
Held by: `JsonlAuditWriterOutcomeTests` (duplicate and conflict inside the window, the window ending, a conflict outside it, a restart), `AFailureAfterTheWholeLineWasWritten_IsStillUnknown_AndARetryWritesItAgainInTheNextFile` and `JsonlAuditWriterRetentionWindowTests` (a retry after a quota deletion and after an age expiry, a conflict from a deleted key, a key kept when its deletion failed, the window's order after a drop, a randomised run that never returns `DuplicateRetry` for a line that is on no file, and that a duplicate does not refresh the window).

### runtime-dependencies-are-the-two-approved-ef-packages

Formerly `no-runtime-dependencies`, renamed because its meaning changed: the maintainer's decision for the second increment made EF Core a hard runtime dependency of the one package. The shipping project has exactly two runtime package dependencies, `Microsoft.EntityFrameworkCore` and `Microsoft.EntityFrameworkCore.Relational`, as minimum versions (10.0.15) with no upper bound, pinned centrally, and nothing else beyond the base class library. The Sqlite and PostgreSQL providers and Testcontainers are test and benchmark pins, and the shipping assembly never references a provider. Why: the dependency set is a maintainer decision, a provider package in the shipping project would tie every consumer to one database, and an extra package would reach every consumer, including one that only uses the memory or JSONL writer.
Held by: `TheAssembly_ReferencesOnlyTheBaseClassLibraryAndTheTwoApprovedEfCorePackages`, `TheShippingProject_HasExactlyTheTwoApprovedRuntimeDependencies_AndThePrivateAnalyser`, `CentralPackagePins_AreTheOnlyPackageVersionElements_AndTheyAreTheApprovedOnes`, `TheResolvedPackageGraph_GivesTheNuspecExactlyTheTwoEfPackages_AsMinimumVersionsWithNoUpperBound` (reads the restore's assets file, so it does not depend on the checkout path), `TheResolvedPackageGraph_ContainsNoProviderAndNoDesignTimePackage_ForTheShippingProject`, `TheShippingAssembly_DoesNotReferenceTheSqliteProviderOrAnyOtherProvider`, `TheSqliteProviderIsATestAndBenchmarkDependencyOnly`, `ThePostgresProviderAndTestcontainers_AreTestAndBenchmarkDependenciesOnly`, and the restore and `dotnet list package` check. A new package still needs the maintainer's approval first.

### ef-types-stay-in-their-namespace

No type outside `EccentricWare.Web3.Auditing.EntityFrameworkCore` refers to an EF Core type, public or internal, through a base type, an interface, a field, a property, a method signature, a generic argument, an attribute, a local variable, a catch clause or any type, method or field the IL uses. Why: the EF code can then move to its own package without touching the rest, which the maintainer kept as a cheap option.
Held by: `NoTypeOutsideTheEfNamespace_ReferencesAnEfCoreType_PublicOrInternal` (a metadata and IL scan over every non-EF type, including internal and compiler-generated ones) and `TheScan_FlagsEveryKindOfEfReference_AndNothingElse` (a canary for each kind, so the scan is known to be able to fail). Limit: the scan reads each type's own metadata and IL one level; it does not follow a call into another method, and does not see a reference made through reflection by name.

### ef-commits-only-with-verified-durability

`EfAuditWriter<TContext>` reports `Durable` as a capability and returns COMMITTED only when durability is established for that write: for SQLite, `PRAGMA synchronous` is 2 or 3, `PRAGMA journal_mode` is `delete`, `truncate`, `persist` or `wal`, and `PRAGMA database_list` shows the main database as a file, all **on the connection the save uses** (`memory`, `off` and any unrecognised journal mode give ACCEPTED); for any other provider, only when `AssertDurableCommit` is set. Otherwise ACCEPTED. The host's assertion cannot override a SQLite check. The same rule applies to an identical retry (COMMITTED / `DuplicateRetry`). Why: this is the writer that can open a durable gate, so a claim it cannot back would let a host dispatch on evidence that is not durable. The writer cannot check the file system, a network file system or the disk's write cache. This is the EF half of `only-durable-writers-commit`, which skips `Durable` writers in the registry battery.
Held by: `OnASqliteFile_TheSynchronousSettingDecidesBetweenCommittedAndAccepted` (OFF, NORMAL, FULL, EXTRA), `TheSynchronousSetting_IsReadOnTheConnectionTheWriterSavesWith`, `EfAuditWriterJournalModeTests` (`AnUnsafeJournalMode_WithSynchronousFull_IsAcceptedNotCommitted_AndTheRowIsStored` for MEMORY and OFF, `EachSafeJournalMode_WithSynchronousFull_IsCommitted` for DELETE, TRUNCATE, PERSIST and WAL, `ASafeJournalMode_WithSynchronousBelowFull_IsStillAccepted`, `TheJournalMode_IsReadOnTheConnectionTheWriterSavesWith`, `OnlyTheFourJournalModesThatKeepARecoverableJournalCount_CaseInsensitively_AndAnythingElseDoesNot`, `AJournalModeThatIsNotText_IsNotCrashSafe` and `AFileCreatedByEnsureCreated_StartsInWalMode_WhichIsOneOfTheSafeModes`), the documentation test `TheEfDurabilityTable_NamesExactlyTheJournalModesTheWriterTreatsAsCrashSafe`, `AnInMemorySqliteDatabase_IsNeverCommitted_EvenWhenTheHostAssertsDurability`, `ForSqlite_TheHostAssertionCannotOverrideTheVerifiedSettings`, `AProviderOtherThanSqlite_IsAcceptedUnlessTheHostAssertsDurability`, `AProviderOtherThanSqlite_AssertedDurable_DoesNotLookAtSqliteSettings`, the unverified retry tests, and `EfAuditWriterBatteryTests` (the shared battery against the EF writer with durability verified and unverified, so no unverified configuration returns COMMITTED), and `WriterBackedFlowTests` (a synthetic host that gates on `IsCommittedFor` is dispatched only on a verified-durable receipt, and an unverified `synchronous=NORMAL` setting, an UNKNOWN receipt and an injected failure all withhold). The other-provider branch is tested against the real SQLite provider presented under another name: it proves the branch, not any other database.

### ef-uncertain-save-resolves-once

Any exception from `SaveChangesAsync` is settled by **one** read of the stored record for the key, on a fresh context from the factory, with its own `ResolutionTimeout` token and never the caller's, projecting only `record`: an equal record is `DuplicateRetry` (COMMITTED or ACCEPTED as above), a different one is FAILED / `Conflict`, no row or a failed read is UNKNOWN (a missing audit table fails the save and the read, so it is UNKNOWN on every write, not a loud error), and an absent row is never FAILED. Records are compared in process, ordinally, never fingerprints alone. There is no provider-specific key-violation detection. Why: a timeout or a lost acknowledgement may follow a commit, so FAILED for an absent row would be a false "nothing stored", and a retry must not report a conflict as a duplicate.
Held by: `EfAuditWriterResolutionTests` (a row that landed with a lost acknowledgement, a conflicting row, an absent row, a failed read, a factory that cannot create the read context, a hanging read bounded by its own timeout, cancellation after dispatch resolved by a caller-independent read, the projection and exactly one read, the timeouts applied) `AMissingAuditTable_IsUnknownOnEveryWrite_BecauseTheResolutionReadFailsToo_NotALoudError` and `ASameFingerprintDifferentRecord_IsAConflict_BecauseRecordsAreComparedNeverFingerprintsAlone`. The failures are injected with EF Core interceptors, which need no seam in the writer.

### ef-admission-before-the-database

The EF writer checks cancellation, size and an admission counter before it creates a context or touches the database; waiting is bounded by `MaxWaitingWrites` and `MaxConcurrentWrites` (default 1, because SQLite is a serial writer); a refused write is FAILED / `Saturated` having created no context; a failure before the save is FAILED / `StorageUnavailable` (`Cancelled` if the token was cancelled), never UNKNOWN; and there is no `Task.Run`, queue or timer. Why: a writer with unlimited waiters retains every blocked request, and FAILED must mean this append stored nothing.
Held by: `EfAuditWriterConcurrencyTests` (saturation without touching the factory, no waiting places, exactly the admitted count, `MaxConcurrentWrites` honoured and reached, cancellation while waiting, many concurrent writers on one file, the same event written twice at once, a bounded lock wait), the pre-dispatch tests in `EfAuditWriterReceiptTests`, and `TheEfCode_NeverCreatesAMigratesOrDeletesASchema_AndNeverStartsATaskOrThread` (an IL scan for `Task.Run`, `StartNew`, the thread pool and threads). That no queue is added later is held by review.

### ef-independent-of-the-callers-transaction

The EF writer never joins the caller's transaction and never owns the schema: an ambient `Transaction.Current` throws `InvalidOperationException` before anything else, a factory context that already has a transaction is disposed and rejected, a model without `Web3AuditRecord` is rejected, and the package never calls `EnsureCreated`, `Migrate` or `EnsureDeleted`, nor defines a `DbContext`. Misconfigurations are loud and store nothing, so they are exceptions and not receipts. The ambient-transaction check throws synchronously from `WriteAsync`; the others throw inside the write and reach the caller through the returned task. A failure to dispose a context never changes a receipt and never escapes. Why: a rollback must not discard the evidence that a decision was made, and a silent `StorageUnavailable` would hide a configuration error.
Held by: `AnAmbientTransaction_Throws_BeforeAnythingElse_...`, `AnAmbientTransaction_IsRejectedWhenItReachesTheWriterThroughAnAwait`, `OutsideAScopeOrInsideASuppressedOne_TheWriteWorks_...`, `AContextThatAlreadyHasATransaction_IsDisposedAndRejected_...`, `AContextWhoseModelLacksTheAuditEntity_IsRejectedLoudly_...`, `AContextWithNoProviderConfigured_ThrowsInvalidOperationThroughTheReturnedTask_NotAReceipt`, `ThePackage_DefinesNoDbContext_...` and the IL scan above. For disposal: `AContextThatFailsToDispose_AfterASuccessfulSave_DoesNotChangeTheReceiptOrEscape`, `ContextsThatFailToDispose_OnTheSavePathAndTheResolutionPath_DoNotChangeAnIdenticalRetrysReceipt` and `ContextsThatFailToDispose_DoNotChangeAConflictReceipt`. The in-memory provider case (a provider without transaction support) is not tested: that provider package is not referenced.

### ef-row-is-the-canonical-record

The row's `record` column is the canonical record exactly as `AuditCanonicalEncoder` produces it, the other columns repeat identity and filters from the same event, and `StageWeb3Audit` only tracks the row (no save, no receipt, no per-event limit). The table is `web3_audit_events` with the key (`scope`, `event_id`) and one reconstruction index, portable scalar types only, and no time index. Why: identity is decided on the record, a host writes provider migrations from the documented schema, and staging must never look like evidence.
Held by: `EfModelTests` (table, key, index, columns, types, lengths, no provider-specific annotation, the SQLite DDL, the record against the independent `ReferenceEncoder` for 300 random, the largest and the smallest events, the fingerprint as 16 lower-case hex characters, staging tracks one row and saves nothing, an outer rollback discards it), `TheStoredRow_HasEveryColumnFilledFromTheEvent_AndTheRecordTextExactly` and the documentation test that compares the schema table in the EF page with the model.

### stored-record-parsed-only-if-canonical

The internal parser of stored records returns an event only when the canonical encoder reproduces the stored bytes exactly, builds it only through the public constructor, and never throws for stored data. Why: stored text is untrusted, and anyone who can update a row can change it. Nothing calls the parser yet: a read path is to use it.
Held by: `RandomDamage_NeverThrows_AndOnlyACanonicalRecordIsEverParsed`, `ANonCanonicalSpelling_IsCorrupt`, `EveryTruncationOfARecord_IsCorrupt`, `AValueTheConstructorRejects_IsCorrupt_AndNothingIsThrown` and `Parsing_AllocatesNoMoreThanBuildingTheEventFromNewStrings`.

### ef-trim-and-aot-position

`IsAotCompatible` stays on with warnings as errors. The three EF entry points (the writer constructor, `AddWeb3Auditing`, `StageWeb3Audit`) carry `RequiresUnreferencedCode` and `RequiresDynamicCode`, no other member of the assembly does, and the writer's type parameter carries the member annotations that `IDbContextFactory<TContext>` requires. Why: EF Core is not trim or Native AOT safe, and the memory and JSONL writers keep the claim. The Roslyn analysers are silent about the EF code, so a manual Native AOT publish is the evidence ([compatibility](../compatibility-and-versioning.md#trimming-and-native-aot)).
Held by: `TheEfEntryPoints_CarryBothTrimAndAotAnnotations_AndNoOtherMemberOfTheAssemblyDoes`, `NoNonEfPublicTypeIsAnnotated_SoTheMemoryAndJsonlWritersKeepTheAotClaim`, `TheEfWritersTypeParameter_DeclaresWhatTheContextFactoryRequires`, `TheShippingProject_KeepsIsAotCompatibleOn_WithWarningsAsErrors`. The publish checks are manual (roadmap R-11).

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

One version input only: `<Version>0.1.0</Version>` in `Directory.Build.props`. No `VersionPrefix`, `VersionSuffix`, tag-derived input or package validation baseline. The only workflow that publishes is `release.yml`, on a published GitHub release: it reads the version from the props file, fails when the release tag differs from it and sets no version of its own. Why: the version, tags and publication are the maintainer's gate, and a second version input could silently change what is packed.
Held by: `BuildInputTests` (exactly one `<Version>`, in `Directory.Build.props`, equal to 0.1.0; no other version, baseline, tag-derived or validation input) and `WorkflowTests` (no tag trigger; the version read from the props file with no override in either workflow; the publish job's `if` exactly `github.event_name == 'release' && needs.gates.outputs.version != ''`, so it is reachable only from a release event whose gates produced a version; and the "Resolve version" step run under `bash` against a fake `dotnet`: a tag that is not the props version (an optional leading `v` aside) fails with no `release-version` output, and tag text is never run as a command). `WorkflowTests` does not run the workflows on GitHub. Refraining from tags, pushes and releases is held by review.

## Concurrency

The JSONL writer is a second design with the same rule: one `Lock` guards its file, its line buffer, its window and almost every counter, and the I/O happens inside it, so a write blocks while an earlier one finishes. Admission is a compare-and-swap on a counter of writes in progress, outside the lock, and the two counters for writes refused before the lock (`SaturatedWrites`, `CancelledWrites`) are incremented with `Interlocked`, so `GetStatistics` (which takes the lock) can lag on those by the writes in progress. The key lookup and the oversize check run inside the lock, in the memory writer's order. Do not add a queue, a timer or a second lock without a measured requirement.

The EF Core writer shares no state between writes except the admission counter and the semaphore: every write uses a fresh context from the host's factory, so nothing in the writer is guarded by a lock and no context is used by two threads. Admission is a compare-and-swap on a counter of writes in progress (`MaxConcurrentWrites` plus `MaxWaitingWrites`), checked before any context is created; the running writes are limited by a `SemaphoreSlim` that a waiting write enters with its token. On SQLite a command executes synchronously on the calling thread (the provider runs async calls synchronously), so a write waiting for a database lock blocks its thread for up to `CommandTimeout`; the writer starts no thread and calls no `Task.Run` to hide that. Do not add a queue, a background writer or a retry loop without a measured requirement and the maintainer's decision.

The memory writer: one `Lock` guards the queue, the hash set and every counter. Reading the cached size and building the receipt happen outside it (the first size pass for an event also runs outside the lock). The held section is a hash lookup, at most a few queue operations and counter updates. Readers (`GetRetainedEvents`, `GetStatistics`) take the same lock and copy. Throughput falls from one thread to eight ([performance](../performance.md)). Do not add a second lock or lock-free reads without a measured requirement and tests that run readers beside writers.

## The encoded-size model

Defined in [the model page](../encoded-size-model.md). The code is `AuditEncodedSize` (size and fingerprint) and `AuditCanonicalEncoder` (the bytes). An independent naive encoder in `test/EccentricWare.Web3.Auditing.Tests/TestSupport/ReferenceEncoder.cs` builds the actual text. If you change one, change all three, the page and the schema version.

## Complexity and allocation

The JSONL writer builds each line into one byte array allocated at construction (the largest possible record, or `MaxEventBytes` if smaller, plus one), so building a line allocates nothing. A whole write, and rotation under a small quota, were measured on one virtual machine; the figures and their limits are in [performance](../performance.md#the-jsonl-and-ef-core-writers).

The memory writer: an append of an event whose size is already computed is a hash lookup, a few queue operations and counter updates. A first write pays one pass over the canonical bytes. At steady state an append allocates one `AuditReceipt` and nothing else: the `ValueTask` it returns allocates no task (`AnAppend_AllocatesItsReceiptAndNothingElse_AtASteadyState`; 80 B as [measured](../performance.md#allocation-since-valuetask)). Retention and eviction allocate nothing once the queue and hash set have grown to their working size.
