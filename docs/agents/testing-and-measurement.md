# Testing and measurement

How to run, extend and trust the tests, and how to repeat the measurements. Entry point: [agent-start-here.md](../../agent-start-here.md). The invariants the tests hold are named in [architecture and invariants](architecture-and-invariants.md).

## Run

```text
dotnet restore EccentricWare.Web3.Auditing.slnx
dotnet build EccentricWare.Web3.Auditing.slnx -c Release --no-incremental
dotnet test EccentricWare.Web3.Auditing.slnx -c Release
dotnet test EccentricWare.Web3.Auditing.slnx -c Release --filter "FullyQualifiedName~Web3AuditEventRaceTests"
```

Warnings are errors. Check the build error count before trusting a test count. The suite takes a few seconds. Concurrency tests use real threads, a barrier with a timeout and a `[Timeout]` (the JSONL writer's tests start each concurrent call on a thread of its own, hold a write open through `FaultInjector.WriteGate` and always release it and await the threads in a `finally`), and spin their reader threads through `TestSupport/BackgroundReaders.cs`, which always stops and awaits the readers however the body ends (a failing producer cannot leave them burning CPU; `BackgroundReadersTests` proves it); the assembly is `DoNotParallelize`. To check for flakes run the full suite repeatedly. What was run, and by whom: in the first increment 20 consecutive full-suite runs passed. In the second increment the unit B worker ran the full suite four times in a row in the normal mode (after a Release `--no-incremental` build) and once under `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`, after the review fixes; the longer series of consecutive runs that the brief asks for was not run by that worker. Repeat after changing a concurrency path.

A filter takes `FullyQualifiedName~Fragment` (contains), for example a class name, a method name or a namespace such as `Documentation`. Combine with `|`.

## Layout

| Folder | What it covers |
| --- | --- |
| `Events/` | The internal canonical encoder against the independent encoder, the size and the fingerprint (`AuditCanonicalEncoderTests`); valid events of each kind; every identifier and code rule; control characters; the sensitive-input backstop and its false-positive corpus; NFC; exact UTF-8 byte boundaries with one- to four-byte characters; kind rules; time; immutability; reflection-driven equality; the encoded-size model and fingerprint against the independent encoder; the check-then-copy race test. |
| `Ef/` | The EF Core writer on real SQLite files (`EfModelTests`: the table, key, index, columns and staging; `EfAuditWriterReceiptTests`: COMMITTED only with verified durability, retries, conflicts, size, the order of the checks, ambient and context transactions, failures before the save; `EfAuditWriterResolutionTests`: the one resolution read and its branches, the timeouts, a lock held by another connection; `EfAuditWriterConcurrencyTests`: admission, saturation, cancellation while waiting, several writers on one file; `EfAuditWriterBatteryTests`: the shared outcome battery with durability verified and unverified; `EfAuditWriterOptionsTests`; `EfBoundaryTests`: no EF type outside the EF namespace, no provider in the shipping assembly, no `Task.Run` or `EnsureCreated`, the trim and AOT annotations). |
| `Writer/` | The JSONL writer (`JsonlAuditWriter*Tests`: format against the independent encoder, options, receipts and the dedup window, rotation, quota and expiry with a manual clock, incomplete tail, ownership and Unix permissions, injected write failures, admission, cancellation and concurrent producers). Receipts, binding and `IsCommittedFor` (`AuditReceiptTests`, including the status and reason matrix); the writer capability members and the invariant `only-durable-writers-commit` (`WriterCapabilityTests`); duplicates, conflicts, oversize; eviction by count and by bytes; exact boundaries; cancellation; counters; options validation; concurrent producers, retries, conflicts and mixed traffic; the randomised differential test against a naive model. |
| `Flows/` | The no-key flow with synthetic assessments. `SyntheticHost` is a test-local stand-in for the host gate, not a policy engine. `NoKeyFlowTests` runs it over the memory writer and test doubles. `WriterBackedFlowTests` runs the same host over the EF Core writer on a real SQLite file with verified durability (a matching approval is COMMITTED and dispatched exactly once; a denied and an unknown decision are withheld and audited; an injected save failure and an unavailable store withhold; an UNKNOWN receipt withholds and `SyntheticHost.RetryAsync` then resolves as COMMITTED / `DuplicateRetry` and dispatches once; unverified durability gives ACCEPTED and withholds; a mirror's receipt is refused) and over the JSONL writer (a gate that requires COMMITTED never dispatches on ACCEPTED, the writer is rejected by `RequireDurableWriter`, and a route that deliberately accepts best-effort evidence dispatches once with ACCEPTED receipts). Failures are injected with the EF test kit's interceptors. No keys, no network, no secrets. |
| `Documentation/` | `DocSamples.cs` (the compiled source of every sample), `DocSampleTests` (run them) and `DocumentationTests` (what the page for docs lists). |
| `TestSupport/` | `AuditWriterRegistry` (one entry per writer the package ships, built by a factory; add yours here), `EfTestKit.cs` (a host's `AuditTestContext`, `TestContextFactory`, the interceptors that inject failures, `SqliteFile`, `RenamedProvider`), `ReferenceScanner` (a metadata and IL scan used to prove no EF Core reference outside the EF namespace), `BuildInputPaths`, `OutcomeBattery` (the reusable run of outcomes the invariant test applies to every non-durable writer), `ViaInterface` (reads default interface members), `EventSpec`, `TestEvents`, `ReferenceEncoder` (independent canonical encoder, literal schema version), `Fnv`, `TestEnv` (skips tests that need ICU normalisation under invariant globalization), `BackgroundReaders` (stops and awaits spinning reader threads), `TempDirectory` (a unique directory under the temporary directory, deleted on dispose and by an assembly cleanup), `JsonlHarness` (a writer, its directory, a manual clock and an optional fault seam, with disposal in order), `FaultInjector` (fails or blocks a chosen write, an open, a close or a delete), `UnixModes`, `RandomEvents`, `EventVariants` (the variant table the equality test walks), `MaximalEvents`. |
| `PublicSurfaceTests.cs`, `BuildInputTests.cs` | The exact public type set and references (the base class library and the two approved EF Core packages); one version input (0.1.0 in `Directory.Build.props`) and no other release input, the licence expression and copyright holder, the approved package pins, the package description (JSONL named first, then EF Core, then memory) and the nuspec dependency group (read from the restore's assets file), no reference outside the repository, no publishing workflow. |

## Writing a test that can fail

- Build the event through `EventSpec` and change one field. Assert the exception type and `ParamName`.
- For limits, test both sides of the boundary, in bytes with multibyte characters.
- Do not use runs of 40 or more hex digits as filler: the allowlist rejects them, and a single separator does not break the run. Use `z`.
- For a writer boundary, derive the limit from `GetCanonicalEncodedSize()`, then test the limit and the limit minus one. Per-event limits below 128 are rejected.
- For concurrency, assert invariants that hold for any interleaving, never a fixed order. Give every concurrent test a `[Timeout]` and a barrier timeout.
- A new public field of `Web3AuditEvent` fails `EveryPublicContentProperty_HasVariants...` until it has an entry in `EventVariants.Table()`.
- A defect fix starts with a regression test that you run on the unfixed code and see fail for the stated reason.

## Mutation checks

Spot-check that the tests catch real breakage after a material change: copy the source file aside, apply one edit, run the tests, restore the file. Do not quote failure counts; they change. The edits that were checked, each failing at least one test:

- remove the copy-first step of `AuditFieldRules.List`;
- drop the fingerprint comparison from `IsBoundTo`, or `Status == Committed` from `IsCommittedFor`;
- drop one field (a reference, `ObservedAt`) from `Equals`;
- stop a single separator keeping a hex run alive; apply the credential markers to codes; skip the NFC check;
- change a count or byte comparison in the writer (`>=` for `>`), treat every key match as a duplicate, return COMMITTED, ignore a cancelled token, skip removing an evicted event from the index, stop counting evicted bytes or duplicates;
- change the size model's punctuation, or count characters instead of bytes; stop the fingerprint folding in the `withheld` member;
- replace the writer lock with a throwaway lock;
- the canonical encoder: drop the `withheld` member, drop the `parentEventId` and `disposition` members, swap `policyRef` and `factsRef`, omit the list comma, write a number with `while` instead of `do while` (item 0 writes nothing), remove the destination length check, allocate per value, and mistype an enum name in the shared name table;
- the capability members: make the interface defaults non-null or `Volatile`, make `MemoryAuditWriter.Durability` return `Durable`, make the memory writer return COMMITTED, change the type of its `Durability` (the build fails on `RS0017` and then on a test compile error, so no test needs to run);
- the receipt matrix: drop `Saturated` from FAILED, allow `StorageUnavailable` with ACCEPTED, change an enum number (`Saturated`, `BestEffortPersistent`);
- the JSONL writer: see "JSONL writer mutations" below;
- the registry and samples: point the memory entry at another type, accept a non-durable level in `RequireDurableWriter`, drop its identity check, gate `MayDispatch` on `IsBoundTo`, and edit the durability and matrix tables in the docs.

### JSONL writer mutations

Checked in a scratch copy of the repository outside the working tree, one edit at a time (the build run with warnings not as errors, so that an edit such as an unreachable branch still compiles), each killed by at least one test; the table names one that failed. The filter was `Jsonl`, `WriterCapability` and `PublicSurface`.

| Mutation | A test that failed |
| --- | --- |
| in-lock ObjectDisposedException.ThrowIf deleted | `ACallWaitingForTheLock_WhenTheWriterIsDisposed_ThrowsObjectDisposed_WritesNothing_AndReleasesItsAdmission` |
| admission decrement moved out of the finally | `ACallWaitingForTheLock_WhenTheWriterIsDisposed_ThrowsObjectDisposed_WritesNothing_AndReleasesItsAdmission` |
| maxWaitingWrites + 1 overflows | `MaxWaitingWrites_OfIntMaxValue_Works_ItDoesNotOverflowIntoRefusingEveryWrite` |
| line buffer sized by the option | `MaxEventBytes_OfIntMaxValue_IsAccepted_WithoutAHugeAllocationOrAnOverflow` |
| MaxFileBytes check in int arithmetic | `MaxEventBytes_MustBeLessThanMaxFileBytes_AtAnyMagnitude_WithoutOverflow` |
| oversize checked before the key lookup | `AnOversizedEventWhoseKeyIsInTheWindow_IsAConflict_AsInTheMemoryWriter` |
| file-name regex accepts Unicode digits | `FilesThatAreNotThisWritersAreNeverCountedOrDeleted` |
| file name from the clock's local time | `AFileIsNamedByItsUtcCreationTimeAndASequenceNumber_AndStartsEmptyOfOtherFiles` |
| oversized not counted | `AnEventOverTheLimit_IsFailedAsEventTooLarge_WithNothingWritten_AndTheBoundaryIsExact` |
| flush removed | `ARefusedWrite_NeverTouchesTheLineBuffer_SoTheWriteInProgressIsWrittenIntact` |
| admission never refuses | `BeyondMaxWaitingWrites_AWriteIsFailedAsSaturated_BeforeAnythingIsBuiltOrTouched` |
| encode before admission | `ARefusedWrite_NeverTouchesTheLineBuffer_SoTheWriteInProgressIsWrittenIntact` |
| rotation > becomes >= | `AFileFillsToExactlyMaxFileBytes_AndTheNextLineStartsANewFile` |
| newline not counted for rotation | `ConcurrentProducers_EveryLineIsCompleteAndParseable_AndTheCountMatchesWhatWasAccepted` |
| quota ignores room for the current file | `TheQuotaDeletesTheOldestClosedFilesFirst_KeepsTotalAtOrUnderTheQuota_AndNeverDeletesTheCurrentFile` |
| quota deletes newest first | `TheQuotaDeletesTheOldestClosedFilesFirst_KeepsTotalAtOrUnderTheQuota_AndNeverDeletesTheCurrentFile` |
| current file not excluded from retention | `TheNewCurrentFile_IsNeverExpired_EvenWhenTheWritersClockIsFarAheadOfTheFileSystem` |
| age > becomes >= | `AFileExactlyMaxFileAgeOld_IsKept_OnlyOlderThanThatExpires` |
| tail check inverted | `AnIncompleteLastLine_IsDetectedAtStart_CountedAndReportedAsDegraded` |
| key remembered after a failed write | `AFailureAfterTheWholeLineWasWritten_IsStillUnknown_AndARetryWritesItAgainInTheNextFile` |
| failed write reported as FAILED/StorageUnavailable | `AWriteThatThrowsBeforeAnyByte_IsUnknown_NotFailed_BecauseTheWriterCannotKnow` |
| dispose keeps the lock | `ACallWaitingForTheLock_WhenTheWriterIsDisposed_ThrowsObjectDisposed_WritesNothing_AndReleasesItsAdmission` |
| failed write does not set degraded | `AWriteThatThrowsBeforeAnyByte_IsUnknown_NotFailed_BecauseTheWriterCannotKnow` |
| files not created 0600 | `ADataFileIsCreatedWithMode0600_AndTheLockFileToo` |
| dedup treats every key match as identical | `DifferentContentForTheSameKey_IsAConflict_NothingIsWritten_AndTheOriginalStaysTheOneInTheWindow` |
| pre-cancelled token ignored | `APreCancelledToken_ReturnsAtOnce_WhileAWriteIsHeldOpen` |
| cancellation after taking the lock ignored | `ATokenCancelledWhileTheCallWaits_IsFailedAsCancelled_AndNothingIsWritten` |
| oversize > becomes >= | `ConcurrentProducers_EveryLineIsCompleteAndParseable_AndTheCountMatchesWhatWasAccepted` |
| created directory not 0700 | `ADirectoryTheWriterCreates_GetsMode0700` |
| duplicate retries not counted | `TheSameEventAgain_IsADuplicateRetry_AndNoSecondLineIsWritten` |
| pre-lock disposed check removed | `AfterDispose_WriteAsyncThrowsObjectDisposedException_AndDisposeIsIdempotent` |
| total bytes not tracked on append | `ConcurrentProducers_EveryLineIsCompleteAndParseable_AndTheCountMatchesWhatWasAccepted` |
| failed write does not abandon the file | `APartialWrite_LeavesAnIncompleteLineAtTheEndOfAClosedFile_AndTheNextWriteStartsANewFile` |
| window holds one key too many | `TheRecentKeyWindow_EndsDeduplication_SoADuplicateLineAppearsAfterIt` |
| quota pass continues past a failed deletion | `TheQuotaPassStopsAtTheFirstFailedDeletion_SoANewerFileIsNeverDeletedWhileAnOlderOneRemains` |
| a successful write returns COMMITTED | `OnceTheHeldWriteFinishes_TheWaitersAreWritten_AndASaturatedEventCanBeRetried` |
| lock file shared | `ASecondWriterOnTheSameDirectory_FailsWithAnIOException_WhileTheFirstIsAlive` |
| lock not released when construction fails | `AWriterThatFailsToStartAfterTakingTheLock_ReleasesIt` |
| file name collisions not skipped | `ANewWriterInTheSameMillisecond_NeverReusesAFileName` |
| files not matching the name pattern are the writer's | `FilesThatAreNotThisWritersAreNeverCountedOrDeleted` |
| expired files not counted | `AFileOlderThanMaxFileAge_IsExpiredAtTheNextRotation_ByItsLastWriteTime` |
| saturated writes not counted | `BeyondMaxWaitingWrites_AWriteIsFailedAsSaturated_BeforeAnythingIsBuiltOrTouched` |
| IsDegraded never reported | `AWriteThatThrowsBeforeAnyByte_IsUnknown_NotFailed_BecauseTheWriterCannotKnow` |
| newline not written | `ARefusedWrite_NeverTouchesTheLineBuffer_SoTheWriteInProgressIsWrittenIntact` |
| StorageUnavailable not counted | `AFileThatCannotBeOpened_IsFailedAsStorageUnavailable_WithNothingWrittenAndNoFileLeftBehind` |
| failed deletion does not set degraded | `AFailedDeletion_IsCounted_SetsDegraded_AndNeverFailsTheAppend` |
| unlistable directory in retention propagates | `TheRetentionPassCannotListTheDirectory_IsCountedAndDegraded_ButTheAppendStillSucceeds` |
| admission never released | `APreCancelledToken_ReturnsAtOnce_WhileAWriteIsHeldOpen` |
| writer id prefix changed | `WriterId_IsGeneratedPerInstance_OrTakenFromTheOptions_AndValidatedLikeAnIdentifier` |
| durability reported Durable | `WriterId_IsGeneratedPerInstance_OrTakenFromTheOptions_AndValidatedLikeAnIdentifier` |
| saturated reported as Conflict | `BeyondMaxWaitingWrites_AWriteIsFailedAsSaturated_BeforeAnythingIsBuiltOrTouched` |
| unreadable tail not reported as degraded | `ANewestFileThatCannotBeRead_IsReportedAsDegraded_WithoutBeingCountedAsATail` |
| close failure not reported | `ACloseThatFailsAtRotation_IsReportedAsDegraded_ButTheAppendStillSucceeds` |
| incomplete tail not counted | `AnIncompleteLastLine_IsDetectedAtStart_CountedAndReportedAsDegraded` |
| empty newest file guard removed | `AnEmptyNewestFile_IsNotAnIncompleteTail` |
| shared key comparer ignores the scope (equality and hash) | `TheSameEventIdInAnotherScope_IsAnotherEvent` |

The table was produced twice: the first pass after the writer was built, and again after the review fixes (the oversize check moved inside the lock after the key lookup, the shared key comparer, the capped line buffer, the ASCII-only file-name pattern), when the mutations for those fixes were added. The second pass is what the table shows (57 edits, 55 killed by the named test or tests; the table lists the first failing test of each, and the filter also included the memory writer's tests).

Edits that first survived and were killed by a test added for them: moving the "current file is never deleted" exclusion out of retention (a clock far ahead of the file system would have deleted the file just opened: `TheNewCurrentFile_IsNeverExpired_...`), and dropping the pre-lock cancellation check (the in-lock check gives the same receipt, so only a caller that does not wait for the lock tells them apart: `APreCancelledToken_ReturnsAtOnce_...`). Deleting the in-lock `ObjectDisposedException.ThrowIf` and moving the admission decrement out of its `finally` were both killed by `ACallWaitingForTheLock_WhenTheWriterIsDisposed_...`.

Edits that survive, and why:

- Ageing a file by its creation time instead of its last write. On Linux .NET reports a file's creation time as the earlier of its times (checked on tmpfs and ext4: setting the last write time also moved the creation time), so no test on this platform can tell the two apart. Accepted as an equivalent edit here. On Windows the two differ and the documented rule (last write) is the one the code uses.
- Making the shared key comparer ignore the scope in its equality method only. The hash code still includes the scope, so two events with different scopes land in different buckets and are never compared: the edit is equivalent unless two scopes collide. Changing equality and hash together is killed (last table row).
- The file-name format uses the clock's UTC time. Reading the clock's local time instead is killed, because the test clock reports a local zone of UTC+5:30. Reading `UtcDateTime.LocalDateTime` instead would use the machine's zone and survives on a machine whose zone is UTC (this one: GMT). The `\z` anchor of the file-name pattern, against `$`, cannot be tested: the directory listing filter `audit-*.jsonl` never returns a name that ends in a newline.
- Comparing events rather than fingerprints in the dedup window cannot be mutation-checked, because it needs two events with the same FNV-1a fingerprint.

After a mutation rebuild before reading a result: restoring a file leaves a stale mutated binary if the build is skipped (`--no-build` after a restored mutation ran the mutated assembly once during unit A).

One edit survives by design and is explained, not a gap: dropping the attempt (or operation, item or kind) comparison from `IsBoundTo`. The fingerprint already covers every field, so those comparisons only guard against a fingerprint collision, which a test cannot construct cheaply.

### EF Core writer mutations

Checked on 23 December 2026 in a scratch copy of the repository outside the working tree, 77 single edits, each built and run against the whole suite (warnings not as errors), each killed by at least one test. Three survived the first run and exposed gaps: removing the early cancelled-token check (a redundant `WaitAsync` hid it, so the order "cancelled, then size, then admission" had no test), removing the last cancellation check before the save (the cancel in the test fired earlier), and accepting a zero `MaxConcurrentWrites` (the semaphore's own argument check threw the same exception type). Each got a test and was then killed. One edit hung the run (the semaphore never released): the tests carry `[Timeout]`, so a hang fails a test instead of the run. The groups, with a test that failed for one edit of each:

| Mutation | A test that failed |
| --- | --- |
| COMMITTED whatever the durability; NORMAL counted as durable; EXTRA not; no file check; the host assertion overriding SQLite; the PRAGMAs read on a second connection; another provider never or always durable | `OnASqliteFile_TheSynchronousSettingDecidesBetweenCommittedAndAccepted`, `AnInMemorySqliteDatabase_IsNeverCommitted_...`, `ForSqlite_TheHostAssertionCannotOverrideTheVerifiedSettings`, `TheSynchronousSetting_IsReadOnTheConnectionTheWriterSavesWith`, `AProviderOtherThanSqlite_...`, `EfAuditWriterBatteryTests` |
| No ambient-transaction check; it after the cancelled check; no context-transaction check; no missing-model check | `AnAmbientTransaction_Throws_BeforeAnythingElse_...`, `AContextThatAlreadyHasATransaction_...`, `AContextWhoseModelLacksTheAuditEntity_...` |
| Absent row reported FAILED; any existing row a duplicate; case-insensitive record comparison; no resolution; a resolved duplicate always COMMITTED; the read without its timeout; the scope left out of the key; a wider projection | `ASaveThatFailedWithNoRowStored_...`, `ARebuiltEventWithADifferentObservedAt_...`, `AKeyThatDiffersOnlyByCase_...`, `ARowThatLandedWithALostAcknowledgement_...`, `AResolutionReadThatHangs_...`, `TheResolutionRead_ProjectsOnlyTheRecordForTheKey_...` |
| Admission one too generous or absent; no early cancelled check; size off by one; a pre-dispatch failure UNKNOWN or `StorageUnavailable` for a cancellation; no check before the save; cancellation while waiting wrong; the slot never returned; one concurrent write only; the semaphore never released; a factory failure rethrown | `BeyondTheAdmissionLimit_...`, `ACancelledToken_IsCheckedBeforeTheSize_...`, `AnEventOverMaxEventBytes_...`, `AFactoryThatThrows_...`, `ACancellationBetweenCreatingTheContextAndTheSave_...`, `ACancellationWhileWaitingForASlot_...`, `ManyConcurrentWrites_...`, `MaxConcurrentWrites_IsHonoured_AndReached` |
| Command timeout truncated, missing on the save or on the read; zero or infinite timeouts; a negative waiting count; no size minimum; zero concurrency; an overflowing admission count; no `ef:` prefix; an unvalidated identity; `Durability` lowered | `ASubSecondCommandTimeout_...`, `TheCommandTimeout_IsAppliedToTheSave_...`, `ATimeout_MustBePositive_AndFitATimer`, `EfAuditWriterOptionsTests`, `TheLargestLimits_...`, `TheWriter_ReportsItsIdentityAndDurable_...`, `EveryRegisteredWriter_...` |
| Key order swapped; the fingerprint column not fixed width; the index changed; a column type set; a time index added; a length changed; the table renamed | `ThePrimaryKey_IsScopeThenEventId`, `TheColumns_AreExactlyTheDocumentedOnes_...`, `TheOnlySecondaryIndex_...`, `NoColumnUsesAProviderSpecificType_...`, `TheCreateScript_OnSqlite_...` |
| The row: upper-case or unpadded fingerprint, a short record, `none` instead of null, the outcome from the disposition, seconds for milliseconds, no item ordinal, another schema version; staging saving at once; no null guard | `TheFingerprint_IsSixteenLowerCaseHexCharacters_...`, `TheStoredRow_HasEveryColumnFilledFromTheEvent_...`, `TheRow_CarriesTheCanonicalNames_...`, `Staging_TracksOneAddedRow_AndSavesNothing`, `Staging_RejectsNullArguments_...` |
| An EF Core type in a non-EF type; `Task.Run` or `EnsureCreated` in the writer; the memory writer annotated; an annotation removed from an entry point or the type parameter; `IsAotCompatible` removed | `NoTypeOutsideTheEfNamespace_...`, `TheEfCode_NeverCreatesAMigratesOrDeletesASchema_...`, `TheEfEntryPoints_CarryBothTrimAndAotAnnotations_...`, `TheEfWritersTypeParameter_...`, `TheShippingProject_KeepsIsAotCompatibleOn_...` |
| The Sqlite provider referenced by the shipping project; an EF package hidden from consumers; a pin changed (the restore failed with NU1605, a build kill) | `TheShippingProject_HasExactlyTheTwoApprovedRuntimeDependencies_...`, `TheResolvedPackageGraph_GivesTheNuspecExactlyTheTwoEfPackages_...` |
| The EF page: a length, a nullability, a default, a limit, a key name changed, a receipt row removed | `TheEfSchemaTable_...`, `TheEfSettingsTable_...`, `TheLimitsTables_MatchTheConstantsInCode`, `TheEfPage_NamesTheTableTheKeyAndTheIndex_...`, `TheEfReceiptTable_...` |

### Flow test mutations (unit D)

Checked on 24 December 2026 in a scratch copy of the repository outside the working tree, one edit at a time, against `WriterBackedFlowTests` (the build run with warnings not as errors), each killed by at least one test:

| Mutation | A test that failed |
| --- | --- |
| The host gates on `IsBoundTo` instead of `IsCommittedFor` | `EfWriter_ADatabaseSettingThatCannotBeVerifiedAsDurable_GivesAcceptedAndTheGateWithholds`, `JsonlWriter_AGateThatRequiresCommitted_NeverDispatches_BecauseAcceptedIsNotEnough`, `EfWriter_AnUnknownReceipt_WithholdsTheAction_...` (six tests in all) |
| The host ignores `requireDurableEvidence` | the same tests, plus `EfWriter_AMirrorsCommittedReceipt_DoesNotOpenTheGate` (eight in all) |
| The retry writes its outcome under the first attempt's ID, so it conflicts with the late NotDispatched outcome | `EfWriter_AnUnknownReceipt_WithholdsTheAction_AndARetryOfTheSameEventResolvesAsCommittedDuplicateRetry_AndDispatchesOnce` |
| The retry mints a new decision ID instead of reusing the first | the same test |
| The EF writer returns COMMITTED whatever the durability | `EfWriter_ADatabaseSettingThatCannotBeVerifiedAsDurable_GivesAcceptedAndTheGateWithholds` |
| The EF writer reports FAILED when the resolution read finds no row | `EfWriter_AnInjectedAuditFailure_WithholdsAMatchingApproval_AndStoresNothing` |
| The EF writer never recognises a stored record as identical | `EfWriter_AnUnknownReceipt_WithholdsTheAction_AndARetryOfTheSameEventResolvesAsCommittedDuplicateRetry_AndDispatchesOnce` |

These checks were run only on the flow tests, not on the whole suite. The shipping code in the working tree was not mutated.

## Measurement

Programs in `bench/EccentricWare.Web3.Auditing.Benchmarks`:

```text
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- --filter '*AppendBenchmarks*' '*FirstPassBenchmarks*' --artifacts artifacts/bdn
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- retained
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- contended 3
AUDITING_BENCH_DIRECTORY=<directory on a real disk> dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- --filter '*JsonlWriterBenchmarks*' '*EfWriterBenchmarks*' --artifacts artifacts/bdn
AUDITING_BENCH_DIRECTORY=<directory on a real disk> dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- jsonl-rotation 200000
```

- **BenchmarkDotNet, the memory writer (`AppendBenchmarks` and `FirstPassBenchmarks`; the second isolates the once-per-event size and fingerprint pass with a per-iteration batch of fresh events)**: warm append cost and allocation (events prebuilt, a pool larger than the capacity forces one eviction per append), duplicate retries (same and equal-but-distinct instance), cached reads, and the cold costs of constructing an event, its first size and fingerprint pass, and a first append.
- **BenchmarkDotNet, the JSONL writer (`JsonlWriterBenchmarks`)**: a warmed append on default options, in a directory on disk, from a pool of 1,024 distinct events (larger than the 256-key window, so no call is a duplicate). Event construction and the first size and fingerprint pass are in setup. The writer's own byte encoding, the write and the flush are inside the measured call, and so is the amortised rotation (about one per 30,000 appends). A cleanup check fails the run if any measured receipt was not ACCEPTED / `Retained`, or if any was a duplicate.
- **BenchmarkDotNet, the EF Core writer (`EfWriterBenchmarks`)**: one write to a SQLite file with `PRAGMA synchronous=FULL` set on every connection, once with the default rollback journal and once with WAL (`[Params]`). Every stored event needs a new key, so each iteration (exactly 128 invocations, `invocationCount`) is preceded by an `[IterationSetup]` that builds fresh events and warms their size and fingerprint; that setup is outside the measured region. The setup write must be COMMITTED, and the cleanup check fails the run if any measured receipt was not COMMITTED / `Retained`. The schema is created by `EnsureCreated` in benchmark setup only. The benchmark project references `Microsoft.EntityFrameworkCore.Sqlite` (the approved test and benchmark pin); `TheSqliteProviderIsATestAndBenchmarkDependencyOnly` keeps it out of every other project.
- **`AUDITING_BENCH_DIRECTORY`**: the parent of the scratch directories the file benchmarks create (deleted when they finish). When unset they use the system temporary directory, which on many Linux machines is a RAM file system where `fsync` costs nothing, so a durability measurement there means nothing. `df -T <directory>` before a run tells you.
- **`retained [writes]`**: `writes` is the number of appends per case (default 1,000,000). A million appends per case with fixed limits, retained and evicted counts, and managed heap growth against encoded size. It warms up for two million appends and pauses so the tiered JIT settles; without that the first case reads about three times slower.
- **`contended [seconds]`**: `seconds` is the measured duration of each cell after a fixed 1 second warm-up (default 3; the command above passes 3). One shared writer at 1, 8 and 32 threads in three modes, total and per-thread throughput and allocation per operation.
- **`jsonl-rotation [writes]`**: the JSONL writer under a 64 KiB file size and a 256 KiB quota (default 200,000 appends, so about 1,700 rotations). Pass 1 times the appends and counts allocation and garbage collections with nothing else in the loop. Pass 2 lists the directory after every write and counts any write after which the bytes on disk exceed the quota. It prints rotations, quota and age deletions, retained bytes, whether the counters balance and whether retention stayed within the quota.

Rules:

- Always pass `--artifacts artifacts/bdn` (or another path outside the repository or under a git-ignored folder). Without it BenchmarkDotNet writes `BenchmarkDotNet.Artifacts/` into the current directory. That folder is now git-ignored, but keep the habit.
- **Run the benchmarks alone.** Before a run check `uptime` and `ps` for other `dotnet` or test processes, and never build or test while one runs. BenchmarkDotNet builds its own project at the start of each class; that is part of its run. Record hardware (`lscpu`), OS (`uname -a`), runtime, the load average before and after, and sample the machine during the run (`vmstat -t 5` in the background): `docs/performance-data/writers-environment.txt` shows the form. A machine shared with other users will not be quiet: say how busy it was, repeat the run, and keep a noisy run instead of dropping it.
- BenchmarkDotNet's default outlier handling removes upper outliers before it computes the mean. The log's `WorkloadActual` lines hold every iteration: keep them with the results.
- Do not keep the raw BenchmarkDotNet `.log` as it is: its build command lines carry local paths, which tracked files must not. Keep the report tables, the iteration and tally lines (`// Benchmark:`, `WorkloadActual`, `WorkloadResult` and the `// ... tally` lines), as the 24 December 2026 files do.
- Make no contended performance claim from a virtual machine. State the limits as [performance](../performance.md) does. Say that a SQLite figure reflects the file system and the `fsync` behaviour of the machine it ran on, and make no claim about another database, disk or operating system.
- Update [performance](../performance.md) and the raw files under `docs/performance-data/` in the same change. Never quote a number you did not run.

## Package and dependency inspection

- `dotnet list EccentricWare.Web3.Auditing.slnx package --include-transitive` shows, for the shipping project, the two runtime packages `Microsoft.EntityFrameworkCore` and `Microsoft.EntityFrameworkCore.Relational` (10.0.15) with their transitive packages, the private `Microsoft.CodeAnalysis.PublicApiAnalyzers` and the implicit auto-referenced `Microsoft.NET.ILLink.Tasks`. The last comes from `IsAotCompatible`, is restored from the SDK's `library-packs` source and is not in the nuspec. No provider package should appear for the shipping project; the Sqlite provider, with `Microsoft.Data.Sqlite.Core` and `SQLitePCLRaw`, appears only under the test project. The dated resolved graph is in the [decision log](decision-log.md#resolved-dependency-graph-23-december-2026). `dotnet list package --vulnerable --include-transitive` reported nothing on 23 December 2026.
- Check `project.assets.json` for each project: `packageFolders` is the user NuGet cache and `sources` are nuget.org (through the user-level configuration) plus the SDK's implicit `library-packs` folder. There is no repository `nuget.config`. No `project` entry points under `deps/`.
- `dotnet msbuild <project> -getItem:Compile -getItem:None` for each project: no path under `deps/`, `docs/specs/` or `scratchpad/`.
- **Pack inspection.** Run `dotnet pack src/EccentricWare.Web3.Auditing -c Release -o <temp directory outside the repository>`, unzip the `.nupkg` and `.snupkg` to look, then delete the directory. The package is named 0.1.0 (the version in `Directory.Build.props`) and is **not** a release artefact: it must never be pushed. Check the nuspec for `<version>0.1.0</version>`, `<license type="expression">GPL-3.0-only</license>` and `<copyright>Copyright (C) 2026 EccentricBlock</copyright>`, that `LICENSE` is identical to the repository file, and that the dependency group has exactly the two EF Core packages, each `version="10.0.15"` (a minimum, no upper bound) with `exclude="Build,Analyzers"`. Expect the library for `net10.0`, its XML documentation, the package README, `LICENSE`, the nuspec, and a symbol package with the pdb.
- **Trim and AOT.** Run by hand, not automated, and repeated after any change to the EF code: in a scratch tree outside the repository (a copy of the shipping project, the props and `global.json`, with a consumer project that references the copy), `dotnet publish <consumer> -c Release -r linux-x64 -o <out>` with `PublishAot` and warnings as errors for a consumer of only the memory and JSONL writers (expect no warning, no EF assembly in the output, a run that writes a line), the same with `-p:PublishAot=false -p:PublishTrimmed=true --self-contained`, a rooted run (`<TrimmerRootAssembly Include="EccentricWare.Web3.Auditing" />`, `-p:TreatWarningsAsErrors=false`) to see what ILC says about the EF types, and a consumer that uses the EF writer. Findings and limits are in [compatibility](../compatibility-and-versioning.md#trimming-and-native-aot). An AOT smoke project and a consumer-smoke project (restoring the packed package) are planned in the [roadmap](roadmap.md) (R-11). Delete the scratch tree afterwards.
