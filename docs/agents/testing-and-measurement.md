# Testing and measurement

How to run, extend and trust the tests, and how to repeat the measurements. Entry point: [agent-start-here.md](../../agent-start-here.md). The invariants the tests hold are named in [architecture and invariants](architecture-and-invariants.md).

## Run

```text
dotnet restore EccentricWare.Web3.Auditing.slnx
dotnet build EccentricWare.Web3.Auditing.slnx -c Release --no-incremental
dotnet test EccentricWare.Web3.Auditing.slnx -c Release
dotnet test EccentricWare.Web3.Auditing.slnx -c Release --filter "FullyQualifiedName~Web3AuditEventRaceTests"
```

Warnings are errors. Check the build error count before trusting a test count. Concurrency tests use real threads, a barrier with a timeout and a `[Timeout]` (the JSONL writer's tests start each concurrent call on a thread of its own, hold a write open through `FaultInjector.WriteGate` and always release it and await the threads in a `finally`), and spin their reader threads through `TestSupport/BackgroundReaders.cs`, which always stops and awaits the readers however the body ends (a failing producer cannot leave them burning CPU; `BackgroundReadersTests` proves it); the assembly is `DoNotParallelize`. To check for flakes run the full suite repeatedly. What was run: in the first increment 20 consecutive full-suite runs passed. In the second increment the author of the JSONL writer ran the full suite four times in a row in the normal mode (after a Release `--no-incremental` build) and once under `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`, after the review fixes, and did not run the longer series that the brief asks for. The [verification matrix](#verification-matrix) below states the series to run before a pull request and after changing a concurrency path.

A filter takes `FullyQualifiedName~Fragment` (contains), for example a class name, a method name or a namespace such as `Documentation`. Combine with `|`.

## PostgreSQL tests

The `Ef/*Postgres*` classes, and the PostgreSQL tests of the reader, run the EF Core writer and reader against PostgreSQL 18.7 in a container that Testcontainers starts from an image pinned by tag and digest (`TestSupport/PostgresServer.cs`, `TestSupport/PostgresFixtures.cs`). **They need a Docker daemon.** Without one they are inconclusive on a developer machine and fail when `GITHUB_ACTIONS=true`, so `ci.yml` and the release gates need Docker, and Docker Hub for the first pull (unauthenticated: never add a registry login; report a rate limit).

| Tier | Runs | Category | Holds |
| --- | --- | --- | --- |
| Light | In the default suite, so wherever the whole suite runs | `Postgres` | The migration helper, the script (also with the image's `psql`), a host's `Migrate`, schemas and collation, the receipt rules and the resolution read on a real key violation, concurrent writers, cancellation, command timeout, a terminated backend, connections that cannot be opened, a retrying execution strategy and a pooled context factory, that without `StrictDurabilityCheck` a write adds no transaction and no settings read, and with it when a write is COMMITTED (sessions, roles and servers that are and are not durable, settings reloaded between writes, a settings read that fails or answers something else, a `COMMIT` that fails or hangs, retried transactions), the two fixtures' settings; the reader's contract tests, the warnings after a real unique violation and for a missing table, its isolation under a non-deterministic collation, its plans (custom and generic), cancellation, timeout and pool health, reads beside the writer, a schema of the host's own and the Npgsql byte accessor |
| Large | Only with `AUDITING_PG_HEAVY=1`; in the `postgres-heavy` job of CI and in the release gates | `PostgresHeavy` | Four writers writing 25,000 keys each, 100,000 writes; the reader's plans over one scope of 1,000,000 rows and 10,000 scopes of 100; [the soak run](#the-soak-run) |

- **Two fixtures and one server of a test's own.** The durable one replaces the module's `fsync=off`, `full_page_writes=off` and `synchronous_commit=off` with `on`; the fast one keeps them and is for no claim about durability. A command-line setting cannot be changed by `ALTER SYSTEM`, so the test that reloads the three between writes starts a server with none (`settableByReload`) and removes it. A test that changes the catalogue (it replaces `pg_catalog.current_setting` to make the writer's read fail, hang or answer something else) does so in a database of its own. Each start reads the settings back with `SHOW` and fails on any difference, and proves with `docker port` that the port is bound to the loopback address only. The password is random per run; never write a connection string to a message, a log or a file.
- **Lifetime.** A container starts on the first use of its fixture, at most one per fixture per run, and the assembly cleanup removes it (Testcontainers' reaper, left enabled and run from an image pinned by digest, removes it if the run dies). Each test class has its own database, copied from a template whose audit table is the checked-in PostgreSQL script (the business table is made with `EnsureCreated`); each test has its own scope and connection pool. The migration tests take databases that start empty (`EmptyScopeAsync`).
- **Writing one.** Hold a statement in the server with `PostgresScope.LockTableAsync` and wait for `WaitForABlockedBackendAsync`; never sleep and hope. Give the test a `[Timeout]` without cooperative cancellation: a write that waits on a slot that was never returned ignores a cancelled test token.
- **Cost.** On one shared 16-CPU machine (25 December 2026, load average 3 to 8, image already pulled) the light tier took 14 to 15 s on its own, and the whole suite went from 17 to 18 s without these tests to 30 to 33 s with them, so about 13 s on each full run and about two minutes on a ten-run series. The large test took 36 to 50 s. These are observed wall times with no raw output kept. [The soak run](#the-soak-run), added on 27 December 2026, took 1 m 43 s to 1 m 54 s on its own on the same machine at higher loads; since 28 December 2026 it runs twice, with the strict durability check off and on, 1 m 35 s and 1 m 30 s of test time. A first run also pulls the two images. On the hosted runner, from the job logs on GitHub: at commit `c210230`, before the read tests, the default suite took 38 s and the one large test 1 m 1 s; at commit `ba18098` (27 December 2026, run 52150563087), with the read tests and the soak run, the default suite took 1 m 11 s (1,234 passed, 3 skipped), the invariant-globalization run 57 s (1,183 passed, 54 skipped) and the three large tests 3 m 22 s, in jobs of 2 m 59 s and 4 m 10 s. With the migration tests (26 December 2026, the same machine, load average 4 to 9), the `Postgres` category took 17 s on its own (43 tests run) and the whole suite 31 to 34 s in ten consecutive runs. With the reader's tests (the same day, load average 4 to 8) the whole suite took 44 to 46 s in ten consecutive runs, and the two large tests 1 m 1 s together.

### The soak run

`EfPostgresSoakTests`, in the large tier, runs writers and far more readers than the reader admits against one database on the durable fixture, for 90 seconds, and asserts that no invariant broke. It runs twice, with `StrictDurabilityCheck` off (the default write path) and on, each run in a database of its own. To run it alone and see its report (the lines that start `soak|`):

```bash
AUDITING_PG_HEAVY=1 dotnet test EccentricWare.Web3.Auditing.slnx -c Release --filter "FullyQualifiedName~EfPostgresSoakTests" --logger "console;verbosity=detailed"
```

**Set-up.** One `NpgsqlDataSource` of 13 connections serves a pooled context factory for the writer and another for the reader. 13 is the smallest pool the [sizing rule](../reads.md#running-it-under-load) allows: `MaxConcurrentReads` 8 (the default) plus `MaxConcurrentWrites` 4 is below it. Hosts are told to give reads a factory of their own; sharing one is what puts the rule to the test. Eight callers write through one writer (timeouts at their defaults) and one event in ten is written twice at once. Thirty-two callers read through one reader (`MaxWaitingReads` 8), with all six queries, and wait 1 ms after a refusal. Four scopes use the same event and operation IDs, and each event's producer names its scope, so a row of another scope differs from the row asked for.

The run has two parts. First, every admitted read is held on its open connection while 200 events are written. Then all of them run freely for the 90 seconds. The first part is what lets the run fail for the thing it is there for. Short reads give their connections back quickly: in a trial with 16 reads allowed on the 13 connections and none held, writes waited longer and none failed.

**It asserts**, and nothing about time or rate:

- every write is ACCEPTED by default and COMMITTED with `StrictDurabilityCheck`, `Retained` for one call of each event and `DuplicateRetry` for a second one, and no write has any other status (the server is durable and no durable commit is asserted);
- every read is `Success`, `Saturated` or `Timeout` (a timeout is counted, not judged);
- every returned row or event is the one written to the scope asked for under those keys, lies inside what was asked, and a walk never returns a row twice or out of order; a point read of an acknowledged event finds it;
- no walk passes over an event of what was asked that was acknowledged before it began: not before or between the rows it returns, not after its last row when there is no next page, and a walk that stops at four pages with more to come has returned the event sought;
- the table, read without the reader, holds one row for each event written, under its own scope with its own record, and no other;
- the held reads hold as many connections as the read limit and no more, and still hold them after the last of those writes; in the 90 seconds reads were both admitted and refused; a resolution read ran, each of the six queries succeeded and each of the four walk queries followed a continuation.

**No fault is injected**, so any FAILED or UNKNOWN is a violation, whatever its cause. Lost acknowledgements, terminated backends, exhausted pools and cancellations are tested one at a time in the light tier, where each receipt has one known cause.

**It records** the image digest, the server settings, the container limits, the load averages, throughput, receipts by status and reason, read statuses by query, the share of reads refused, the process's allocated bytes (the harness included, so not a cost per call), service-time percentiles, and the audit table's `pg_stat_user_tables` counters with the autovacuum settings. [The raw output of two runs](../performance-data/soak-postgres.txt), the second with added CPU load, is kept; they were taken before the writer could check PostgreSQL's durability, so they are of the default write path, whose receipts read ACCEPTED, and there is none of a run with the check on. Both come from a shared, busy machine; the service times are closed-loop and are no budget.

**It does not show** behaviour across a network, with a standby or a replica, with more than one writer or reader instance on a pool, on a table of millions of rows, with larger events, or over hours.

## Layout

| Folder | What it covers |
| --- | --- |
| `Events/` | The internal canonical encoder against the independent encoder, the size and the fingerprint (`AuditCanonicalEncoderTests`); valid events of each kind; every identifier and code rule; control characters; the sensitive-input backstop and its false-positive corpus; NFC; exact UTF-8 byte boundaries with one- to four-byte characters; kind rules; time; immutability; reflection-driven equality; the encoded-size model and fingerprint against the independent encoder; the check-then-copy race test. The strict record parser (`AuditCanonicalParserTests`): every valid shape from the independent encoder, hand-written and seeded damaged records, no exception and no event unless canonical, and allocation no more than building the event. |
| `Ef/` | The EF Core writer on real SQLite files (`EfModelTests`: the table, key, index, columns and staging; `EfAuditWriterReceiptTests`: COMMITTED only with verified durability, retries, conflicts, size, the order of the checks, ambient and context transactions, failures before the save; `EfAuditWriterResolutionTests`: the one resolution read and its branches, the save's connection released before it and left uncounted in a pooled context, the host's execution strategy retrying the opening, the timeouts, a lock held by another connection; `EfAuditWriterConcurrencyTests`: admission, saturation, cancellation while waiting, several writers on one file; `EfAuditWriterBatteryTests`: the shared outcome battery with durability verified and unverified; `EfAuditWriterJournalModeTests`: the journal-mode condition of COMMITTED; `EfAuditWriterTableLocationTests`: the audit table in SQLite's main database; `EfAuditWriterFaultTests`: a connection that fails to close, a context that fails to dispose, a missing audit table, a context with no provider; `EfAuditWriterOptionsTests`; `EfFirstUseFailureTests`: a failing `OnConfiguring` or `OnModelCreating`, for the writer and the reader; `EfBoundaryTests`: no EF type outside the EF namespace, no provider in the shipping assembly, no `Task.Run` or `EnsureCreated`, the trim and AOT annotations). The PostgreSQL classes need a Docker daemon ([PostgreSQL tests](#postgresql-tests)): `PostgresFixtureTests` (the two fixtures' settings, and what a test does without Docker), `EfAuditWriterPostgresTests` (the table and the receipt rules), `EfAuditWriterPostgresConcurrencyTests` (writers that meet on one key, many writers on the same keys, saturation while a statement waits in the server) and `EfAuditWriterPostgresFailureTests` (cancellation, command timeout, a terminated backend, connections that cannot be opened, a retrying execution strategy and a pooled context factory) and `EfMigrationPostgresTests` (the catalogue of the migrated, scripted and model-created tables, `Migrate` and pending model changes, `psql`, a writer role with INSERT and SELECT only, schemas, the collation), with `EfDiagnosticsPostgresTests` (no logged value from a PostgreSQL error). The migration tests that need no Docker are `EfMigrationBuilderTests` (the helper's operations against EF Core's diff of the model, providers, schema names) and `EfMigrationGeneratedFileTests` (the SQL scripts and the model snapshots under `Ef/Snapshots`, byte for byte; `AUDITING_UPDATE_GENERATED=1` writes them instead and reports the test as skipped). The reader: `EfAuditReaderContractTests` (the same tests on SQLite, `EfAuditReaderSqliteTests`, and PostgreSQL, `EfAuditReaderPostgresTests`: what each query returns, the cursor walk, rows committed during a walk, a seeded comparison with an in-memory model, damaged and hostile rows), `EfAuditReaderIsolationTests` (SQLite `NOCASE` and a PostgreSQL non-deterministic collation), `EfAuditReaderArgumentTests` (refusals before any context, caps, options, misconfiguration), `EfAuditReaderBehaviourTests` (admission, cancellation, timeout, failures, the command text and parameters, tracking, pooled contexts, several models, concurrent reads), `EfAuditReaderPageTests` (the pooled buffer), `EfAuditReaderHostileDataTests` (a NULL where the table forbids one, huge stored values, and every kind of damaged value through the validated point lookup, on both providers), `EfAuditReadCursorTests`, `EfAuditReaderAllocationTests` (the row decoder against a synthetic reader, further rows end to end on SQLite, and Npgsql's `GetFieldType` and `GetBytes`), `EfAuditReaderPlanTests` (every command uses its index), `EfAuditReaderPostgresOnlyTests`, and `EfCompiledModelTests` (a compiled model under `Ef/CompiledModel`, checked byte for byte like the snapshots, with the writer and reader on it); `EfAuditReaderRefusedPageTests`: every member of a refused page that describes results throws |
| `Writer/` | The JSONL writer (`JsonlAuditWriter*Tests`: format against the independent encoder, options, receipts and the dedup window, the window after retention deletes a file (`JsonlAuditWriterRetentionWindowTests`), the window read back at start (`JsonlAuditWriterRestartTests`), file-name order and overflow (`JsonlAuditWriterFileOrderAndOverflowTests`), the open file changed by another program (`JsonlAuditWriterExternalChangeTests`), statistics during a stuck write (`JsonlAuditWriterStatisticsTests`), refusals and their messages (`JsonlAuditWriterTailAndOwnershipTests`), persistent write failures (`JsonlAuditWriterPersistentFailureTests`), rotation, quota and expiry with a manual clock, incomplete tail, ownership and Unix permissions, named pipes, links and file times .NET cannot hold (`JsonlAuditWriterSpecialFileTests`, which needs `mkfifo` and, for the times, a `tmpfs` such as `/dev/shm`), injected write failures, admission, cancellation and concurrent producers), the log mirror (`LogMirrorAuditWriterTests`: each receipt, a canary in every text field of the event at each content level, the disabled and throwing loggers, a real `LoggerFactory` with filters, and allocation), and `WriterThreadingBoundaryTests`, an IL scan that the JSONL, memory and log mirror writers start no task, thread, timer or parallel work in any method, lambda or state machine. Receipts, binding and `IsCommittedFor` (`AuditReceiptTests`, including the status and reason matrix); the writer capability members and the invariant `only-durable-writers-commit` (`WriterCapabilityTests`); duplicates, conflicts, oversize; eviction by count and by bytes; exact boundaries; cancellation; counters; options validation; concurrent producers, retries, conflicts and mixed traffic; the randomised differential test against a naive model. |
| `Flows/` | The no-key flow with synthetic assessments. `SyntheticHost` is a test-local stand-in for the host gate, not a policy engine. `NoKeyFlowTests` runs it over the memory writer and test doubles. `WriterBackedFlowTests` runs the same host over the EF Core writer on a real SQLite file with verified durability (a matching approval is COMMITTED and dispatched exactly once; a denied and an unknown decision are withheld and audited; an injected save failure and an unavailable store withhold; an UNKNOWN receipt withholds and `SyntheticHost.RetryAsync` then resolves as COMMITTED / `DuplicateRetry` and dispatches once; unverified durability gives ACCEPTED and withholds; a mirror's receipt is refused) and over the JSONL writer (a gate that requires COMMITTED never dispatches on ACCEPTED, the writer is rejected by `RequireDurableWriter`, and a route that deliberately accepts best-effort evidence dispatches once with ACCEPTED receipts). Failures are injected with the EF test kit's interceptors. No keys, no network, no secrets. |
| `Documentation/` | `DocSamples.cs` (the compiled source of every sample), `DocSampleTests` (run them), `DocumentationTests` (what the page for docs lists, in `DocumentationTests.cs`, `DocumentationClaimTests.cs`, `EfDocumentationTests.cs` and `JsonlDocumentationTests.cs`), `DocumentedLimitTests` (the known limits the pages state: for the EF Core writer and reader on SQLite and PostgreSQL, where `DocumentedPostgresLimitTests` uses Docker, and for the JSONL writer and its reading sample), `EfMigrationSample.cs` with `EfMigrationSampleTests` (the migration samples of the migrations page, applied with `Migrate` to SQLite files and compared with the model and the script) and `WriterSwitchingTests` (the order of checks and the combination rules of the writers). |
| `TestSupport/` | `AuditWriterRegistry` (one entry per writer the package ships, built by a factory; add yours here), `EfTestKit.cs` (a host's `AuditTestContext`, `TestContextFactory`, the interceptors that inject failures, `SqliteFile`, `RenamedProvider`), `AdmissionBurst.cs` (calls released together against an EF Core admission limit), `ChildProgram.cs` (the test assembly run again as a process of its own, for a runtime setting read once per process), `EfSchemaKit.cs` (the migration test hosts, the model customisers, the script generator and the SQLite and PostgreSQL catalogue readers), `EfReadKit.cs` (a read host per provider, a SQLite connection that records the raw commands, the cursor walk), `SyntheticReader` (a row that allocates only what a provider would), `ReferenceScanner` (a metadata and IL scan used to prove no EF Core reference outside the EF namespace), `BuildInputPaths`, `OutcomeBattery` (the reusable run of outcomes the invariant test applies to every non-durable writer), `ViaInterface` (reads default interface members), `CapturingLogger.cs` (a logger and factory that keep every entry and can be disabled or made to throw, a discarding logger for allocation measurements and throwing and capturing providers for a real `LoggerFactory`), `StuckSink.cs` (a logger that blocks until the test releases it, and a count of open connections), `DiagnosticAssertions.cs` (what every warning must be), `Allocations` (the smallest batch of repeated calls, for allocation assertions), `ValueTaskResults` (reads a writer's `ValueTask` from code that cannot await), `EventSpec`, `TestEvents`, `ReferenceEncoder` (independent canonical encoder, literal schema version), `Fnv`, `TestEnv` (skips tests that need ICU normalisation under invariant globalization), `BackgroundReaders` (stops and awaits spinning reader threads), `TempDirectory` (a unique directory under the temporary directory or a given parent, deleted on dispose and by an assembly cleanup), `JsonlHarness` (a writer, its directory, a manual clock and an optional fault seam, with disposal in order), `FaultInjector` (fails or blocks a chosen write, an open, a close or a delete), `PostgresServer` (one PostgreSQL container; the benchmark project compiles it too) and `PostgresFixtures.cs` (`PostgresFixture`, the two shared fixtures, and `PostgresScope`, a test's scope, pool and helpers), `UnixModes`, `RandomEvents`, `EventVariants` (the variant table the equality test walks), `MaximalEvents`. |
| `LoggingContractTests.cs` | Every `LoggerMessage` method of the assembly: one event ID and name each, a fixed level and an ID inside its source's range. The logging page's event, settings and receipt tables are in `Documentation/LoggingDocumentationTests.cs`. |
| `Diagnostics/` | The warnings: the shared rate limit and what of an exception may be logged (`LogSignalTests`), and for the JSONL writer, the EF writer and the reader (`*DiagnosticsTests`) each signal's fields, canaries in every text field, the limit with a moved clock, each scenario's receipts or outcomes with no logger, a disabled one and throwing ones, a stuck one that holds nothing, allocation with a disabled one, and, for the reader, what an enabled one adds to a successful read. |
| `AllocationSamplesTests.cs` | How the read benchmarks judge single calls' allocations (`TestSupport/AllocationSamples.cs`, which the benchmark project compiles too): by the median, not the minimum. |
| `PublicSurfaceTests.cs`, `BuildInputTests.cs` | The exact public type set and references (the base class library and the three approved runtime packages); one version input (0.2.0 in `Directory.Build.props`) and no other release input, package validation on with the baseline 0.1.0, its parameter-name rule on, no condition and nothing that switches it off or suppresses its findings, the licence expression and copyright holder, the approved package pins, the package description (JSONL named first, then EF Core, then memory, and the three dependencies) and the nuspec dependency group (read from the restore's assets file), no reference outside the repository. |
| `WorkflowTests*.cs`, `CheckPackageScriptTests.cs` | The two workflows under `.github/workflows` (`ci.yml`, `release.yml`), the only files that folder may hold, read as lines with no YAML library. Every code line of both is compared with the expected text in `WorkflowTests.Expected.cs`, in order: every line but blank lines and comments, and every line inside a script or other block, with a well-formed action pin read as `<pin>`. A lone carriage return, U+0085, U+2028 or U+2029, which YAML reads as a line break, is refused. A few boundaries are also held as rules of their own, so that they survive a change that updates the expected text with it: every action pinned with a version comment; workflow permissions `contents: read` and `id-token: write` exactly once, on the publish job; no permissions, environment or `id-token` in the package and gates jobs; no solution, test or benchmark project in the package job; a publish job that needs both, uses `production`, only its two actions, and builds and runs no repository code; no expression in a `run:` script; `NUGET_USER` as the only secret. `TheRule_FailsWhenItsMutationIsApplied` applies 50 mutations to the real text and expects each to be refused. `WorkflowTests.Scripts.cs` runs real `run:` blocks of `release.yml` with `bash -eo pipefail`: the "Resolve version" step against a fake `dotnet`, and the two release-commit checks in a scratch git repository; they skip without bash and git on a developer machine and fail there when `GITHUB_ACTIONS=true` (`TestProcess.Require`, tested by `AMissingTool_FailsOnGitHubActions_AndSkipsElsewhere`). `CheckPackageScriptTests` runs `scripts/check-package.sh` on small packages built in the test around the built library and its pdb, one sound and one broken per rule; it skips without bash, unzip and sha256sum in the same way. |

## Writing a test that can fail

- Build the event through `EventSpec` and change one field. Assert the exception type and `ParamName`.
- For limits, test both sides of the boundary, in bytes with multibyte characters.
- Do not use runs of 40 or more hex digits as filler: the allowlist rejects them, and a single separator does not break the run. Use `z`.
- For a writer boundary, derive the limit from `GetCanonicalEncodedSize()`, then test the limit and the limit minus one. Per-event limits below 128 are rejected.
- For concurrency, assert invariants that hold for any interleaving, never a fixed order. Give every concurrent test a `[Timeout]` and a barrier timeout.
- A new public field of `Web3AuditEvent` fails `EveryPublicContentProperty_HasVariants...` until it has an entry in `EventVariants.Table()`.
- A defect fix starts with a regression test that you run on the unfixed code and see fail for the stated reason.

## Mutation checks

Spot-check that the tests catch real breakage after a material change: copy the source file aside, apply one edit, run the tests, restore the file. Do not quote failure counts; they change. The counts of edits for the whole branch are in [Mutation totals for the branch](#mutation-totals-for-the-branch). The edits of the first increment and of the capability members that were checked, each failing at least one test (43 edits, counting every edit a bullet names; one more survives by design, below):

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
- the JSONL writer, the EF Core writer, the flow tests and the documentation tests: see the sections below;
- the registry and samples: point the memory entry at another type, accept a non-durable level in `RequireDurableWriter`, drop its identity check, gate `MayDispatch` on `IsBoundTo`, and edit the durability and matrix tables in the docs.

### JSONL writer mutations

Checked in a scratch copy of the repository outside the working tree, one edit at a time (the build run with warnings not as errors, so that an edit such as an unreachable branch still compiles), each killed by at least one test; the table lists 56 edits and names one test that failed for each. The filter was `Jsonl`, `WriterCapability` and `PublicSurface`.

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

The table was produced twice: the first pass after the writer was built, and again after the review fixes (the oversize check moved inside the lock after the key lookup, the shared key comparer, the capped line buffer, the ASCII-only file-name pattern), when the mutations for those fixes were added. The second pass is what the table shows: 56 edits, each killed (the table lists the first failing test of each, and the filter also included the memory writer's tests). The first record of this pass said "57 edits, 55 killed". That does not match the table (56 rows, none surviving), and the difference cannot be reconstructed, so the table's 56 is the count used here.

Edits that first survived and were killed by a test added for them: moving the "current file is never deleted" exclusion out of retention (a clock far ahead of the file system would have deleted the file just opened: `TheNewCurrentFile_IsNeverExpired_...`), and dropping the pre-lock cancellation check (the in-lock check gives the same receipt, so only a caller that does not wait for the lock tells them apart: `APreCancelledToken_ReturnsAtOnce_...`). Deleting the in-lock `ObjectDisposedException.ThrowIf` and moving the admission decrement out of its `finally` were both killed by `ACallWaitingForTheLock_WhenTheWriterIsDisposed_...`.

Edits that survive, and why (three were applied and survive: the first, the second and the `UtcDateTime.LocalDateTime` one in the third bullet; the `\z` anchor and the events-against-fingerprints edits cannot be applied or checked, and are not counted):

- Ageing a file by its creation time instead of its last write. On Linux .NET reports a file's creation time as the earlier of its times (checked on tmpfs and ext4: setting the last write time also moved the creation time), so no test on this platform can tell the two apart. Accepted as an equivalent edit here. On Windows the two differ and the documented rule (last write) is the one the code uses.
- Making the shared key comparer ignore the scope in its equality method only. The hash code still includes the scope, so two events with different scopes land in different buckets and are never compared: the edit is equivalent unless two scopes collide. Changing equality and hash together is killed (last table row).
- The file-name format uses the clock's UTC time. Reading the clock's local time instead is killed, because the test clock reports a local zone of UTC+5:30. Reading `UtcDateTime.LocalDateTime` instead would use the machine's zone and survives on a machine whose zone is UTC (this one: GMT). The `\z` anchor of the file-name pattern, against `$`, cannot be tested: the directory listing filter `audit-*.jsonl` never returns a name that ends in a newline.
- Comparing events rather than fingerprints in the dedup window cannot be mutation-checked, because it needs two events with the same FNV-1a fingerprint.

After a mutation rebuild before reading a result: restoring a file leaves a stale mutated binary if the build is skipped (`--no-build` after a restored mutation ran the mutated assembly once during the capability-member checks).

One edit survives by design and is explained, not a gap: dropping the attempt (or operation, item or kind) comparison from `IsBoundTo`. The fingerprint already covers every field, so those comparisons only guard against a fingerprint collision, which a test cannot construct cheaply.

### JSONL writer mutations, audit-correction pass

Checked after the audit corrections, in a scratch copy outside the working tree, one edit at a time, built as the repository sets it. The filter was `Jsonl`, `WriterThreading`, `PublicSurface` and `Documentation`. The "Edits" column counts the edits a row names, so the rows sum to the count used in the totals (34). The last six rows were added by the final-review pass: each edit first survived the existing tests and was then killed by a test added in that pass, which failed on the edit and passes on the real code.

| Mutation | Edits | A test that failed |
| --- | --- | --- |
| `CloseCurrent` no longer resets the current file's byte count | 1 | `TheCurrentFileBytes_AreZeroAfterAFailureAbandonsAFileThatAlreadyHeldALine` |
| a duplicate adds an entry to the window's queue | 1 | `ADuplicateDoesNotRefreshTheWindow_AndTheWindowEvictsInTheOrderTheKeysWereWritten`, `AfterAKeyIsDropped_...`, `AcrossManyRotations_...` (the older test of that rule survived this edit) |
| `TryDelete` catches only `IOException` | 1 | `AnUnauthorizedAccessExceptionFromAQuotaDeletion_...`, `AnUnauthorizedAccessExceptionFromAnAgeDeletion_...` (no test injected that exception before) |
| the file-name pattern `{6,}` changed to `{6}` | 1 | `ASuffixOfSevenDigits_SortsAfterOneOfSixDigits_...` (it survived the first pass) |
| `Task.Run` in the JSONL write, `Task.Run` in a lambda in it, `Task.Factory.StartNew` in it | 3 | `TheWritersOutsideEf_NeverStartATaskThreadTimerOrParallelWork_...` (`JsonlAuditWriter_HasNoTimerThreadTaskOrQueueOfPendingWrites` passed) |
| `new Timer` in the JSONL constructor, `TimeProvider.CreateTimer` there, `new Thread(...).Start()` in `Dispose` | 3 | the same test |
| `Task.Run` in `MemoryAuditWriter`, `ThreadPool.QueueUserWorkItem` and `Parallel.For` there | 3 | the same test |
| the quota check back to `keptBytes + MaxFileBytes > MaxTotalBytes` | 1 | `AQuotaCheckNearLongMaxValue_DoesNotOverflow`, `AQuotaOfLongMaxValueWithAFileOfLongMaxValue_...` |
| keys never forgotten after a deletion | 1 | `ADuplicateRetry_OfAnEventWhoseFileRetentionDeleted_...` and others |
| keys of age-deleted files not forgotten | 1 | `ADuplicateRetry_OfAnEventWhoseFileExpiredByAge_IsWrittenAgain` |
| a key forgotten although its deletion failed | 1 | `AKeyWhoseFileCouldNotBeDeleted_StaysInTheWindow_...` |
| surviving keys dropped with the deleted ones | 1 | `ARetryOfAnEventStillOnDisk_IsStillADuplicateRetry_...` and others |
| a forgotten key left in the queue | 1 | `ADuplicateRetry_OfAnEventWhoseFileRetentionDeleted_...` and others |
| the last suffix not initialised from the existing files | 1 | `ARestartAtTheSameTimestamp_DoesNotReuseASuffixRetentionFreed_...` |
| suffixes compared as text | 1 | `ASuffixOfSevenDigits_SortsAfterOneOfSixDigits_...` |
| abandoning a file removes it without reading its length | 1 | `APartialLineInAFreshFile_IsKept_...` and others |
| the retention pass never skipped | 1 | `ARotationAfterAnAbandonedEmptyFile_DoesNotListTheDirectoryAgain_...` |
| an abandoned file with data does not clear the "pass is current" flag | 1 | `ARotationAfterAFileThatOnlyHeldAPartialLine_ListsTheDirectory_...` (it survived until that test was added) |
| a successful append does not clear that flag | 1 | `ADuplicateRetry_OfAnEventWhoseFileRetentionDeleted_...` and others |
| documentation: the bytes per day, the files the quota holds and the fixture size, each made wrong in the JSONL page | 3 | `TheJsonlSizingExample_IsRecomputedFromItsInputs`, `TheJsonlSizingText_QuotesTheEventSizesTheEncoderProduces` |
| the age branch of retention treats a failed deletion as done (`deleted.Add(file.Name)` before `complete = false`) | 1 | `AKeyWhoseFileCouldNotBeDeletedByAge_StaysInTheWindow_BecauseItsLineIsStillOnDisk` |
| `ForgetKeysIn` starts its loop at 1 instead of 0 | 1 | `AfterAMiddleKeyIsForgotten_TheWindowKeepsTheSurvivorsInOrder_SoTheOldestIsStillEvictedFirst` |
| the file-name pattern's suffix `[0-9]{6,}` changed to `\d{6,}` | 1 | both rows of `AFileWhoseNameHasDigitsThatAreNotAscii_...` named for the suffix, and `AFileWithANonAsciiSuffixAtTheCurrentStamp_DoesNotChangeTheNumberingOfTheWritersFiles` |
| the file-name pattern's stamp `[0-9]{8}T[0-9]{9}Z` changed to `\d{8}T\d{9}Z` | 1 | the timestamp row of `AFileWhoseNameHasDigitsThatAreNotAscii_...` (it survived until that row was added) |
| `AbandonCurrent` tries to delete a file whose length could not be read | 1 | `AnAbandonedFileWhoseLengthCannotBeRead_IsNotDeleted_BecauseItCannotBeSaidToBeEmpty` |
| `_retentionIsCurrent` set to true after every pass, also one that failed part way (written `complete` OR true) | 1 | `ADeletionThatFailedInAPass_IsRetriedAtTheNextRotation_EvenAfterAnEmptyAbandonedFile` (it survived the whole filtered suite before that test was added) |

Not mutation-checked, and not counted: the rewritten rotation check `lineLength > MaxFileBytes - currentBytes` cannot be told from `currentBytes + lineLength > MaxFileBytes` without a file of about 8 EiB.

### JSONL retention mutations, after 0.1.0

One edit at a time, filtered to `JsonlAuditWriterPersistentFailureTests`. Not counted in the branch totals below.

Also run once by hand, on a real full disk (a 256 KiB `tmpfs` in a container, `MaxFileAge` 3 s, filled by the writer itself, then 200 writes after every file had expired): the 0.1.0 code answered UNKNOWN 200 times and kept all 16 files, and the fixed code deleted them and answered ACCEPTED 200 times.

| Mutation | Edits | A test that failed |
| --- | --- | --- |
| no pass for a due expiry after an empty abandoned file (the 0.1.0 code) | 1 | `AFileThatExpiresWhileEveryWriteFailsWithNothingWritten_...`, `ARotationAfterAnAbandonedEmptyFile_ListsTheDirectoryOnlyOnceAKeptFileIsOlderThanMaxFileAge` |
| the due check `>` changed to `>=` | 1 | `ARotationAfterAnAbandonedEmptyFile_ListsTheDirectoryOnlyOnceAKeptFileIsOlderThanMaxFileAge` |
| files the quota deleted counted as kept when the oldest is taken | 1 | `AFileTheQuotaDeleted_DoesNotMakeALaterRotationListTheDirectoryForItsAge` |
| the oldest kept time taken from the first, or the last, kept file by name | 2 | `TheDueTimeIsThatOfTheOldestKeptFileByWriteTime_NotOfTheFirstOrLastByName` |
| retention skips empty files | 1 | `AnEmptyFileThatCouldNotBeRemoved_IsExpiredByAgeLikeAnyOtherFile_AfterARestartOnceDeletionWorks` |

### Test gaps closed, after 0.1.0

Each edit left the whole suite green before its test was added, and fails that test now.

| Mutation | Edits | A test that failed |
| --- | --- | --- |
| retry identity compares the producer, or the codes and evidence, ignoring case | 2 | `ContentThatDiffersOnlyInLetterCase_IsAConflict_NotARetry` |
| the audit key compares the scope, or the event ID, ignoring case | 2 | `AKeyThatDiffersOnlyInLetterCase_IsAnotherKey` |
| the file-name pattern without its start anchor, or without its end anchor | 2 | `FilesThatAreNotThisWritersAreNeverCountedOrDeleted` |
| the first read of the size or the fingerprint allocates: in the pass it runs, or in the branch of a fingerprint read first | 2 | `MeasuringAndFingerprintingAnEvent_AllocatesNothing` |
| public equality compares the scope, or the event ID, ignoring case | 2 | `AKeyThatDiffersOnlyInLetterCase_IsAnotherKey` |
| the size, or the fingerprint, computed again on every read | 2 | `TheSizeAndTheFingerprint_AreReadFromTheCacheAfterTheFirstPass` |

### Log mirror list fields, after 0.1.0

| Mutation | Edits | A test that failed |
| --- | --- | --- |
| the three lists handed over as the event's `ImmutableArray` (the 0.1.0 code) | 1 | `AListFieldOfTheFullLevel_IsAListWhoseTextIsItsItems_NotATypeName` |

No test references a real formatter, because the console logging package is not one of the approved pins. Run once by hand with `AddJsonConsole` (10.0.15): the 0.1.0 code wrote the type name for all three fields, and the fixed code writes the items.

### EF Core resolution read and query filters, after 0.1.0

| Mutation | Edits | A test that failed |
| --- | --- | --- |
| `IgnoreQueryFilters` left out of the compiled query (the 0.1.0 code) | 1 | `AHostsQueryFilter_DoesNotHideTheStoredRowFromTheResolutionRead` |

### EF Core writer and a context that always wants a transaction, after 0.1.0

| Mutation | Edits | A test that failed |
| --- | --- | --- |
| the writer leaves the context's `AutoTransactionBehavior` as the host set it (the 0.1.0 code) | 1 | `AContextThatAlwaysWantsATransaction_GetsNoneForTheAuditSave_AndKeepsItsSettingWhenPooled`, the `Always` row of `AWriteBlockedByAnotherConnectionsLock_...` (30 s), `ACommitThatDoesNotEnd_WithoutTheStrictCheck_...` (no end within its limit) |

The setting a pooled context gets back is EF Core's doing: the test observes it, and no edit of the writer's takes it away.

### EF Core writer and a save that host code adds rows to, for 0.2.0

A documented limit, held by tests; the writer's behaviour did not change.

| Mutation | Edits | A test that failed |
| --- | --- | --- |
| `WhenNeeded` replaced by `Never` | 1 | every row of `ASaveAHostsInterceptorAddsARowTo_..._NotTheCommandTimeout` and the row without the strict check of `ACommitOfASaveAHostsInterceptorAddsARowTo_...` (no transaction) |
| the line that sets `AutoTransactionBehavior` removed | 1 | the `Never` row of `ASaveAHostsInterceptorAddsARowTo_..._NotTheCommandTimeout` |
| the strict check's `COMMIT` given the caller's token only | 1 | the strict row of `ACommitOfASaveAHostsInterceptorAddsARowTo_...` (no end within its limit) |
| the connection string's timeout left out (the test's own setup) | 1 | every row of `ASaveAHostsInterceptorAddsARowTo_..._NotTheCommandTimeout` (30 s) |
| the Npgsql `Command Timeout` left out (the test's own setup) | 1 | the row without the strict check of `ACommitOfASaveAHostsInterceptorAddsARowTo_...` (30 s against a limit of 20) |

### EF Core reader and a conversion declared by provider type, after 0.1.0

| Mutation | Edits | A test that failed |
| --- | --- | --- |
| neither the declared provider type nor the type mapping asked (the 0.1.0 code) | 1 | `AConversionDeclaredByItsProviderTypeAlone_IsRejectedToo`, `AColumnConvertedByItsProviderTypeAlone_IsRefused_NotReportedAsUnavailableStorage`, `AColumnTypeThatMakesEfConvertAColumn_IsRefused` |
| the type mapping asked of every property, not of the reader's columns | 1 | `AHostsShadowPropertiesThatEfConvertsByDefault_DoNotStopARead` |
| the named converter no longer asked of every property | 1 | `AQueryFilterOrAValueConverterOnTheAuditEntity_IsRejected` |
| the declared provider type no longer asked before the mapping | 1 | `ADeclaredProviderTypeOfAnotherType_IsAConversion_WithoutTheMapping` |
| any declared provider type refused, the property's own included | 1 | `AColumnsMapping_SaysWhetherItIsConverted_...`, `AMappingThatCannotBeBuiltWithoutDynamicCode_IsTakenAsUnconverted` |
| the exception of a mapping lookup not caught | 1 | `AMappingThatCannotBeBuiltWithoutDynamicCode_IsTakenAsUnconverted` |
| the exception caught whatever dynamic code support, or whatever its type | 2 | `AnyOtherFailureOfAMappingLookup_IsThrownAsItIs` |
| the nullable form of the property's own type counted as a conversion | 1 | `AProviderTypeThatIsTheNullableOfTheColumnsOwnType_DoesNotStopARead` |
| the call passes `true` for dynamic code support; the mapping asked with no catch, as before this change | 2 | `WithoutDynamicCode_TheReaderStillReadsWithTheCompiledModel` |

`WithoutDynamicCode_TheReaderStillReadsWithTheCompiledModel` runs the test assembly again (`TestSupport/ChildProgram.cs`, its entry point) with a runtimeconfig that switches dynamic code off, because the runtime reads that switch once per process: the checked-in compiled model then stores no type mapping and none can be built. Two edits of the call survive the suite: no provider type passed, because that model declares none and under JIT the mapping is built; and `false` for dynamic code support, which matters only when a lookup fails although dynamic code is supported, something no test brings about at the call. Run by hand on 29 December 2026 (linux-x64, SDK 10.0.116, ILCompiler 10.0.16, SQLite; the scratch programs were not kept): with a compiled model generated without the Native AOT option, a published host whose context has no conversion could read with 0.1.0's code, got `InvalidOperationException` from every read just before this change, and reads again with it, with the same output as 0.1.0's. A PostgreSQL context with `bigint` for the item ordinal, run with no server, was refused with a model for Native AOT; with a default one it was accepted under Native AOT and `StorageUnavailable` when trimmed, where the mapping throws `NullReferenceException`.

### EF Core writer mutations

Checked on 23 December 2026 in a scratch copy of the repository outside the working tree, one edit at a time, each built and run against the whole suite (warnings not as errors), each in the end killed by at least one test. Three survived the first run and exposed gaps: removing the early cancelled-token check (a redundant `WaitAsync` hid it, so the order "cancelled, then size, then admission" had no test), removing the last cancellation check before the save (the cancel in the test fired earlier), and accepting a zero `MaxConcurrentWrites` (the semaphore's own argument check threw the same exception type). Each got a test and was then killed. One edit hung the run (the semaphore never released): the tests carry `[Timeout]`, so a hang fails a test instead of the run. The groups, with a test that failed for one edit of each. The count of 77 was recorded when the pass ran; the table below lists 57 semicolon-separated clauses in 10 rows, and some clauses name more than one edit (for example "zero or infinite timeouts"), so the 77 cannot be reconstructed from the table or checked against it. Where this page needs one number it uses 57, which is what the table lists.

| Mutation | A test that failed |
| --- | --- |
| COMMITTED whatever the durability; NORMAL counted as durable; EXTRA not; no file check; the host assertion overriding SQLite; the PRAGMAs read on a second connection; another provider never or always durable | `OnASqliteFile_TheSynchronousSettingDecidesBetweenCommittedAndAccepted`, `AnInMemorySqliteDatabase_IsNeverCommitted_...`, `ForSqlite_TheHostAssertionCannotOverrideTheVerifiedSettings`, `TheSynchronousSetting_IsReadOnTheConnectionTheWriterSavesWith`, `AProviderOtherThanSqlite_...`, `EfAuditWriterBatteryTests` |
| No ambient-transaction check; it after the cancelled check; no context-transaction check; no missing-model check | `AnAmbientTransaction_Throws_BeforeAnythingElse_...`, `AContextThatAlreadyHasATransaction_...`, `AContextWhoseModelLacksTheAuditEntity_...` |
| Absent row reported FAILED; any existing row a duplicate; case-insensitive record comparison; no resolution; a resolved duplicate always COMMITTED; the read without its timeout; the scope left out of the key; a wider projection | `ASaveThatFailedWithNoRowStored_...`, `ARebuiltEventWithADifferentObservedAt_...`, `AKeyThatDiffersOnlyByCase_...`, `ARowThatLandedWithALostAcknowledgement_...`, `AResolutionReadThatHangs_...`, `TheResolutionRead_ProjectsOnlyTheRecordForTheKey_...` |
| Admission one too generous or absent; no early cancelled check; size off by one; a pre-dispatch failure UNKNOWN or `StorageUnavailable` for a cancellation; no check before the save; cancellation while waiting wrong; the slot never returned; one concurrent write only; the semaphore never released; a factory failure rethrown | `BeyondTheAdmissionLimit_...`, `ACancelledToken_IsCheckedBeforeTheSize_...`, `AnEventOverMaxEventBytes_...`, `AFactoryThatThrows_...`, `ACancellationBetweenCreatingTheContextAndTheSave_...`, `ACancellationWhileWaitingForASlot_...`, `ManyConcurrentWrites_...`, `MaxConcurrentWrites_IsHonoured_AndReached` |
| Command timeout truncated, missing on the save or on the read; zero or infinite timeouts; a negative waiting count; no size minimum; zero concurrency; an overflowing admission count; no `ef:` prefix; an unvalidated identity; `Durability` lowered | `ASubSecondCommandTimeout_...`, `TheCommandTimeout_IsAppliedToTheSave_...`, `ATimeout_MustBePositive_AndFitATimer`, `EfAuditWriterOptionsTests`, `TheLargestLimits_...`, `TheWriter_ReportsItsIdentityAndDurable_...`, `EveryRegisteredWriter_...` |
| Key order swapped; the fingerprint column not fixed width; the index changed; a column type set; a time index added; a length changed; the table renamed | `ThePrimaryKey_IsScopeThenEventId`, `TheColumns_AreExactlyTheDocumentedOnes_...`, `TheSecondaryIndexes_...` (formerly `TheOnlySecondaryIndex_...`), `NoColumnUsesAProviderSpecificTypeAConversionOrAProviderAnnotation`, `TheCreateScript_OnSqlite_...` |
| The row: upper-case or unpadded fingerprint, a short record, `none` instead of null, the outcome from the disposition, seconds for milliseconds, no item ordinal, another schema version; staging saving at once; no null guard | `TheFingerprint_IsSixteenLowerCaseHexCharacters_...`, `TheStoredRow_HasEveryColumnFilledFromTheEvent_...`, `TheRow_CarriesTheCanonicalNamesForEveryKindDispositionAndOutcome`, `Staging_TracksOneAddedRow_AndSavesNothing`, `Staging_RejectsNullArguments_...` |
| An EF Core type in a non-EF type; `Task.Run` or `EnsureCreated` in the writer; the memory writer annotated; an annotation removed from an entry point or the type parameter; `IsAotCompatible` removed | `NoTypeOutsideTheEfNamespace_...`, `TheEfCode_NeverCreatesAMigratesOrDeletesASchema_...`, `TheEfEntryPoints_CarryBothTrimAndAotAnnotations_...`, `TheEfWritersAndReadersTypeParameters_...`, `TheShippingProject_KeepsIsAotCompatibleOn_...` |
| The Sqlite provider referenced by the shipping project; an EF package hidden from consumers; a pin changed (the restore failed with NU1605, a build kill) | `TheShippingProject_HasExactlyTheThreeApprovedRuntimeDependencies_...`, `TheResolvedPackageGraph_GivesTheNuspecExactlyTheThreeApprovedPackages_...` |
| The EF page: a length, a nullability, a default, a limit, a key name changed, a receipt row removed | `TheEfSchemaTable_...`, `TheEfSettingsTable_...`, `TheLimitsTables_MatchTheConstantsInCode`, `TheEfPage_NamesTheTableTheKeyAndTheIndex_...`, `TheEfReceiptTable_...` |

### EF Core writer mutations, audit-correction pass

Each edit applied to a scratch copy, the named tests failed, the edit reverted. The "Edits" column counts the edits a row names (the rows sum to 10).

| Mutation | Edits | Killed by |
| --- | --- | --- |
| the `PRAGMA journal_mode` check removed from `IsDurableAsync` | 1 | `AnUnsafeJournalMode_WithSynchronousFull_IsAcceptedNotCommitted_AndTheRowIsStored` (the MEMORY and OFF rows), `TheJournalMode_IsReadOnTheConnectionTheWriterSavesWith` |
| `memory` added to the crash-safe list | 1 | the MEMORY row of the unsafe-mode test, `TheJournalMode_IsReadOnTheConnectionTheWriterSavesWith`, the `memory` and `MEMORY` rows of `OnlyTheFourJournalModesThatKeepARecoverableJournalCount_CaseInsensitively_AndAnythingElseDoesNot` |
| `wal` dropped from the crash-safe list | 1 | `TruncatePersistAndWal_WithSynchronousFullOrExtra_AreCommitted` (the WAL rows; the test was then `EachSafeJournalMode`, with one level), the `wal` and `WAL` rows of `OnlyTheFourJournalModesThatKeepARecoverableJournalCount_CaseInsensitively_AndAnythingElseDoesNot`, and the dispose-fault tests that expect COMMITTED |
| `DisposeQuietlyAsync` rethrows instead of swallowing (it survived the earlier pass) | 1 | `AContextThatFailsToDispose_AfterASuccessfulSave_DoesNotChangeTheReceiptOrEscape` (the exception escapes), `ContextsThatFailToDispose_OnTheSavePathAndTheResolutionPath_DoNotChangeAnIdenticalRetrysReceipt` and `ContextsThatFailToDispose_DoNotChangeAConflictReceipt` (the resolution read became UNKNOWN) |
| in `EfMigrationSample`: `kind` made nullable, the primary-key columns swapped, the index columns reordered | 3 | Two tests failed for each edit: the schema comparison, formerly `TheMigrationSample_BuildsTheSameSqliteSchemaAsEnsureCreatedFromTheModel`, and the page comparison, formerly `TheEfPagesMigrationBlock_IsTheCompiledSampleInEfMigrationSample` (the sample was a hand-written `CreateTable` then) |
| the line `command.CommandTimeout = _commandTimeoutSeconds;` removed from `IsDurableAsync` | 1 | `ADurabilityCheckBlockedByAnotherConnectionsLock_WaitsOnlyAsLongAsTheCommandTimeout_ThenIsFailedAsStorageUnavailable_BecauseNothingWasStored` (the wait was 30,102 ms against a limit of 10,000) |
| a `PRAGMA journal_mode` read that throws is treated as crash safe | 1 | the `PRAGMA journal_mode` row of `ADurabilityPragmaThatThrows_IsFailedAsStorageUnavailable_NeverTreatedAsDurable_AndNothingIsStored` (it survived while the only way to fail the read was a locked database, where `PRAGMA database_list` fails next) |
| benchmark: the explicit mode pragma replaced by a constant `delete` | 1 | not a test: the setup assertion threw for the `wal` parameter ("The effective settings are journal_mode=delete ... needs journal_mode=wal"), shown by a short unmeasured smoke run of `Setup`, `BuildFreshEvents`, three `Write` calls and `Cleanup`, not a benchmark run |

### SQLite delete journal mutations

Checked on 29 December 2026, one edit to `IsDurableAsync` at a time, against `EfAuditWriterJournalModeTests` and the remedy sample test. The new tests failed on the writer as it was.

| Mutation | Killed by |
| --- | --- |
| the `delete` condition removed | the `FULL` row of `ADeleteJournal_IsCommittedOnlyWithSynchronousExtra_AndSoIsARetry` and `EfSqliteRemedySamples_GiveCommittedOnATableAddedToAnExistingDatabase_WhichIsAcceptedAsItStands` |
| the condition applied to every journal mode | the `FULL` rows of `TruncatePersistAndWal_WithSynchronousFullOrExtra_AreCommitted` |
| the condition applied to `delete` at either level | the `EXTRA` row of the `delete` test and the remedy sample test |

### SQLite table location mutations

Checked on 29 December 2026, one edit to the writer at a time, against `EfAuditWriterTableLocationTests` and the temporary database test. The tests of the new rule failed on the writer as it was.

| Mutation | Killed by |
| --- | --- |
| `temp` not looked at | `ATemporaryTableOfTheSameName_ShadowsTheTableInMain_AndIsAccepted`, `ATemporaryViewOfTheSameName_ThatSendsTheRowElsewhere_IsAccepted` |
| `main` not looked at | both rows of `ATableOnlyInAnAttachedFile_IsAccepted_WhateverThatDatabasesSettings_AndSoIsARetry`, `ATableOnlyInAnAttachedInMemoryDatabase_IsAccepted`, the attached row of `ARenamedTable_IsLookedUpByTheNameInTheModel` |
| the name `web3_audit_events` in place of the model's | the main row of `ARenamedTable_IsLookedUpByTheNameInTheModel`, `ATableWhoseNameDiffersFromTheModelOnlyInCase_IsTheSameTable` |
| the file not required | `ATemporarySqliteDatabase_WhoseSettingsBothCount_IsNeverCommitted_BecauseItHasNoFile` |

### Unsaved changes on the factory's context

Checked on 29 December 2026. On the writer without the check, the four rows of `AContextWithChangesThatAreNotSaved_IsDisposedAndRejected_BeforeAnythingIsStored` (added, modified, not yet detected, deleted) failed: no exception, and the change was committed. The two rows of `AContextThatOnlyTracksWhatTheSaveWouldNotWrite_IsUsed` hold behaviour that does not change: both failed with `ChangeTracker.Entries().Any()` in place of `HasChanges()`, and the second with a `DetectChanges()` call before it. Both rows of `AChangeDetectionThatThrows_StoresNothing` failed without the check. `ATriggerOfTheHosts_ThatDropsTheInsertWithoutAnError_IsNotSeen` and `ADroppedInsert_IsUnknown_UnlessAnInterceptorSuppressesTheConcurrencyError` pin limits of the zero-row rule and hold behaviour that does not change.

### A save that reports no row written

Checked on 29 December 2026. On the writer without the rule the tests failed with COMMITTED or ACCEPTED / `Retained`: every row of `ASaveThatReportsNoRowWritten_AndStoredNone_IsUnknown`, `ASaveThatReportsNoRowWritten_AndStoredIt_IsSettledByTheRead`, `ASuppressedSaveOverAStoredRow_IsADuplicateRetryOrAConflict`, `ASaveThatReportsNoRowWritten_IsAWarning_WithNoException`, and on PostgreSQL both rows of `ASaveInterceptorOfTheHosts_ThatSuppressesTheSave_IsUnknown`, `WithTheStrictCheck_ARowStoredByASaveThatReportsNone_IsCommittedAndFound` and the suppressed second attempt of `WithARetryingStrategy_TheLastAttemptSaysWhetherARowWasWritten`.

One edit at a time, then restored:

| Mutation | Killed by |
| --- | --- |
| a result of zero taken as written, default path (`>= 0`) | every row of `ASaveThatReportsNoRowWritten_AndStoredNone_IsUnknown`, `ASaveThatReportsNoRowWritten_AndStoredIt_IsSettledByTheRead`, `ASuppressedSaveOverAStoredRow_IsADuplicateRetryOrAConflict` |
| the number not looked at with the strict check | the strict row of `ASaveInterceptorOfTheHosts_ThatSuppressesTheSave_IsUnknown`, `WithTheStrictCheck_ARowStoredByASaveThatReportsNone_IsCommittedAndFound` |
| a row written by any attempt counted | the suppressed second attempt of `WithARetryingStrategy_TheLastAttemptSaysWhetherARowWasWritten` |
| the transaction rolled back when no row is reported | `WithTheStrictCheck_ARowStoredByASaveThatReportsNone_IsCommittedAndFound`, the suppressed first attempt of `WithARetryingStrategy_TheLastAttemptSaysWhetherARowWasWritten` |

### Canonical encoder mutation, audit-correction pass

| Mutation | Edits | Killed by |
| --- | --- | --- |
| `AuditCanonicalEncoder.Write` allocates a 16-byte array per call | 1 | `WritingTheRecord_AllocatesNothing` (40,000 bytes in every batch of 1,000 calls) |

### Flow test mutations

Checked on 24 December 2026 in a scratch copy of the repository outside the working tree, one edit at a time, against `WriterBackedFlowTests` (the build run with warnings not as errors), each killed by at least one test. The table lists 7 edits:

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

### Documentation test mutations

Edits to the pages, the code or the sample files, applied one at a time to a scratch copy against the documentation tests as they were when the pass ran (recorded in run logs that are not kept in the repository). The table lists 40 distinct edits (one edit was run twice and is listed once): 37 killed, 3 survived. The survivors are named, not hidden: the tests do not check the rule texts, the "When" column or the performance figures, as [the documentation index](../README.md#what-the-tests-check-in-these-pages) says.

| Mutation | Result | A test that failed |
| --- | --- | --- |
| the EF page's durability numbers changed | killed | `TheSynchronousLevelsThePagesName_AreExactlyTheOnesThatGiveCommitted_AndTheOthersGiveAccepted` |
| the durable-evidence page's numbers changed | killed | the same test |
| the README names the wrong pair of levels | killed | the same test |
| the JSONL page: a file exactly `MaxFileAge` old is kept, changed to deleted | **survived** | none: the rule text is not checked |
| the JSONL receipt table's "When" text changed | **survived** | none: the column is not checked |
| a receipt table's stored column wrong in a FAILED row | killed | `TheStoredColumn_OfEveryReceiptTable_AgreesWithTheStatusAndReason` |
| a receipt table's stored column wrong in an ACCEPTED row | killed | the same test |
| a package README anchor changed | killed | `EveryRelativeLink_ResolvesToAFileAndAHeading_AndRepoUrlsToALocalFileAndItsHeading` |
| a package README blob path changed | killed | the same test |
| a figure on the performance page changed | **survived** | none: the figures are not checked |
| a `cs` fence with changed code | killed | `EveryCSharpBlock_IsACompiledSample_AndEverySampleIsUsed` |
| a `C#` fence whose marker was removed | killed | the same test |
| a `python` fence | killed | the same test and `EveryFence_HasAKnownLanguage_SoNoCSharpBlockEscapesTheSampleCheck` |
| a `csharp title` fence with an edited body | killed | `EveryCSharpBlock_IsACompiledSample_AndEverySampleIsUsed` |
| a Unix home path in a page | killed | `Documents_ContainNoLocalPathsOrAttributionOrEmoji` |
| a temporary path in a page | killed | the same test |
| a Windows path in a page | killed | the same test |
| an attribution trailer in a page | killed | the same test |
| a vendor name in a page | killed | the same test |
| a stale test name in the documentation index | killed | `EveryTestNameTheDocsMention_ExistsInTheTestSources` |
| a stale test name in an invariant's "Held by" line | killed | the same test |
| a truncated test-name prefix | killed | the same test |
| an extra unchecked block in a `cs` fence | killed | `EveryCSharpBlock_IsACompiledSample_AndEverySampleIsUsed` |
| an extra unchecked block in a `c#` fence | killed | the same test |
| an extra unmarked `csharp` fence with a title | killed | the same test |
| an extra fence with no language | killed | `EveryFence_HasAKnownLanguage_SoNoCSharpBlockEscapesTheSampleCheck` |
| the event reference's limit 64 changed to 65 | killed | `TheLimitsTables_MatchTheConstantsInCode` |
| a multibyte table's ASCII row changed | killed | `TheMultibyteSizeTable_AsciiRows_MatchTheCode` |
| the seed-phrase marker removed from the code | killed | `CredentialMarkers_AreRejectedInIdentifiersAndReferences_ButNotInCodes`, `TheCredentialMarkersThePrivacyPageLists_AreTheMarkersInCode_AndEachIsRejectedInAnIdentifierButNotACode` |
| the private-key marker removed from the code | killed | the same two tests |
| a marker (password) removed from the code | killed | the same two tests and others |
| the privacy page drops the seed-phrase marker from its list | killed | `TheCredentialMarkersThePrivacyPageLists_AreTheMarkersInCode_AndEachIsRejectedInAnIdentifierButNotACode` |
| the EF writer reads the transaction and the model inside the inner `try` (so the failures become receipts) | killed | `AContextWithNoProviderConfigured_ThrowsInvalidOperationThroughTheReturnedTask_NotAReceipt`, `AContextThatAlreadyHasATransaction_IsDisposedAndRejected_BeforeAnythingIsStored` and `AContextWhoseModelLacksTheAuditEntity_IsRejectedLoudly_NotReportedAsStorageUnavailable` (first recorded as surviving because it was run against one test only; a review re-ran it against the EF test classes) |
| a guard against the blank-looking letters added to the code | killed | formerly `TheBlankLookingLetters_TheEventReferenceNamesAsAKnownLimit_AreStillAccepted` (as designed: the page and the test had to change with the rule; the guard is now in the code) |
| the memory writer checks size before the key | killed | `AnOversizedEventWhoseKeyWasWritten_IsAConflictInMemoryAndJsonl_ButTooLargeInEf` |
| the JSONL writer checks size before the key | killed | the same test |
| the JSONL writer checks the cancelled token before admission | killed | `APreCancelledToken_WhileTheWriterIsSaturated_IsSaturatedInJsonl_ButCancelledInEf` |
| the EF writer has no cancelled check before admission | killed | the same test |
| the EF writer checks size only after the database | killed | `AnOversizedEventWhoseKeyWasWritten_IsAConflictInMemoryAndJsonl_ButTooLargeInEf` and `AnOversizedEventWithANewKey_IsTooLarge_InEveryWriter` |
| the memory writer looks up a pre-cancelled retry first | killed | `APreCancelledRetryOfAStoredEvent_IsCancelled_InEveryWriter_BeforeAnyKeyLookup` |

Run against the documentation tests as they are at the last commit, the edits to the durability numbers, the stored column, a package README anchor, a temporary path, a stale test name, an extra block in a `cs` and in a `c#` fence, two credential markers and the limit 64 to 65 all survived; only a changed C# block and a `python` fence were killed. That is the gap the stronger tests close.

### Workflow test mutations

This section and the next two record rules of `WorkflowTests` that one exact comparison of both files has since replaced ([below](#exact-workflow-text-package-check-and-release-mutations)). The names of tests that no longer exist are written without code formatting.

Eleven edits to a copy of the workflow files, applied one at a time against `WorkflowTests` (the in-suite mutation check was left out of these runs), on 25 December 2026. Each edit failed the test named, and the files were restored afterwards. The suite also holds `TheRule_FailsWhenItsMutationIsApplied` (45 edits applied in memory to the real text today), so the text rules stay checked. The two scripts that decide what is published are checked by running them: see the next section.

| Mutation | Result | A test that failed |
| --- | --- | --- |
| the checkout action's commit replaced by `v7` | killed | `EveryAction_IsPinnedToACommit_WithAVersionComment` |
| `id-token: write` added to the gates job | killed | `Permissions_AreContentsRead_AndIdTokenWriteIsOnTheReleasePublishJobOnly` |
| `environment: production` removed | killed | ThePublishJob_NeedsTheGates_RunsOnlyForAReleaseEvent_UsesProduction_AndRunsNoPackageCode |
| the release tag expression put into a `run:` script | killed | `NoRunBlock_ContainsAnExpression_SoUntrustedTextReachesScriptsOnlyThroughEnv` (and the on-`main` guard test, because the edit replaced the guard's argument) |
| the NuGet login step moved after the push steps | killed | ThePublishJob_ChecksTheRecord_ThenLogsIn_ThenPushes_AndTheGatesNeverPublish |
| a second secret added | killed | TheOnlySecret_IsNuGetUser_ReadOnceByTheLoginStep_AndNeverByCi |
| `ci.yml` runs on `windows-latest` | killed | EveryJob_RunsOnUbuntu2404_BecauseOnlyLinuxX64IsVerified |
| the release trigger replaced by a `v*` tag push | killed | TheTriggers_AreThePushToMainPullRequestAndManualRunForCi_AndAPublishedReleaseAndManualRunForRelease |
| `/p:Version=9.9.9` added to the pack command | killed | TheVersion_ComesFromThePropsFile_AndNoCommandOverridesIt |
| the publish job's condition loses `github.event_name == 'release'` | killed | ThePublishJob_NeedsTheGates_RunsOnlyForAReleaseEvent_UsesProduction_AndRunsNoPackageCode |
| the on-`main` check replaced by another command | killed | TheGatesJob_ChecksTheCheckedOutCommitIsTheReleaseCommit_AndOnMain_ForReleaseEventsOnly (the test has since been renamed, because the guard grew a second check) |

### Workflow test mutations, independent-review pass

An independent review of the workflows applied 30 edits (on 25 December 2026): 10 were killed by a test of the rule, 3 were killed only by accident (a precondition of the in-suite mutation check failed, not the rule) and 17 survived. The review's findings name 20 of its edits that the tests did not properly kill (17 survived, 3 were killed only by accident); this pass re-applied 17 of the 20 (the first block below) and added 19 edits of its own (the second block). The review's per-edit list was not available to this pass. Two of the edits not re-applied here were named by the second review round and are re-applied in [the next section](#workflow-test-mutations-second-review-round): the `find` contents check removed from the verify step (it changed no behaviour while the pushes name explicit files, and is now pinned) and `dotnet-version: 10.0.x` (the Check SDK band step catches it at run time, and the tests now pin it). The third is not identified in what this pass was given. The review's other 10 edits were killed properly and are not re-applied. Each edit was applied to the files in a scratch copy, one at a time, against all of `WorkflowTests` and `CheckPackageScriptTests` except the in-suite mutation check (which fails on any changed file for the wrong reason), and the files were restored afterwards. Every edit was killed by a test of its own, in a run made after the test code was final; the same tests pass on the unmutated files.

| Mutation | Result | A test that failed |
| --- | --- | --- |
| **Review survivors, now killed** | | |
| the publish job's `if` gains `\|\| always()` | killed | ThePublishJob_NeedsTheGates_RunsOnlyForAReleaseEvent_UsesProduction_AndRunsNoPackageCode |
| the clause `&& needs.gates.outputs.version != ''` removed from the publish job's `if` | killed | ThePublishJob_NeedsTheGates_RunsOnlyForAReleaseEvent_UsesProduction_AndRunsNoPackageCode |
| the tag comparison made a prefix match (`!= "$props_version"*`) | killed | `TheVersionStep_AcceptsOnlyATagThatEqualsThePropsVersion_AndNeverRunsTheTagText` |
| the whole tag-equals-props `if` block deleted from the version step | killed | `TheVersionStep_AcceptsOnlyATagThatEqualsThePropsVersion_AndNeverRunsTheTagText` |
| a `curl \| sh` step added to the publish job | killed | ThePublishJob_NeedsTheGates_RunsOnlyForAReleaseEvent_UsesProduction_AndRunsNoPackageCode |
| `\|\| github.event_name == 'workflow_dispatch'` added to the publish job's `if` | killed | ThePublishJob_NeedsTheGates_RunsOnlyForAReleaseEvent_UsesProduction_AndRunsNoPackageCode |
| the line that compares `RECORD_SHA256` with the record deleted from the verify step | killed | ThePublishJob_ChecksTheRecord_ThenLogsIn_ThenPushes_AndTheGatesNeverPublish |
| `id-token: "write"` (quoted) in a `permissions:` block of the gates job | killed | TheGatesJob_HasNoPermissionsEnvironmentOrIdToken_SoNothingItRunsCanReachTheOidcTokenOrTheUserSecret |
| `environment: production` added to the gates job | killed | TheGatesJob_HasNoPermissionsEnvironmentOrIdToken_SoNothingItRunsCanReachTheOidcTokenOrTheUserSecret |
| `NUGET_API_KEY` set in the publish job's job-level `env:` | killed | TheApiKey_IsReadOnlyByTheTwoPushSteps |
| the record step omits the `.snupkg` | killed | TheGatesJob_RecordsBothPackages_ExportsTheRecordHash_AndUploadsThePackagesAndTheRecord |
| the job output `package-record-sha256` wired to another step | killed | TheGatesJob_RecordsBothPackages_ExportsTheRecordHash_AndUploadsThePackagesAndTheRecord |
| the upload path list drops `package-hashes.sha256` | killed | TheGatesJob_RecordsBothPackages_ExportsTheRecordHash_AndUploadsThePackagesAndTheRecord |
| the on-`main` guard step's `if` changed to `== 'never'` | killed | TheGatesJob_ChecksTheCheckedOutCommitIsTheReleaseCommit_AndOnMain_ForReleaseEventsOnly |
| the on-`main` guard step's `if` removed | killed | TheGatesJob_ChecksTheCheckedOutCommitIsTheReleaseCommit_AndOnMain_ForReleaseEventsOnly |
| the nuspec id and version loop of `check-package.sh` covers the `.nupkg` only (a `.snupkg` nuspec version is not checked) | killed | `CheckPackageScriptTests.APackageThatBreaksARule_IsRefused` |
| the nuspec id check removed from `check-package.sh` | killed | `CheckPackageScriptTests.APackageThatBreaksARule_IsRefused` |
| **Added by this pass** | | |
| the guard's `HEAD` equals `GITHUB_SHA` check disabled (`if false`) | killed | TheGatesJob_ChecksTheCheckedOutCommitIsTheReleaseCommit_AndOnMain_ForReleaseEventsOnly and `TheMainGuardStep_AcceptsOnlyTheCheckedOutReleaseCommitThatIsOnMain` |
| the guard's ancestor check replaced by another command | killed | TheGatesJob_ChecksTheCheckedOutCommitIsTheReleaseCommit_AndOnMain_ForReleaseEventsOnly and `TheMainGuardStep_AcceptsOnlyTheCheckedOutReleaseCommitThatIsOnMain` |
| the version step passes the tag through `eval` | killed | `TheVersionStep_AcceptsOnlyATagThatEqualsThePropsVersion_AndNeverRunsTheTagText` |
| the version step's manual-run branch never taken | killed | `TheVersionStep_AcceptsOnlyATagThatEqualsThePropsVersion_AndNeverRunsTheTagText` |
| the props SemVer check removed from the version step | killed | `TheVersionStep_AcceptsOnlyATagThatEqualsThePropsVersion_AndNeverRunsTheTagText` |
| the tag SemVer check removed from the version step (the equality check kept) | killed | `TheVersionStep_AcceptsOnlyATagThatEqualsThePropsVersion_AndNeverRunsTheTagText` |
| every `v` removed from the tag (`${TAG_NAME//v/}`) | killed | `TheVersionStep_AcceptsOnlyATagThatEqualsThePropsVersion_AndNeverRunsTheTagText` |
| `[vV]` removed from the front of the tag | killed | `TheVersionStep_AcceptsOnlyATagThatEqualsThePropsVersion_AndNeverRunsTheTagText` |
| the tag version passed through an unquoted `echo` | killed | `TheVersionStep_AcceptsOnlyATagThatEqualsThePropsVersion_AndNeverRunsTheTagText` |
| the job output `version` wired to `package-version` | killed | TheGatesJob_RecordsBothPackages_ExportsTheRecordHash_AndUploadsThePackagesAndTheRecord |
| `permissions: { "id-token": write }` (flow style) in the gates job | killed | TheGatesJob_HasNoPermissionsEnvironmentOrIdToken_SoNothingItRunsCanReachTheOidcTokenOrTheUserSecret |
| `NUGET_API_KEY` set in the env of the "Show the dotnet CLI" step | killed | TheApiKey_IsReadOnlyByTheTwoPushSteps |
| the `sha256sum --check --strict package-hashes.sha256` line deleted from the verify step | killed | ThePublishJob_ChecksTheRecord_ThenLogsIn_ThenPushes_AndTheGatesNeverPublish |
| another action added to the publish job | killed | ThePublishJob_NeedsTheGates_RunsOnlyForAReleaseEvent_UsesProduction_AndRunsNoPackageCode |
| the README comparison removed from `check-package.sh` | killed | `CheckPackageScriptTests.APackageThatBreaksARule_IsRefused` |
| the licence expression check removed | killed | `CheckPackageScriptTests.APackageThatBreaksARule_IsRefused` |
| the `packageTypes` check removed | killed | `CheckPackageScriptTests.APackageThatBreaksARule_IsRefused` |
| the nuspec id and version loop covers the `.snupkg` only | killed | `CheckPackageScriptTests.APackageThatBreaksARule_IsRefused` |
| the licence expression matched as `GPL-3.0` (so `GPL-3.0-or-later` passes) | killed | `CheckPackageScriptTests.APackageThatBreaksARule_IsRefused` |

Before the guard and the script were changed, the new tests failed on the old text for the stated reason: the two guard scenarios in which the checked-out commit is not the release commit exited 0 where 1 was required (the tag-move race), and three new data rows (the README differs, the licence expression differs, a `packageTypes` element is present) made `check-package.sh` exit 0 where 1 was required. The data rows for a differing nuspec id (in the `.nupkg`) and a differing nuspec version in the `.snupkg` pass on the old script too: they exist to kill the two script edits above. One edit of the pass was an equivalent mutant and is not counted: `${TAG_NAME##v}` for `${TAG_NAME#v}` (the longest match of a one-character pattern is that character).

### Workflow test mutations, second review round

A second independent review found that the publish job's steps were pinned only by their first line, that the gates job and `ci.yml` were not pinned at all, and that a few details survived (the concurrency group, the `find` check, the SDK band). Every edit below except the last row was first applied to the files with the tests as they were before this round, and each survived, with two exceptions (the last row is a new test): the first form of the "Show the dotnet CLI" edit (it named `NUGET_API_KEY`, which the key rule caught) was replaced by a form that does not, and removing the package-check step from `ci.yml` failed an unrelated rule (the version rule, which looks for `-getProperty:Version` in that step). Then the tests below were written (the whole publish step texts, the gates job and `ci.yml` as ordered pipelines with no `continue-on-error`, `|| true` or `set +e` anywhere, the concurrency group) and the edits were applied again, one at a time, to a scratch copy against all of `WorkflowTests` and `CheckPackageScriptTests` except the in-suite mutation check. Each was killed by a test of its own, and the same tests pass on the real files. The last row is an edit to the test helper, run by hand with a rebuild. The two edits the first review pass did not re-apply, the `find` check and `dotnet-version: 10.0.x`, are rows 7 and 26.

| Mutation | Result | A test that failed |
| --- | --- | --- |
| the package push's `--source` changed to another host | killed | ThePublishJob_NeedsTheGates_RunsOnlyForAReleaseEvent_UsesProduction_AndRunsNoPackageCode |
| the symbols push's `--source` changed to another host | killed | ThePublishJob_NeedsTheGates_RunsOnlyForAReleaseEvent_UsesProduction_AndRunsNoPackageCode |
| the "Show the dotnet CLI" step runs a `python3 -c` that sends the environment to another host | killed | ThePublishJob_NeedsTheGates_RunsOnlyForAReleaseEvent_UsesProduction_AndRunsNoPackageCode |
| `--no-symbols` removed from the package push | killed | ThePublishJob_NeedsTheGates_RunsOnlyForAReleaseEvent_UsesProduction_AndRunsNoPackageCode |
| the download step's `path` changed to `.` | killed | ThePublishJob_NeedsTheGates_RunsOnlyForAReleaseEvent_UsesProduction_AndRunsNoPackageCode |
| a second input (`token-service-url`) added to the `NuGet/login` step | killed | ThePublishJob_NeedsTheGates_RunsOnlyForAReleaseEvent_UsesProduction_AndRunsNoPackageCode |
| the `find` contents check removed from the verify step | killed | ThePublishJob_NeedsTheGates_RunsOnlyForAReleaseEvent_UsesProduction_AndRunsNoPackageCode |
| the symbols push's `--api-key` changed to a literal | killed | ThePublishJob_NeedsTheGates_RunsOnlyForAReleaseEvent_UsesProduction_AndRunsNoPackageCode |
| the publish concurrency group made unique per run | killed | ThePublishJob_NeedsTheGates_RunsOnlyForAReleaseEvent_UsesProduction_AndRunsNoPackageCode |
| the "Check the package" step removed from the gates job | killed | TheGatesJob_RunsTheSdkBandRestoreBuildBothTestRunsTheVulnerableCheckPackAndCheck_InOrder_AndNothingSwallowsAFailure |
| the "Test" step removed from the gates job | killed | TheGatesJob_RunsTheSdkBandRestoreBuildBothTestRunsTheVulnerableCheckPackAndCheck_InOrder_AndNothingSwallowsAFailure |
| the gates job's vulnerable-package check ends in `exit 0` | killed | TheGatesJob_RunsTheSdkBandRestoreBuildBothTestRunsTheVulnerableCheckPackAndCheck_InOrder_AndNothingSwallowsAFailure |
| `continue-on-error: true` on the gates job's "Check the package" step | killed | TheGatesJob_RunsTheSdkBandRestoreBuildBothTestRunsTheVulnerableCheckPackAndCheck_InOrder_AndNothingSwallowsAFailure |
| the gates job's build command ends in `\|\| true` | killed | TheGatesJob_RunsTheSdkBandRestoreBuildBothTestRunsTheVulnerableCheckPackAndCheck_InOrder_AndNothingSwallowsAFailure |
| the "Pack" step removed from the gates job | killed | TheGatesJob_RunsTheSdkBandRestoreBuildBothTestRunsTheVulnerableCheckPackAndCheck_InOrder_AndNothingSwallowsAFailure |
| the gates job's invariant-globalization variable set to "0" | killed | TheGatesJob_RunsTheSdkBandRestoreBuildBothTestRunsTheVulnerableCheckPackAndCheck_InOrder_AndNothingSwallowsAFailure |
| the "Restore" step removed from the gates job | killed | TheGatesJob_RunsTheSdkBandRestoreBuildBothTestRunsTheVulnerableCheckPackAndCheck_InOrder_AndNothingSwallowsAFailure |
| `continue-on-error: true` on the "Push the symbols" step | killed | TheGatesJob_RunsTheSdkBandRestoreBuildBothTestRunsTheVulnerableCheckPackAndCheck_InOrder_AndNothingSwallowsAFailure and ThePublishJob_NeedsTheGates_RunsOnlyForAReleaseEvent_UsesProduction_AndRunsNoPackageCode |
| the vulnerable-package step removed from `ci.yml` | killed | Ci_RunsTheSdkBandRestoreBuildBothTestRunsTheVulnerableCheckAndThePackageCheck_InOrder_AndNothingSwallowsAFailure |
| the "Pack and check the package" step removed from `ci.yml` | killed | Ci_RunsTheSdkBandRestoreBuildBothTestRunsTheVulnerableCheckAndThePackageCheck_InOrder_AndNothingSwallowsAFailure |
| the invariant-globalization test step removed from `ci.yml` | killed | Ci_RunsTheSdkBandRestoreBuildBothTestRunsTheVulnerableCheckAndThePackageCheck_InOrder_AndNothingSwallowsAFailure |
| `ci.yml`'s vulnerable-package check ends in `exit 0` | killed | Ci_RunsTheSdkBandRestoreBuildBothTestRunsTheVulnerableCheckAndThePackageCheck_InOrder_AndNothingSwallowsAFailure |
| `continue-on-error: true` on `ci.yml`'s "Test" step | killed | Ci_RunsTheSdkBandRestoreBuildBothTestRunsTheVulnerableCheckAndThePackageCheck_InOrder_AndNothingSwallowsAFailure |
| `ci.yml`'s package check ends in `\|\| true` | killed | Ci_RunsTheSdkBandRestoreBuildBothTestRunsTheVulnerableCheckAndThePackageCheck_InOrder_AndNothingSwallowsAFailure |
| the "Build" step removed from `ci.yml` | killed | Ci_RunsTheSdkBandRestoreBuildBothTestRunsTheVulnerableCheckAndThePackageCheck_InOrder_AndNothingSwallowsAFailure |
| `dotnet-version: 10.0.1xx` loosened to `10.0.x` in `release.yml` | killed | TheGatesJob_RunsTheSdkBandRestoreBuildBothTestRunsTheVulnerableCheckPackAndCheck_InOrder_AndNothingSwallowsAFailure |
| `dotnet-version: 10.0.1xx` loosened to `10.0.x` in `ci.yml` | killed | Ci_RunsTheSdkBandRestoreBuildBothTestRunsTheVulnerableCheckAndThePackageCheck_InOrder_AndNothingSwallowsAFailure |
| the `[[ "$sdk" == 10.0.1* ]]` line removed from `release.yml` | killed | TheGatesJob_RunsTheSdkBandRestoreBuildBothTestRunsTheVulnerableCheckPackAndCheck_InOrder_AndNothingSwallowsAFailure |
| the `[[ "$sdk" == 10.0.1* ]]` line removed from `ci.yml` | killed | Ci_RunsTheSdkBandRestoreBuildBothTestRunsTheVulnerableCheckAndThePackageCheck_InOrder_AndNothingSwallowsAFailure |
| the `GITHUB_ACTIONS` check in `TestProcess.RequireOnPath` made to never match (needs a rebuild: run by hand) | killed | `AMissingTool_FailsOnGitHubActions_AndSkipsElsewhere` |

### Release check mutations: conditions, shell and tag counting

Thirteen edits to the workflows and two to `check-package.sh`, applied one at a time in a scratch copy against all of `WorkflowTests` and `CheckPackageScriptTests` except the in-suite mutation check (28 December 2026). All 15 left the earlier tests green; each is now killed by the test of its own rule. The workflow edits: `if: false` on the gates job's test, vulnerable-package and package-check steps and on `ci.yml`'s test step; a condition on the `ci.yml` job; the default shell removed from either workflow; a `paths-ignore` filter or another push branch in `ci.yml`; `contents: write` with a trailing comment on the publish job; `env` or `defaults` added to the publish job; `BASH_ENV` in the workflow `env`. The script edits: the `.snupkg` file name check and its entry list check removed. Separately, the data rows for a fourth dependency or a second group on an approved tag's line, and for a dependency tag broken after its name, failed on the script while it counted lines, and the row for a nuspec with no dependency group fails when the `|| true` of the counts is removed.

A review of those rules then found that they only looked for expected lines. A further 14 workflow edits each left them green and are now refused: in a `run:` script, `--list-tests`, `|| :`, `exit 0`, `set +o errexit`, emptying the vulnerability log before it is read, a comment line that folds a `>` script away, and a command continued on the line after `run:`; a `ref:` on either checkout; `BASH_ENV` in a step's or a job's `env`; and `SHELLOPTS` (with `noexec` a script exits 0 having run nothing). The expected `run:` scripts are written out in `WorkflowTests.Scripts.cs` and `PublishSteps`, so a change to a script is made there too. `check-package.sh` also compared the `wc` counts as text, which refused a sound package where `wc` pads them; it compares numbers now.

### Exact workflow text, package check and release mutations

Checked on 30 December 2026 on Linux. The earlier workflow rules looked for expected lines and forbidden words, so a form they did not look for passed: an `env` entry on a step, a step in flow style, an extra pinned action, a `container:` with options. `EveryCodeLineOfBothWorkflows_IsTheExpectedOne` compares every code line instead, and `TheRule_FailsWhenItsMutationIsApplied` holds one mutation for each of those forms and for the lone line-break characters.

| Mutation | Caught by |
| --- | --- |
| `check-package.sh` as before: no check of the repository, the dependency `exclude`, the XML documentation, the DLL's informational version or the pdb (11 broken packages passed) | the rows of `APackageThatBreaksARule_IsRefused` |
| the large tier run without `AUDITING_PG_HEAVY` with the earlier command: 4 skipped, exit 0 | with `-- RunConfiguration.TreatNoTestsAsError=true MSTest.MapInconclusiveToFailed=true`: 4 failed, exit 1 |
| a filter that selects no test, earlier command: exit 0 | the same settings: exit 1 |
| the reaper image set to the tag alone | `TheReaper_RunsFromTheImagePinnedByDigest` |
| the publish job's `if` started with `always() &&`, and `continue-on-error: true` on the `gates` job, each in `release.yml` and in the expected text (all of `WorkflowTests` passed before) | `ThePublishJob_WaitsForBothJobs_UsesProduction_AndRunsNoPackageCode` and `NeitherWorkflow_ForgivesAFailure`; rows of `TheRule_FailsWhenItsMutationIsApplied` hold these, a step-level `if`, a continued condition and `continue-on-error` in `ci.yml` |
| `[Ignore]` on a large test (passed before) or on its class, `[OSCondition]` on a large test, `IgnoreMessage` on a data row of one | `TheCategoryTheHeavyJobSelects_IsTheCategoryOfAtLeastOneTest` |
| the version step as before: a release tag without the `v` accepted | the row for the tag `0.1.0` of `TheVersionStep_AcceptsOnlyATagThatEqualsThePropsVersion_AndNeverRunsTheTagText` |

Testcontainers 4.17.0 already starts its reaper from the digest that `PostgresServer.ReaperImage` states, so that test passes without the assignment: the constant keeps the digest in this repository, and moves when the package does.

### Record parser mutations

One edit at a time on `AuditCanonicalParser.cs`, rebuilt after each, in a scratch copy. 19 edits, each killed by the named test. The size-limit edit first survived and was killed by a test added for it.

| Mutation | A test that failed |
| --- | --- |
| Accept without comparing bytes | `EveryTruncationOfARecord_IsCorrupt` |
| Publish the event before comparing | `ANonCanonicalSpelling_IsCorrupt` |
| Later version treated as current | `ALaterSchemaVersion_IsUnsupported_AndNothingElseIsInterpreted` |
| Current version treated as later | `EveryShapeOfValidAsciiEvent_ParsesBackToAnEqualEvent` |
| Any byte may follow a later version | `AVersionThatIsNotAPlainLaterNumber_IsCorrupt` |
| Size limit applied before the version | `ALaterSchemaVersion_IsUnsupported_AndNothingElseIsInterpreted` |
| Constructor rejection escapes | `AValueTheConstructorRejects_IsCorrupt_AndNothingIsThrown` |
| Digit cap removed | `AVersionThatIsNotAPlainLaterNumber_IsCorrupt` |
| Leading zero accepted | `AVersionThatIsNotAPlainLaterNumber_IsCorrupt` |
| List overflow unchecked | `AListBeyondItsLimit_IsCorrupt_AndNothingIsThrown` |
| Name tables include "none" | `EveryShapeOfValidAsciiEvent_ParsesBackToAnEqualEvent` |
| `withheld` ignored | `EveryShapeOfValidAsciiEvent_ParsesBackToAnEqualEvent` |
| Optional members out of order | `EveryShapeOfValidAsciiEvent_ParsesBackToAnEqualEvent` |
| Gap codes dropped | `EveryShapeOfValidAsciiEvent_ParsesBackToAnEqualEvent` |
| List stops after one element | `EveryShapeOfValidAsciiEvent_ParsesBackToAnEqualEvent` |
| One extra string per record | `Parsing_AllocatesNoMoreThanBuildingTheEventFromNewStrings` |
| The result's zero value means success | `TheResultsZeroValue_IsCorrupt` |
| Size limit removed | `ARecordOverTheSizeLimit_IsRefusedBeforeAnyValueIsRead` |
| Size comparison removed | `AnythingBeforeOrAfterTheRecord_IsCorrupt` |

### PostgreSQL writer mutations

One edit at a time on `EfAuditWriter.cs`, rebuilt after each, in a scratch copy, run against the `Postgres` category only. 17 edits: 16 were killed there. The timer on the read token survived, because the command timeout still bounds a read that the database holds; `AResolutionReadThatHangs_IsBoundedByItsOwnTimeout_AndTheReceiptIsUnknown` (SQLite) kills it. The unreleased running slot first hung the run instead of failing it, which led to the enforcing test timeouts.

| Mutation | A test that failed |
| --- | --- |
| Durability asserted for every other provider | `ANewEvent_IsAcceptedNotCommitted_AndStoredByOneInsert_WithNoTransactionAndNoRead` |
| The assertion ignored for every other provider | `ARetryOfAStoredEvent_IsADuplicateRetry_ResolvedFromARealPrimaryKeyViolationByOneRead` |
| PostgreSQL treated as SQLite | `ADifferentEventUnderAStoredKey_IsFailedAsConflict_AndTheStoredRecordIsUnchanged` |
| An absent row is FAILED | `ASaveThatOutlivesTheCommandTimeout_IsUnknown_EvenWhenTheReadCannotFinishEither` |
| Any stored record counts as identical | `TwoWritersOfOneKeyAtOnce_StoreOneRow_AndTheOtherLearnsWhatItMet` |
| The resolution read ignores the scope | `ARetryOfAStoredEvent_IsADuplicateRetry_ResolvedFromARealPrimaryKeyViolationByOneRead` |
| A cancellation after dispatch is FAILED | `ACancellationWhileTheInsertIsInTheServer_IsResolvedByARead_AndIsNeverFailed` |
| No resolution read | `ABackendTerminatedDuringTheSave_GivesUnknownOrTheResolvedResult_NeverAFalseCommitted` |
| The save ignores the caller's token | `ACancellationWhileTheInsertIsInTheServer_IsResolvedByARead_AndIsNeverFailed` |
| No command timeout on the save | `ASaveThatOutlivesTheCommandTimeout_IsUnknown_EvenWhenTheReadCannotFinishEither` |
| No command timeout on the read | `ASaveThatOutlivesTheCommandTimeout_IsUnknown_EvenWhenTheReadCannotFinishEither` |
| No timer on the read token | `AResolutionReadThatHangs_IsBoundedByItsOwnTimeout_AndTheReceiptIsUnknown` |
| A found record is reported `Retained` | `ARetryOfAStoredEvent_IsADuplicateRetry_ResolvedFromARealPrimaryKeyViolationByOneRead` |
| A failed save is taken as successful | `ADifferentEventUnderAStoredKey_IsFailedAsConflict_AndTheStoredRecordIsUnchanged` |
| Admission never refuses | `AWriteWaitingInTheServer_DoesNotHoldTheCallingThread_AndTheNextIsSaturated` |
| The running slot is not released | `AWriteWaitingInTheServer_DoesNotHoldTheCallingThread_AndTheNextIsSaturated` |
| The admission count is not returned | `ASaveThatOutlivesTheCommandTimeout_IsUnknown_EvenWhenTheReadCannotFinishEither` |

### Connection-opening mutations

One edit at a time on `EfAuditWriter.cs`, rebuilt after each, in a scratch copy, run against the `Ef/` and `Flows/` tests on SQLite and PostgreSQL. 9 edits: 8 killed. The survivor resolves from inside the `catch` after closing the connection, before the context is disposed: since every opening is closed, no test sees a difference. The two edits that resolve from inside the `catch` were built with warnings not as errors, because they make the code after it unreachable. A second pass of 7 further edits, on 28 December 2026 against the code as it then was (warnings not as errors, the same test folders), is in the last 7 rows: 6 were killed at once, and one survived, the failure of the closing left to escape, until a test was added for it. In all 16 edits: 15 killed, 1 survives.

| Mutation | A test that failed |
| --- | --- |
| No open before the save | `ACancellationAfterTheRowLanded_IsCommittedAsDuplicateRetry_ThroughTheCallerIndependentRead` |
| The connection opened before the save for SQLite only | `AConnectionThatCannotBeOpened_IsFailedAndStoresNothing_AndTheSameEventSucceedsLater` |
| The open bypasses the execution strategy | `TheHostsExecutionStrategy_RetriesTheOpeningOfTheConnection` |
| The open ignores the caller's token | `AConnectionThatCannotBeOpened_IsFailedAndStoresNothing_AndTheSameEventSucceedsLater` |
| The save's context not released before the resolution read | `TheSavesConnection_IsReleasedBeforeTheResolutionRead` |
| The connection never closed | `APooledContextTheWriterUsed_ClosesItsConnectionAfterTheHostsNextQuery` |
| The save's context never disposed | `AContextThatFailsToDispose_AfterASuccessfulSave_DoesNotChangeTheReceiptOrEscape` |
| A cancelled step before the save is `StorageUnavailable` | `ACancellationBetweenCreatingTheContextAndTheSave_IsFailedAsCancelled_NotResolvedAsUnknown` |
| A failure to close the connection left to escape | `AConnectionThatFailsToClose_ChangesNoReceiptAndDoesNotEscape` (added for it) |
| A failure to dispose the context left to escape | `AContextThatFailsToDispose_AfterASuccessfulSave_DoesNotChangeTheReceiptOrEscape` |
| The connection opened twice and closed once | `APooledContextTheWriterUsed_ClosesItsConnectionAfterTheHostsNextQuery` |
| The context disposed before its connection is closed | `ARetriedAttemptThatOpensTheConnectionAgain_LeavesNoOpeningCounted` |
| The connection closed only after a save that succeeds | `ATransactionThatCannotStart_LeavesNoOpeningCounted` |
| The connection closed only after a save that fails | `APooledContextTheWriterUsed_ClosesItsConnectionAfterTheHostsNextQuery` |
| The opening outside the handler of failures before the save | `AConnectionThatCannotBeOpened_IsFailedAndStoresNothing_AndTheSameEventSucceedsLater` |

### Runtime dependency mutations

One edit at a time on the central pins, the project file, `scripts/check-package.sh` or a probe file added under `src/`, rebuilt after each, in a scratch copy, run against `BuildInputTests`, `PublicSurfaceTests` and `CheckPackageScriptTests`. 16 edits: 16 killed. A probe that uses `ILogger` passes, as it should.

| Mutation | A test that failed |
| --- | --- |
| The logging pin raised to 10.0.16; given an upper bound | `CentralPackagePins_AreTheOnlyPackageVersionElements_AndTheyAreTheApprovedOnes` |
| The reference removed; hidden from consumers; without its runtime assets; a fourth runtime reference | `TheShippingProject_HasExactlyTheThreeApprovedRuntimeDependencies_...` |
| The description without the logging abstractions; without EF Core itself; naming a further package | `ThePackageDescription_LeadsWithTheJsonlWriter_ThenEfCore_ThenMemory_AndNamesTheRuntimeDependencies` |
| Shipping code referencing an unapproved `Microsoft.Extensions` assembly | `TheAssembly_ReferencesOnlyTheBaseClassLibraryAndTheThreeApprovedPackages` |
| The package script: another logging version; the third dependency not expected | `ARealisticPackage_Passes` |
| The package script: no tag count; three or more tags accepted; the third version ignored; the third id ignored | `APackageThatBreaksARule_IsRefused` |

### Migration and index mutations

One edit at a time to the migration helper, the model configuration or a checked-in script, rebuilt after each, in a scratch copy, run against the `EfMigration*` classes, `EfModelTests`, `EfBoundaryTests`, `PublicSurfaceTests` and `EfAuditWriterPostgresTests` (26 December 2026). 31 edits: 31 killed. The helper builds no SQL text, so there is no delimiting function to weaken; the schema rule was weakened in five ways and raw SQL was added instead.

| Mutation | A test that failed |
| --- | --- |
| The collation of `scope`, of `event_id`, of `operation_id` dropped (3 edits) | `OnPostgreSql_TheOperationsAreThoseTheModelDescribes_AndOnlyThreeKeyColumnsHaveACollation` |
| The column order of the operation index, of the time index, changed in the helper (2 edits) | `Migrate_TheHelpersMigration_TheScript_AndTheModel_GiveTheExpectedTable` |
| The column order of the operation index, of the time index, changed in the model (2 edits) | `AfterMigrate_TheModelHasNoPendingChanges_AModelOnlyChangeIsOne_AndDownDropsTheTable` |
| The schema check skipped | `AnInvalidSchemaName_IsRefusedBeforeAnythingIsAdded_AndIsNotEchoed` |
| The schema rule accepts upper case, non-ASCII letters, a double quote, a leading digit, 64 characters (5 edits) | `AnInvalidSchemaName_IsRefusedBeforeAnythingIsAdded_AndIsNotEchoed` |
| The provider matched by prefix, ignoring case; a null provider treated as SQLite; an unknown provider accepted (4 edits) | `AnyOtherProvider_OrNone_IsRefused_AndNothingIsAdded` |
| SQLite ignores a schema instead of refusing it | `Sqlite_HasNoSchemas_SoAnyNameIsRefused_AndNothingIsAdded` |
| `EnsureSchema` removed | `ASchemaNamedAfterTheConnectingRole_IsWhereAModelWithNoSchemaWrites` |
| `EnsureSchema` added before the checks | `AnInvalidSchemaName_IsRefusedBeforeAnythingIsAdded_AndIsNotEchoed` |
| The schema not passed to the table, to the time index, to the drop (3 edits) | `AValidSchemaName_IsPassedToEveryOperation` |
| Raw SQL added to the helper | `TheHelperAddsNoRawSql_AndNothingThatIsNotOneOfTheExpectedOperations` |
| A column length changed; the fixed width dropped; a nullable column made required; the key columns swapped (4 edits) | `Migrate_TheHelpersMigration_TheScript_AndTheModel_GiveTheExpectedTable` |
| The trim annotations removed from the helper | `TheEfEntryPoints_CarryBothTrimAndAotAnnotations_AndNoOtherMemberOfTheAssemblyDoes` |
| The SQLite script edited by hand | `TheSqliteScript_IsExactlyWhatTheHelperGenerates` |
| The PostgreSQL script edited by hand (a collation removed) | `ThePostgresScript_IsExactlyWhatTheHelperGenerates` |

### Read mutations

One edit at a time on the reader's source files in a scratch copy, rebuilt after each (warnings not as errors), run against the reader's tests on SQLite and PostgreSQL. 40 edits: 39 killed, one of them only after a test was added. The survivor is equivalent: the check that a cursor is at most 128 characters can be loosened with no observable difference, because the decode buffer and the 128-character buffer of the canonical comparison refuse anything longer anyway. The "Edits" column counts the killed edits a row names (the rows sum to 39).

The validated point lookup was then an EF Core compiled query. It is now read by the reader's own command ([Read mutations, validated point lookup](#read-mutations-validated-point-lookup)), so the rows and parts of rows about its own checks, here and in the next table, name code since removed. They stay as the record of what was run.

| Mutation | Edits | Killed by |
| --- | --- | --- |
| The scope predicate removed from the command text | 1 | `ACursor_SelectsOnlyAPositionInsideTheCallsOwnScope_AndIsRefusedByAnotherKindOfQuery` |
| The returned row's scope compared ignoring case | 1 | `OnPostgres_ANonDeterministicCollationNeverGivesAReadAnotherScopesOrKeysRows` |
| The in-process scope check skipped | 1 | `OnSqlite_ANocaseColumnNeverGivesAReadAnotherScopesOrKeysRows`, `OnPostgres_ANonDeterministicCollationNeverGivesAReadAnotherScopesOrKeysRows` |
| The in-process event ID check skipped | 1 | `OnSqlite_ANocaseColumnNeverGivesAReadAnotherScopesOrKeysRows`, `OnPostgres_ANonDeterministicCollationNeverGivesAReadAnotherScopesOrKeysRows` |
| The in-process operation ID check skipped | 1 | `OnSqlite_ANocaseColumnNeverGivesAReadAnotherScopesOrKeysRows`, `OnPostgres_ANonDeterministicCollationNeverGivesAReadAnotherScopesOrKeysRows` |
| The scope and event ID check of the validated point lookup skipped | 1 | `OnSqlite_ANocaseColumnNeverGivesAReadAnotherScopesOrKeysRows`, `OnPostgres_ANonDeterministicCollationNeverGivesAReadAnotherScopesOrKeysRows` |
| The cursor's time overrides the start of the range | 1 | `ACursorFromBeforeTheTimeRange_StartsAtTheRange_AndOneFromAfterItFindsNothing` |
| A cursor's canonical spelling not required | 1 | `ACursorThisPackageDidNotWrite_IsInvalid_WithNoContextAndNoThrow` |
| The page-size cap removed; the time-range cap removed | 2 | `EachCap_AcceptsItsLargestValue_AndRefusesTheNextWithoutAdjustingIt` |
| The largest concurrency not enforced | 1 | `TheOptions_AcceptTheirBounds_AndRefuseOneBeyondThem` |
| Admission never refuses | 1 | `AReadBeyondBothLimits_IsSaturated_AndCreatesNoContext` |
| The page buffer returned uncleared | 1 | `Disposal_ClearsTheBuffer_SoTheNextReadCannotSeeTheRows` |
| An outgrown buffer returned uncleared | 1 | `ABufferOutgrownWhileThePageFills_IsClearedBeforeItGoesBack` |
| The double-disposal guard removed | 1 | `ASecondDisposal_ReturnsNothingTwice_SoNoTwoRentersShareTheBuffer` |
| A row readable after disposal | 1 | `ADisposedPage_ShowsNoRow_ThroughTheIndexerOrAViewTakenBefore` |
| A value interpolated into a command's text; the command timeout not set on a raw command | 2 | `EveryRawCommand_IsTheModelsFixedText_WithEveryValueAsAParameter_AndOneRowMoreThanThePage` |
| The table name without its schema; one compiled query for every model | 2 | `ATableInASchemaOfTheModels_IsTheOneRead_NeverOneOfTheSameNameElsewhere` |
| The producer not compared with the record on a page; the attempt ID not on the point lookup; the fingerprint not on a page | 3 | `AColumnThatDisagreesWithTheRecord_IsCorrupt_OnBothValidatedPaths` |
| The in-process range check skipped (it survived until a direct decoder test was added) | 1 | `ARowOutsideTheAskedRange_IsRefused_HoweverItCameBack` |
| A later schema version interpreted | 1 | `ARowOfALaterSchema_IsNotInterpreted_OnAnyPath` |
| The event ID not validated before a context | 1 | `AnInvalidIdentifier_IsRefusedByEveryQuery_BeforeAnyContext_WithoutEchoingIt` |
| One extra string allocated per row | 1 | `OnSqlite_AFurtherRowAllocatesItsStringsOnly_AndACallAConstant`, `DecodingARowFromStoredBytes_AllocatesNothing` |
| PostgreSQL identifiers read as strings | 1 | `DecodingARowFromStoredBytes_AllocatesNothing` |
| No row read beyond the page | 1 | `ARowCommittedDuringAWalk_WithAPositionAlreadyPassed_IsLeftToTheNextWalk` |
| A continuation includes the cursor's row; an operation's first page breaks ties downwards | 2 | `ByOperation_ReturnsThatOperationInItemThenIdOrder_WithinTheOrdinalRange_PageByPage` |
| A time bound rounded down | 1 | `ByTime_IncludesTheStartAndExcludesTheEnd_AndOrdersByTimeThenId` |
| A query filter on the entity accepted | 1 | `AQueryFilterOrAValueConverterOnTheAuditEntity_IsRejected` |
| The connection never closed | 1 | `APooledContextTheReaderUsed_KeepsNothingForItsNextUser` |
| The ambient transaction not refused | 1 | `AnAmbientTransaction_Throws_Synchronously_BeforeAnyContext` |
| A timeout reported as cancellation | 1 | `AReadTheServerHoldsPastItsTimeout_IsTimeout_OnEveryPath` |
| SQLite's stored integer types not checked | 1 | `ARowThatNoWriterCouldHaveStored_FailsTheReadAsCorrupt_AndNothingOfThePageIsReturned` |
| The ordinal lower bound dropped from a first page; the upper time bound dropped from a continuation | 2 | `OnSqlite_EveryCommandSeeksItsIndex_AndAContinuationSeeksPastTheCursor` |

### Read mutations, after review

The same method on the fixes made after two independent reviews. 20 edits, all caught: one by the build, the others by a test. The "Edits" column sums to 20.

| Mutation | Edits | Killed by |
| --- | --- | --- |
| A by-operation read taking the ordinal bounds before the page size again (the tests' positional calls no longer compile) | 1 | the build of `EfAuditReaderContractTests` |
| SQLite's stored type of a text column not checked | 1 | `ABlobInATextColumn_IsCorrupt_AndAWalkOverItEnds` |
| No bound on SQLite text; a bound measured by a length that stops at a NUL | 2 | `OnSqlite_AHugeStoredValue_CostsARawReadNoMoreThanItsBound` |
| No bound on the PostgreSQL record (at first caught only by the command-text test: Npgsql keeps its large row buffer, so allocations did not show it) | 1 | `OnPostgres_AHugeStoredRecord_CostsAValidatedPageNoMoreThanItsBound` |
| A conversion-typed failure of the factory, or of the opening, reported as corrupt; any `InvalidOperationException` taken for a stored value | 3 | `AFailureThatIsNotAStoredValue_IsNeverCalledCorrupt_WhateverItsType` |
| A SQLite NULL not recognised on the point lookup; a wrapped conversion failure not unwrapped; a NULL record not refused on a page | 3 | `OnSqlite_ANullWhereTheTableForbidsOne_IsCorrupt`, `OnPostgres_ANullWhereTheTableForbidsOne_IsCorrupt` |
| A default row not guarded | 1 | `ADefaultRow_IsARowOfNoPage_AndEveryMemberSaysSo` |
| SQLite's size bound in the command text not doubled for a UTF-16 database | 1 | `InAUtf16Database_TheLongestStoredValuesAreStillRead`, `TheCommandTextBuilder_UsesOnlyTheNamesItIsGiven_AndTheParametersOfItsShape` |
| The decoder's own identifier limit dropped | 1 | `AValueJustOverItsLimit_WhichTheCommandTextLetsThrough_IsCorrupt`, `ARowThatNoWriterCouldHaveStored_FailsTheReadAsCorrupt_AndNothingOfThePageIsReturned` |
| A row view one byte longer than its value | 1 | `ABufferLeftDirtyByAnotherUser_NeverShowsInAPage` |
| `ORDER BY` with bare column names, by operation or by time | 2 | `ColumnsNamedLikeTheSelectListsOwnNames_AreStillOrderedByTheirColumns` |
| The time continuation not raised to the cursor's time | 1 | `EveryRawCommand_IsTheModelsFixedText_WithEveryValueAsAParameter_AndOneRowMoreThanThePage` |
| A scalar lower bound on the by-operation continuation (PostgreSQL reads the same blocks, so SQLite's plan holds it) | 1 | `OnSqlite_EveryCommandSeeksItsIndex_AndAContinuationSeeksPastTheCursor` |
| A context neither closed nor disposed | 1 | `FiveHundredCancelledReadsInARow_LeaveThePoolsIdleAndUsedCountsAsTheyWere` |

The plan test's block bound was also shown to fail by itself: with the by-operation continuation written as an expanded `OR` form and the row-value and filter assertions removed, it reported 5,634 blocks against a bound of 75.

### Read mutations, validated point lookup

The same method, after the validated point lookup moved to the reader's own command. 11 edits, all killed, one of them only after a test was corrected: each write makes two contexts, so the two-model test had given the resolution read the same model every time. The "Edits" column sums to 11.

| Mutation | Edits | Killed by |
| --- | --- | --- |
| The record's stored type not checked; a text column's stored type not checked | 2 | `ABlobInATextColumn_IsCorrupt_AndAWalkOverItEnds`, `OnSqlite_TheValidatedPointLookup_RefusesEveryKindOfDamagedValue`, `OnPostgres_TheValidatedPointLookup_RefusesEveryKindOfDamagedValue` |
| Either of those checked on SQLite only | 2 | `OnPostgres_TheValidatedPointLookup_RefusesEveryKindOfDamagedValue` |
| A NULL record not refused | 1 | `OnPostgres_ANullWhereTheTableForbidsOne_IsCorrupt`, `OnPostgres_TheValidatedPointLookup_RefusesEveryKindOfDamagedValue` |
| SQLite's stored integer types not checked | 1 | `ARowThatNoWriterCouldHaveStored_FailsTheReadAsCorrupt_AndNothingOfThePageIsReturned`, `OnSqlite_TheValidatedPointLookup_RefusesEveryKindOfDamagedValue` |
| A SQLite boolean other than 0 or 1 accepted | 1 | `ARowThatNoWriterCouldHaveStored_FailsTheReadAsCorrupt_AndNothingOfThePageIsReturned` |
| The attempt ID not compared with the record; the withheld flag not compared | 2 | `AColumnThatDisagreesWithTheRecord_IsCorrupt_OnBothValidatedPaths` |
| The writer's resolution query compiled for the first model only | 1 | `ContextsWithDifferentModels_AreEachReadAndResolvedWithTheirOwn` |
| The validated point lookup drops the caller's token | 1 | `ATokenCancelledBeforeTheRead_IsCancelled_WithNoContext`, `AReadCancelledWhileTheServerHoldsIt_IsCancelled_AndTheConnectionsStayUsable`, `FiveHundredCancelledReadsInARow_LeaveThePoolsIdleAndUsedCountsAsTheyWere` |

### Log mirror mutations

Checked on 26 December 2026 in a scratch copy, one edit at a time, rebuilt with `--no-incremental` after each (warnings not as errors), with the filter `LogMirror`, `LoggingContract`, `WriterCapability`, `WriterThreading`, `PublicSurface`, `Documentation` and `DocSample`. All 20 were killed.

| Mutation | A test that failed |
| --- | --- |
| the `IsEnabled` guard removed | `ADisabledLevel_IsFailedAsStorageUnavailable_AndNothingIsEmitted` |
| a disabled level answered ACCEPTED | `TheMirrorReceiptTable_ListsEveryOutcomeTheWriterReturns_AndWhetherItEmits` |
| COMMITTED returned on success | `AReturnedLogCall_IsAcceptedAsRetained_WithOneInformationEntry_WhoseIdAndNameAreFixedByTheContentLevel` |
| the cancellation check removed | `ACancelledToken_IsFailedAsCancelled_AndTheLoggerIsNotAsked_EvenWhenItIsDisabled` |
| only `InvalidOperationException` caught | `AProviderThatThrows_UnderARealLoggerFactory_IsUnknown` |
| a throwing logger answered ACCEPTED | `ALoggerThatThrows_FromIsEnabledOrFromLog_IsUnknown_NothingEscapes_AndTheNextWriteWorks` |
| a logging failure not counted | `ALoggerThatThrows_FromIsEnabledOrFromLog_IsUnknown_NothingEscapes_AndTheNextWriteWorks` |
| the `Outcome` level logs the identifiers | `TheOutcomeLevel_PutsNoScopeIdentifierCodeReferenceFingerprintOrRecordAnywhereInTheEntry` |
| the `Keys` level logs the content and the record | `TheKeysLevel_AddsExactlyTheScopeAndTheIdentifiers_AndNoContent` |
| a log scope holding the scope opened | `TheOutcomeLevel_PutsNoScopeIdentifierCodeReferenceFingerprintOrRecordAnywhereInTheEntry` |
| the default level changed to `Keys` | `TheOutcomeLevel_IsTheDefault` |
| the event and operation IDs swapped at `Keys` | `TheKeysLevel_AddsExactlyTheScopeAndTheIdentifiers_AndNoContent` |
| the category changed | `TheWriter_AsksTheFactoryForOneLogger_UnderItsCategory` |
| an event ID moved outside the mirror's range | `EveryLogMessage_HasItsOwnId_AnExplicitName_AFixedLevel_AndAnIdInTheRangeOfItsSource` |
| an event name dropped | `EveryLogMessage_HasItsOwnId_AnExplicitName_AFixedLevel_AndAnIdInTheRangeOfItsSource` |
| the level asked about is `Error` | `ADisabledLevel_IsFailedAsStorageUnavailable_AndNothingIsEmitted` |
| the content value not validated | `TheOptions_AreRefusedWhenTheyAreInvalid_WithoutEchoingTheValue_AndBeforeALoggerIsCreated` |
| the durability level changed | `TheWriter_ReportsItsIdentityAndVolatile_ThroughTheInterface` |
| the fingerprint written in upper case | `TheFullLevel_AddsExactlyTheCodesReferencesFingerprintAndRecord` |
| every writer given the same generated identity | `TheWriter_ReportsItsIdentityAndVolatile_ThroughTheInterface` |

### Diagnostics mutations

Checked on 26 December 2026 in a scratch copy, one edit at a time, rebuilt with `--no-incremental` after each (warnings not as errors), with the filter `Diagnostics`, `LoggingContract`, `Documentation`, `DocSample`, `WriterThreading` and `LogSignal`, Docker available. All 30 were killed; one limiter for both degradation causes survived first and was killed by a test added for it.

| Mutation | A test that failed |
| --- | --- |
| the `IsEnabled` guard removed | `ADisabledLevel_CountsNothing_AndReadsNoClock` |
| the rate limit removed | `TenThousandRefusals_AreOneEntry_AndTheNextMinutesEntryCountsThem` |
| a minute exactly still limited | `AMissingTable_IsOneWarningAMinute_WithTheSuppressedCount` |
| the suppressed count includes the entry itself | `ASaturatedRefusal_IsOneWarningAMinute_HoweverManyThereAre` |
| a logger exception escapes | `WhateverTheLoggerThrows_StaysInside` |
| the exception message logged as its type | `AfterARealUniqueViolation_NoEntryOfTheWriter_CarriesAKeyValueFromTheErrorsDetail` |
| any `SqlState` passed on | `ASqlStateThatIsNotFiveLettersOrDigits_IsNotPassedOn` |
| the exception object passed to a log call | `AfterARealUniqueViolation_NoEntryOfTheWriter_CarriesAKeyValueFromTheErrorsDetail` |
| the scope logged as the provider name | `AWriteStoredWithoutVerifiedDurability_IsAWarning_AfterItsPlaceIsGivenBack` |
| a saturated write not warned of | `ASaturatedRefusal_IsOneWarningAMinute_HoweverManyThereAre` |
| an UNKNOWN with no row not warned of | `ASaveThatFailsAndFindsNoRow_IsAWarning_WithTheExceptionsTypeOnly` |
| an UNKNOWN with a failed resolution not warned of | `ADatabaseError_IsDescribedByItsTypeAndCode_AndAFailedResolutionReadByItsType` |
| a durability warning for a committed write | `HealthyAndRefusedWrites_LogNothing` |
| the save's exception not kept for the log | `ASaveThatFailsAndFindsNoRow_IsAWarning_WithTheExceptionsTypeOnly` |
| the JSONL log called under the writer's lock | `TheLoggerRuns_AfterTheWritersLockAndAdmissionSlotAreGivenBack` |
| a close failure not gathered | `AFileThatCannotBeClosed_AndAnIncompleteTail_AreEachTheirOwnCause` |
| a failed deletion reported as a write failure | `AFailedDeletion_WarnsOfRetention_AndCountsTheOthersOfTheMinute` |
| one limiter for both degradation causes | `EachCauseOfDegradation_HasItsOwnLimit_SoOneDoesNotHideAnother` |
| a cancelled read warned of | `ASuccessfulReadAndACancelledOne_LogNothing` |
| an integrity violation warned of as a refusal | `ARowOfAnotherScopeThatTheDatabaseMatched_IsAnIntegrityWarning_WithNoIdentifier` |
| one limiter for every read status | `ADamagedRowAndALaterSchema_AreWarnings_OfTheirOwnStatuses` |
| a read of exactly one second warned of | `AReadOverOneSecond_IsAWarning_AndOneOfExactlyASecondIsNot` |
| a read timed while warnings are disabled | `AReadIsTimed_OnlyWhileWarningsAreWanted` |
| a saturated read not warned of | `SaturationAndTimeout_AreWarnings` |
| a factory failure not warned of | `EachRefusal_IsAWarning_WithItsStatusAndTheKindOfQuery` |
| the scope logged as the query | `EachRefusal_IsAWarning_WithItsStatusAndTheKindOfQuery` |
| a reader event ID outside its range | `EveryLogMessage_HasItsOwnId_AnExplicitName_AFixedLevel_AndAnIdInTheRangeOfItsSource` |
| `DbUpdateException` not looked through | `ASaveThatFailsAndFindsNoRow_IsAWarning_WithTheExceptionsTypeOnly` |
| a failed listing not gathered | `ADirectoryThatCannotBeListed_AndATailThatCannotBeRead_AreWarnedOfWithTheTypeAndNoPath` |
| an unreadable tail not gathered | `ADirectoryThatCannotBeListed_AndATailThatCannotBeRead_AreWarnedOfWithTheTypeAndNoPath` |

### EF Core admission, pooled buffers and read allocation, for 0.2.0

| Mutation | Edits | A test that failed |
| --- | --- | --- |
| the writer's and the reader's admission as a check followed by a separate increment | 2 | `WritesThatArriveTogether_...`, `ReadsThatArriveTogether_...` (8 runs of 8 pinned to two processors, at 2,000 rounds; at 500 one of three missed the reader's) |
| a refused page of rows not disposed | 1 | `ARefusedPagesBuffer_IsClearedAndGivenBack` |
| the record buffer returned without clearing | 1 | `TheBufferARecordWasParsedFrom_...`, both rows |
| the page marked as handed over before the reader and command are disposed (the 0.1.0 code) | 1 | `WhenDisposingTheCommandFails_...` |
| a string allocated for every PostgreSQL row | 1 | `OnPostgres_ARead_StaysInsideItsApprovedAllocationBudgets` (48 B a further row; the test allows 8, since no object is under 24 B and waits for rows cost up to 2.8 B a row on the CI runners) |
| 2 KiB allocated in every read | 2 | the same (a point lookup of 4,928 B, budget 4,096) |
| 512 B allocated for every validated event | 1 | the same (1,656 B a further event, budget 1,536) |

The budget test judges the lowest of seven rounds' medians. With no warm-up beyond one round, its first data row read about 850 B a call higher than its second.

### One admission gate and one context release, for 0.2.0

The three copies of the admission counter are now `AdmissionGate`, and the writer's and the reader's way of giving a context back is `AuditContextRelease`. No behaviour changed. The mutations above that name `TryAdmit` or `DisposeQuietlyAsync` were of the copies. Checked on 30 December 2026 on Linux, one edit at a time, rebuilt with `--no-incremental` after each.

| Mutation | A test that failed |
| --- | --- |
| `AdmissionGate.TryEnter` reads the counter and then increments it | `WritesThatArriveTogether_...` (JSONL and EF Core) and `ReadsThatArriveTogether_...`, all three in each of 4 runs on 16 processors and of 4 on 2 |
| a failure to close the connection escapes | `AConnectionThatFailsToClose_ChangesNoReceiptAndDoesNotEscape` and 8 more |
| a failure to dispose the context escapes | `AContextThatFailsToDispose_AfterASuccessfulSave_DoesNotChangeTheReceiptOrEscape` and the two resolution-path tests beside it |
| the connection is not closed | `APooledContextTheWriterUsed_ClosesItsConnectionAfterTheHostsNextQuery`, `APooledContextTheReaderUsed_KeepsNothingForItsNextUser` and 10 more rows |

The last three ran the EF Core and diagnostics tests that need no container.

### The two public counts, for 0.2.0

The two public-surface tests failed while the properties were internal. Checked on 30 December 2026 on Linux, one edit at a time, with the two counting tests. The atomicity of the two increments (`Interlocked`) is held by review.

| Mutation | A test that failed |
| --- | --- |
| the reader counts every refusal that a row causes | `IntegrityViolations_CountsEveryReadThatMetAForeignRow_AndNoOtherOutcome` |
| a violation in a page of rows, or of events, not counted (two edits) | the same |
| a logging failure not counted | `LoggingFailures_CountsEveryWriteTheLoggerThrewIn_AndNoOtherOutcome` |
| a write refused for a disabled level counted | the same |

### Diagnostics mutations, after review

The review found that the reader and the EF writer logged while they held a place, that the exception of a failed save was kept while warnings were disabled, and that the allocation test could not fail for logging. Checked in the same way on the fixed code, with the filter `Diagnostics` and `LogSignal`; all 18 were killed. The edits of the table above were then run again on the fixed code, moved to where the code now is.

| Mutation | A test that failed |
| --- | --- |
| the exception kept whenever a logger is set | `TheSavesException_IsKeptOnlyWhileWarningsAreEnabled` |
| a throwing `IsEnabled` escapes the check | `ALoggerThatIsAbsentDisabledOrThrowing_ChangesNoReceipt` |
| an UNKNOWN with no row logged inside the place | `ALoggerStuckOnAWarning_HoldsNoPlaceOrConnectionOfTheWriter` |
| an UNKNOWN with a failed read logged inside the place | `ALoggerStuckOnAWarning_HoldsNoPlaceOrConnectionOfTheWriter` |
| unverified durability logged inside the place | `ALoggerStuckOnAWarning_HoldsNoPlaceOrConnectionOfTheWriter` |
| an UNKNOWN not logged after the places are given back | `ASaveThatFailsAndFindsNoRow_IsAWarning_WithTheExceptionsTypeOnly` |
| an UNKNOWN noted while warnings are disabled | `AnUnknownWriteNotedWhileWarningsAreDisabled_IsNotKept` |
| a refusal logged while the read holds its slot | `ALoggerStuckOnAWarning_HoldsNoSlotOrConnectionOfTheReader` |
| a damaged row logged while the read holds its slot | `ALoggerStuckOnAWarning_HoldsNoSlotOrConnectionOfTheReader` |
| the logger's own time counted as the read's | `TheLoggersOwnTime_IsNotCountedAsTheReads` |
| what a read threw not handed to the log | `AProviderError_NamesTheDatabaseExceptionAndItsCode` |
| the provider not kept for the integrity warning | `ARowOfAnotherScopeThatTheDatabaseMatched_IsAnIntegrityWarning_WithNoIdentifier` |
| a read logged while warnings are disabled | `AReadIsTimed_OnlyWhileWarningsAreWanted` |
| an unreadable tail reported as incomplete | `ADirectoryThatCannotBeListed_AndATailThatCannotBeRead_AreWarnedOfWithTheTypeAndNoPath` |
| the saturated warning builds a string before the level check | `ADisabledLogger_AddsNothingToASaturatedRefusal_WhichReachesTheLogCall` |
| the refused read warning builds a string before the level check | `EveryWarning_AllocatesNothing_WhileItsLevelIsDisabled` |
| the signal boxes its state before the level check | `EveryWarning_AllocatesNothing_WhileItsLevelIsDisabled` |
| a lost entry counted again | `ALoggerThatThrowsFromLog_LosesThatEntry_AndWhatItWouldHaveCounted` |

### Unavailable-storage warning mutations

Checked on 27 December 2026 in a scratch copy, one edit at a time, rebuilt with `--no-incremental` after each (warnings not as errors), with the filter of the diagnostics mutations, Docker available. All 16 were killed.

| Mutation | A test that failed |
| --- | --- |
| a factory failure not noted for the log | `AFactoryThatCannotCreateAContext_IsAStorageWarning_WithTheExceptionsTypeOnly` |
| a failure between the context and the save not noted | `ADatabaseThatCannotBeOpened_IsOneStorageWarningAMinute_WithTheSuppressedCount` |
| the EF warning raised inside the writer's place | `ALoggerStuckOnAWarning_HoldsNoPlaceOrConnectionOfTheWriter` |
| the EF warning not raised after the places are given back | `ADatabaseThatCannotBeOpened_IsOneStorageWarningAMinute_WithTheSuppressedCount` |
| a cancelled write's exception kept | `AWriteTheCallerCancelsBeforeTheSave_IsNotAStorageWarning` |
| the exception kept while warnings are disabled | `AStorageRefusalNotedWhileWarningsAreDisabled_IsNotKept` |
| the EF warning sharing the limit of UNKNOWN | `AStorageRefusal_HasItsOwnLimit_SoAnUnknownWriteOfTheSameMinuteDoesNotHideIt` |
| the EF warning logging the provider's message as the type | `ADatabaseThatDoesNotExist_IsOneStorageWarning_WithItsSqlState_AndNothingOfTheServer` |
| the error code not logged | `ADatabaseThatCannotBeOpened_IsOneStorageWarningAMinute_WithTheSuppressedCount` |
| the SQL state not logged | `ADatabaseThatDoesNotExist_IsOneStorageWarning_WithItsSqlState_AndNothingOfTheServer` |
| a failure to open a JSONL file not gathered | `ADirectoryThatIsGone_IsOneStorageWarningAMinute_WithTheSuppressedCount` |
| a failure to open a JSONL file marking the writer degraded | `ADirectoryThatIsGone_IsOneStorageWarningAMinute_WithTheSuppressedCount` |
| the JSONL warning sharing the limit of failed writes | `AFileThatCannotBeOpened_HasItsOwnLimit_SoAFailedWriteOfTheSameMinuteDoesNotHideIt` |
| the JSONL warning logging the exception's message as the type | `ADirectoryThatIsGone_IsOneStorageWarningAMinute_WithTheSuppressedCount` |
| the JSONL warning building a string before the level check | `EveryWarning_AllocatesNothing_WhileItsLevelIsDisabled` |
| the reader not warning of `StorageUnavailable` | `ADatabaseThatCannotBeOpened_IsTheRefusalWarning_AndNoOtherOne` |

A comparison of whole writes that throw cannot be exact: over the JSONL writer's failing open, the first writer measured read 24 bytes a call more than the two measured after it, for one pass of three rounds, and then the same. The two `ADisabledLogger_IsSilentAndAddsNothingToAStorageRefusal` tests therefore assert that a logger adds no more than nothing; the exact zero-byte check of each log call is `EveryWarning_AllocatesNothing_WhileItsLevelIsDisabled`.

### Diagnostics mutations, second review

A second review found that the warnings work had changed a receipt with no logger set (the EF Core writer took the record text before the save, so a record that a host's `SaveChanges` interceptor rewrote read back as a conflict), and that some mutations failed no test. Checked on 27 December 2026 in a scratch copy, one edit at a time, rebuilt with `--no-incremental` after each (warnings not as errors), with the filter of the diagnostics mutations and `EfAuditWriterResolution`, Docker available. All 7 were killed: the first by its regression test, which failed before the fix, and the rest by tests added or written for them.

| Mutation | A test that failed |
| --- | --- |
| the record text taken before the save (the file as it was before the fix) | `ARecordTheHostsInterceptorRewrites_IsStillADuplicateRetryTheSecondTime` |
| the JSONL writer's `Dispose` logging under its lock | `TheLoggerRuns_AfterDisposeGivesBackTheWritersLock` |
| a slow read warned of only when it succeeded | `ASlowReadThatReturnsNothing_IsWarnedOfAsRefusedAndAsSlow` |
| the failed deletions of one rotation counted as one | `SeveralDeletionsThatFailInOneRotation_AreOneEntry_ThatCountsEveryOne` |
| the limiter's compare-and-swap replaced by a plain exchange | `ACallerOvertakenWhileItClaimsTheMinutesEntry_LogsNothing_AndMovesNoWindow` |
| the compare-and-swap replaced by an exchange whose result is still compared | `ACallerOvertakenWhileItClaimsTheMinutesEntry_LogsNothing_AndMovesNoWindow` |
| a PostgreSQL read logged with the SQLite provider's name | `ARowOfAnotherScopeThatPostgresMatched_IsAnIntegrityWarning_NamingItsProvider` |

### Soak run mutations

Checked on 27 December 2026 in a scratch copy against [the soak run](#the-soak-run) alone, one edit at a time, rebuilt with `--no-incremental` after each (warnings not as errors), Docker available. The first fifteen ran before the check of the held connections was narrowed to the held part of the run; each of them that was killed was killed by invariant violations. A run that finds 20 violations stops early.

The check that no walk passes over an acknowledged event was added later. The soak passed with each of the last three edits of the table before that check, and fails with each of them since. The two connection closes were run again and still survive it; the other rows were not run again, because the later checks only add to what is asserted.

| Mutation | Result | What the soak reported |
| --- | --- | --- |
| the resolution read's record comparison inverted | killed | the second write of an event was `Failed/Conflict` |
| a stored row resolved as absent | killed | the second write of an event was `Unknown` |
| the writer admitting four writes in all | killed | writes `Failed/Saturated` |
| PostgreSQL claimed durable without the assertion | killed | receipts `Committed` |
| a receipt given without the save | killed | both writes of one event `Retained`, and acknowledged events not in the table |
| every row stored under one scope | killed | writes `Unknown` and `Failed/Conflict` |
| every save storing a new event ID | killed | both writes of one event `Retained`, and rows never written |
| the script's table without its primary key | killed | both writes of one event `Retained`, and duplicate rows |
| the stored fingerprint altered | killed | rows that were not the ones written, and `CorruptRecord` |
| the reads' scope predicate matching other scopes (`=` to `>=`) | killed | `IntegrityViolation` |
| the operation predicate matching other operations | killed | `IntegrityViolation` |
| the time continuation repeating the cursor's row | killed | a row twice in one walk |
| the operation continuation repeating the cursor's row | killed | a row twice in one walk |
| the time order descending | killed | rows out of order in one walk |
| the reader running its waiting reads too | killed | writes `Failed/StorageUnavailable`, and reads `StorageUnavailable` |
| the reader not closing the connection it opened | killed outside the soak | nothing, it survives the soak; `APooledContextTheReaderUsed_KeepsNothingForItsNextUser` and `ALoggerStuckOnAWarning_HoldsNoSlotOrConnectionOfTheReader` fail |
| the writer not closing the connection it opened | killed outside the soak | nothing, it survives the soak; `APooledContextTheWriterUsed_ClosesItsConnectionAfterTheHostsNextQuery` and `ALoggerStuckOnAWarning_HoldsNoPlaceOrConnectionOfTheWriter` fail |
| the soak's pool made as small as the read limit, below the sizing rule | killed | writes `Failed/StorageUnavailable` |
| every walk statement given a row limit of zero | killed | walks passing over acknowledged events |
| no page given a next cursor, so that a walk stops after its first page | killed | walks passing over acknowledged events |
| the time continuation skipping the row after the cursor | killed | time walks passing over acknowledged events |

The soak cannot see the two connection closes: without the explicit close, the connection still goes back to the pool when the context is disposed, and writes went on without a failure. The light tier kills both, so the totals count them as killed.

### PostgreSQL COMMITTED rule mutations

One edit at a time on `PostgresSave.cs`, `EfAuditWriter.cs` and `EfAuditWriterOptions.cs` in a scratch copy, the test project rebuilt with `--no-incremental` after each (warnings not as errors), run against the tests of the EF writer, its warnings and the PostgreSQL migrations, on a shared, loaded machine. 34 edits, each killed: the first 24 rows are of the rule and were run again on the final code, after the check became opt-in, the next 8 are of the option and of the findings of a review, and the last 2 were run on 28 December 2026, each only against the tests it names (the second needs `AUDITING_PG_HEAVY=1`). The three edits of [the PostgreSQL writer mutations](#postgresql-writer-mutations) about PostgreSQL going through the writer's own branch (the assertion always taken, never taken, and PostgreSQL treated as SQLite) were run again with them, and each was killed. An edit that needed two or three replacements in the file to compile counts once. The defect behind the savepoint row was found in self-review and was first shown by its test on the code without the savepoint.

| Edit | Killed by (among others) |
| --- | --- |
| `synchronous_commit` of `off` treated as durable | `EachValueOfSynchronousCommit_ButOff_IsCommitted_AndTheHostsAssertionCannotChangeThat`, `ASettingOfTheRole_IsSeen` |
| a listed value (`remote_apply`) not accepted | `EachValueOfSynchronousCommit_ButOff_IsCommitted_AndTheHostsAssertionCannotChangeThat`, `OnlyTheListedValues_AreDurable` |
| the `fsync` check dropped | `ASettingReloadedBetweenTwoWrites_ChangesTheNextReceipt_BecauseNothingIsKept`, `ANullOrUnrecognisedAnswer_IsAccepted` |
| the `full_page_writes` check dropped | `ASettingReloadedBetweenTwoWrites_ChangesTheNextReceipt_BecauseNothingIsKept`, `ANullOrUnrecognisedAnswer_IsAccepted` |
| the first answer kept for the process and used afterwards (a cached setting) | `ASettingReloadedBetweenTwoWrites_ChangesTheNextReceipt_BecauseNothingIsKept`, `ASettingOfTheRole_IsSeen` |
| the three functions named without their schema | `AFunctionOfTheSameNameOnTheSearchPath_DoesNotAnswerForTheServer` |
| the settings read before the transaction begins | `SetLocalInTheTransactionBeforeTheCheck_IsSeen` |
| the save accepts its changes (`acceptAllChangesOnSuccess: true`) | `ATransientFailureThatStoredNothing_IsRetried_AndTheRowIsReallyStored` |
| a sent `COMMIT` not remembered | `ARetryThatCannotStart_IsFailedOnlyIfNoCommitWasSent` |
| an earlier attempt that reached the save still counted | `ARetryThatCannotStart_IsFailedOnlyIfNoCommitWasSent` |
| a failed INSERT counted as nothing inserted | `AnInsertThatFailedAfterItRan_IsUnknown_BecauseItsTransactionWasNeverCommitted` |
| a later attempt may claim more than the attempt that sent the first `COMMIT` | `ACommitThatSucceededBeforeATransientError_IsADuplicateRetry_NeverOverclaimed` |
| EF Core's automatic savepoint left on | `ASaveIsOneTransaction_OfOneSettingsReadAndOneInsert_WithNoSavepoint` |
| the `COMMIT` without the command timeout | `ACommitThatDoesNotEnd_IsEndedByTheCommandTimeoutOrTheCallersToken_AndIsUnknown` |
| the `COMMIT` without the caller's token | `ACancellation_IsFailedOnlyBeforeAnythingWasSent`, `ACommitThatDoesNotEnd_IsEndedByTheCommandTimeoutOrTheCallersToken_AndIsUnknown` |
| the settings read without the command timeout | `ASettingsReadThatDoesNotAnswer_EndsAtTheCommandTimeoutOrTheCallersToken_AndNothingIsInserted` |
| the transaction run outside the execution strategy | `WithARetryingStrategy_AWriteAndItsRetryAreCommitted` |
| the savepoint before the `COMMIT` dropped | `HostCodeThatEndsOrAbortsTheTransactionAfterTheSave_IsNeverCommitted` |
| the transaction of a failed attempt not disposed | `ATransientFailureThatStoredNothing_IsRetried_AndTheRowIsReallyStored` |
| `AssertDurableCommit` honoured on PostgreSQL | `OnAServerThatIsNotDurable_AWriteAndItsRetryAreAccepted` |
| `StrictDurabilityCheck` ignored: the check never runs | `ASaveIsOneTransaction_OfOneSettingsReadAndOneInsert_WithNoSavepoint`, `TheOptionChoosesBetweenTheServersSettingsAndTheHostsAssertion` |
| a failure that inserted nothing resolved by the read | `ASettingsReadTheServerRefuses_IsFailed_AndNothingIsInserted` |
| the check's result lost on the resolution path | `ACommitWhoseAcknowledgementIsLost_IsResolvedByTheRead_AfterTheSavesConnectionIsReleased` |
| every successful save claimed durable | `OnAServerThatIsNotDurable_AWriteAndItsRetryAreAccepted`, `SetLocalInTheTransactionBeforeTheCheck_IsSeen` |
| a start that fails keeps the opening EF Core counted (no close after `BeginTransactionAsync` throws) | `ATransactionThatCannotStart_LeavesNoOpeningCounted` |
| the opening made for a lost connection not given back | `ARetriedAttemptThatOpensTheConnectionAgain_LeavesNoOpeningCounted` |
| a lost connection not opened before the transaction starts | `ARetriedAttemptThatCannotOpenTheConnection_GivesBackNothingOfTheHosts` |
| the provider name for the warning kept only where the strict check does not run | `EachValueOfSynchronousCommit_ButOff_IsCommitted_AndTheHostsAssertionCannotChangeThat` |
| the disposal of the transaction not guarded | `ADisposalThatFailsAfterTheCommit_DoesNotChangeTheReceipt`, `ADisposalThatFailsAfterAFailedSave_DoesNotHideTheSavesFailure` |
| `StrictDurabilityCheck` ignored: the check always runs | `TheOptionChoosesBetweenTheServersSettingsAndTheHostsAssertion`, `ByDefault_AWriteIsOneInsert_WithNoTransactionAndNoSettingsRead` |
| the option on by default | `TheDefaults_AreTheDocumentedOnes`, `ByDefault_AWriteIsOneInsert_WithNoTransactionAndNoSettingsRead` |
| the option applied to every provider | `ForSqlite_TheStrictDurabilityCheck_ChangesNothing`, `ForAnotherProvider_TheStrictDurabilityCheck_ChangesNothing` |
| the row read back after a save that returned, so that an undone or suppressed INSERT would be seen | `HostCodeThatUndoesTheInsertWithoutAbortingTheTransaction_IsNotSeen`, `AnInterceptorOfTheHosts_ThatLeavesNoRow_IsNotSeen` (all seven rows) |
| a write claimed durable without the assertion where the writer makes no check | `SaturatingReadersOnTheWritersPool_BreakNoWriteReceiptScopeOrRowInvariant` (the default write path) |

### Mutation totals for the branch

The counts below are of what the tables and lists on this page name. The areas count differently (an edit, a clause of a table row, a table row), so the total adds the counts each area lists and is not a count of distinct source mutations. An edit that survived at first and was killed after a test was added counts as killed. Survivors are the edits that still survive.

| Area | Applied | Killed | Survived | Basis |
| --- | --- | --- | --- | --- |
| The first increment and the capability members (the list under Mutation checks) | 44 | 43 | 1 | 43 edits counted from the list, and the one that survives by design (dropping a field comparison from `IsBoundTo`). No count was recorded for the list |
| The JSONL writer, first pass | 59 | 56 | 3 | 56 table rows, and the three applied edits listed as surviving (creation time for age, a comparer that ignores the scope in equality only, `UtcDateTime.LocalDateTime`). The `\z` anchor and the events-against-fingerprints edits cannot be applied and are not counted. The first record said "57 edits, 55 killed", which does not match |
| The EF Core writer, first pass | 57 | 57 | 0 | 57 clauses in the table. 77 single edits were recorded; that cannot be reconstructed from the table |
| The flow tests | 7 | 7 | 0 | 7 table rows |
| The JSONL writer, audit-correction pass | 34 | 34 | 0 | the "Edits" column. One rewritten check is not mutation-checked |
| The EF Core writer, audit-correction pass | 10 | 10 | 0 | the "Edits" column. Nine were killed by tests and one by a setup assertion in a smoke run |
| The canonical encoder, audit-correction pass | 1 | 1 | 0 | the one edit |
| The documentation tests | 40 | 37 | 3 | the table rows: the three survivors are in the pages, named in the table |
| The workflow tests, first pass (edits to the files) | 11 | 11 | 0 | the table rows; the in-memory edits of `TheRule_FailsWhenItsMutationIsApplied` are not counted |
| The workflow and package-script tests, independent-review pass | 36 | 36 | 0 | the 36 rows of that table: 17 edits the review's tests did not properly kill (the findings name them) and 19 added by the pass. Seven of the 36 edits are to `scripts/check-package.sh` (two of the review's, five new). The review's other edits are not counted (see the section), and the in-memory edits are not counted |
| The workflow and package-script tests, second review round | 30 | 30 | 0 | the 30 rows of that table: 29 edits to the workflows and 1 to the test helper. The 44 + 29 in-memory edits of `TheRule_FailsWhenItsMutationIsApplied` (73 in all at that round) are not counted |
| The canonical record parser | 19 | 19 | 0 | the 19 rows of its table |
| The EF Core writer on PostgreSQL | 17 | 17 | 0 | 17 table rows; one is killed by a SQLite test |
| The EF Core writer, opening the connection before the save | 16 | 15 | 1 | 15 table rows, and the survivor named above them |
| The third runtime dependency | 16 | 16 | 0 | the edits of its table |
| The migration helper, the indexes and the scripts | 31 | 31 | 0 | the edits of its table |
| The EF reader | 40 | 39 | 1 | 40 edits; the rows of its table sum to the 39 killed |
| The EF reader, after review | 20 | 20 | 0 | the "Edits" column; one edit was caught by the build |
| The EF reader, validated point lookup | 11 | 11 | 0 | the "Edits" column |
| The log mirror writer | 20 | 20 | 0 | the 20 rows of its table |
| The writers' and reader's warnings | 30 | 30 | 0 | the 30 rows of its table |
| The warnings, after review | 18 | 18 | 0 | the 18 rows of its table; the edits run again are not counted twice |
| The `StorageUnavailable` warnings | 16 | 16 | 0 | the 16 rows of its table |
| The warnings, second review | 7 | 7 | 0 | the 7 rows of its table |
| The soak run | 21 | 21 | 0 | the 21 rows of its table; two of them survive the soak and are killed by light-tier tests |
| The PostgreSQL COMMITTED rule | 34 | 34 | 0 | the 34 rows of its table |
| **The branch** | **645** | **636** | **9** | 44 + 59 + 57 + 7 + 34 + 10 + 1 + 40 + 11 + 36 + 30 + 19 + 17 + 16 + 16 + 31 + 40 + 20 + 11 + 20 + 30 + 18 + 16 + 7 + 21 + 34 applied; 43 + 56 + 57 + 7 + 34 + 10 + 1 + 37 + 11 + 36 + 30 + 19 + 17 + 15 + 16 + 31 + 39 + 20 + 11 + 20 + 30 + 18 + 16 + 7 + 21 + 34 killed; 1 + 3 + 0 + 0 + 0 + 0 + 0 + 3 + 0 + 0 + 0 + 0 + 0 + 1 + 0 + 0 + 1 + 0 + 0 + 0 + 0 + 0 + 0 + 0 + 0 + 0 survived |

### Enlisted-context check mutations

Checked on 28 December 2026, one edit at a time, against the four rows of `AContextEnlistedInATransaction_Throws_AndNoInsertIsSent_...` only, not the whole suite.

| Mutation | What failed |
| --- | --- |
| No check (the code before it) | all four rows |
| The check made before the connection is opened | the two rows that enlist as the connection opens |
| The check inside the `try` for failures before the save, so that it becomes a receipt | all four rows |

### First-use failure mutations

Checked on 28 December 2026, one edit at a time, against the rows of `EfFirstUseFailureTests` only, not the whole suite.

| Mutation | What failed |
| --- | --- |
| No handler around the first use (the code before it), writer and reader | the six rows that expect a receipt or a status |
| The writer's handler with no filter | both rows of `AnInvalidOperationAtFirstUse_IsAMisconfiguration_AndStillThrows` and of `AMissingMemberAtFirstUse_AsATrimmedApplicationCanRaise_StillThrows` |
| The reader's handler with no filter | the same four rows |
| `MissingMemberException` left out of the writer's filter | both rows of `AMissingMemberAtFirstUse_...` |
| `MissingMemberException` left out of the reader's filter | the same two rows |

The handlers are not held against a failure of the host's on PostgreSQL: the tests use SQLite, and the lines do not depend on the provider.

### Directory listing race mutations

Checked on 29 December 2026, against `AFileRemovedWhileTheDirectoryIsListed_DoesNotStopTheWriterFromStarting` only. The test races another thread, so a run without the handling can only fail by chance: it failed in every run made (10 with all 16 processors, 5 on one, 5 on two and one of the whole suite).

| Mutation | What failed |
| --- | --- |
| The listing lets `FileNotFoundException` escape (the code before the handling) | the constructor threw it |
| The listing stops at the first removed file (`break`, or returning nothing) | the count of the files that stayed (`TotalBytesOnDisk`) |

### Gaps closed after 0.1.0: the file check, the reader's scope and length checks, its slot and page disposal

One edit at a time, run against the tests named, on SQLite and PostgreSQL. All six edits made together also passed the whole suite as it was before these tests, with the delay taken only where there is an array to return (unconditionally it makes an allocation test that disposes refused pages in a loop time out). The file check is listed as killed under [EF Core writer mutations](#ef-core-writer-mutations); the journal-mode condition added later refuses an in-memory database first, so it needed a test of its own.

| Mutation | Edits | A test that failed |
| --- | --- | --- |
| the main database not required to be a file | 1 | `ATemporarySqliteDatabase_WhoseSettingsBothCount_IsNeverCommitted_BecauseItHasNoFile` |
| the record's scope not compared with the requested one | 1 | `AnotherScopesRecordWithItsFingerprint_IsNeverReturned_OnAnyValidatedPath` (both providers) |
| at most 64 bytes read of an identifier, not 65 | 1 | on PostgreSQL, `ARowThatNoWriterCouldHaveStored_...` and `OnPostgres_AStoredScopeOneByteLongerThanTheRequestedOne_...` |
| the reader's running slot kept when an exception escapes | 1 | `AReadThatThrowsForAMisconfiguration_GivesItsRunningSlotBack` |
| the page's buffer, or its row array, read, then after a 1 ms delay forgotten, instead of exchanged | 2 | `DisposalsFromManyThreadsAtOnce_NeverGiveOneBufferToTwoRenters` |

The disposal test is a race. With the same two edits and no delay it failed in 15 (buffer) and 12 (row array) of 20 runs on one machine, so it can miss a disposal that is not atomic.

### Removed files, quota warning and admission burst mutations

Checked on 29 December 2026 on Linux with 16 processors, against the tests named.

| Mutation | A test that failed |
| --- | --- |
| the tail check degrades the writer for a file that is not found (the 0.1.0 code) | `ANewestFileThatIsGoneWhenItsEndIsRead_IsLeftOut_AndDoesNotDegradeTheWriter`, which stands a link to nothing for the file removed after the listing |
| a deletion does not ask whether the file is there (the 0.1.0 code) | `AFileAnotherProgramRemovedBeforeItsAgeDeletion_...`, `AFileAnotherProgramRemovedBeforeItsQuotaDeletion_...` |
| a file already gone on the quota path keeps its key (it is added to the forgotten files only when the writer deleted it) | `AFileAnotherProgramRemovedBeforeItsQuotaDeletion_IsNotWarnedOf_AndItsKeyIsForgotten` |
| a file already gone on the quota path is warned about | `AFileAnotherProgramRemovedBeforeItsQuotaDeletion_IsNotWarnedOf_AndItsKeyIsForgotten` |
| no warning for a quota deletion (the 0.1.0 code) | `AQuotaDeletion_IsWarnedOfOnceAMinute_...` and the two tests beside it |
| `TryAdmit` reads the counter and then increments it | `WritesThatArriveTogether_AreNeverAdmittedBeyondTheLimit` |

The last is a race. It failed in 20 of 20 runs on 16, on 4 and on 2 processors, and in none of 20 on one, where two callers cannot run at once. The unchanged code cannot fail its assertion.

### Named pipe and file time mutations

Checked on 30 December 2026 on Linux, one edit at a time, filtered to `JsonlAuditWriterSpecialFileTests`. Before the change, the three pipe tests that expect a refusal found the constructor still blocked after ten seconds, and the two file time tests threw `ArgumentOutOfRangeException`, one of them from `WriteAsync`.

| Mutation | A test that failed |
| --- | --- |
| the lock file opened for writing only (the 0.1.0 code) | `APipeWhereTheLockFileBelongs_...` (both rows, blocked) |
| no check that the lock file can be sought | `APipeWhereTheLockFileBelongs_...` (both rows) |
| a newest link opened for reading only | `ALinkToAPipeUnderTheNewestName_...` (blocked) |
| an ordinary newest file opened for reading and writing, as a link is | `AReadOnlyNewestFile_IsStillRead` |
| a newest file that cannot be sought is not refused | `ALinkToAPipeUnderTheNewestName_...` |
| a time .NET cannot hold read as the earliest time, not the latest | `AFileTimeBeyondTheYear9999_...` (both tests) |

### Writer battery and memory writer mutations

Checked on 30 December 2026, one edit at a time, rebuilt with `--no-incremental`, filtered to the writer capability and memory writer tests.

| Mutation | A test that failed |
| --- | --- |
| the battery without its binding assertion | `TheBattery_CatchesAWriterThatReturnsAReceiptForAnotherEvent` |
| the memory writer builds a conflict receipt from the stored event | `OnlyDurableWritersCommit_...`, and the differential test as before |
| the memory writer's queue pre-sized to `MaxEvents` | `AHugeCountLimit_CostsNothingUntilItIsUsed` |
| its key set pre-sized to `MaxEvents` | `AHugeCountLimit_CostsNothingUntilItIsUsed` |
| the cancelled-write counter incremented outside the lock | `ACancelledWrite_IsCountedUnderTheLockTheStatisticsAreReadUnder` |

The last test holds the writer's private lock and waits for the writing thread to block on it or to end, so it does not depend on two increments colliding.

### One-walker mutations

The canonical record has one walker (`AuditEncodedSize.Walk`), so the size pass and the byte encoder can no longer catch a fault in it by disagreeing with each other. The independent encoder in the tests has to. One edit at a time over the `Events` tests (182), then restored:

| Mutation | Tests failed |
| --- | --- |
| the walker drops `packRef` | 17 |
| the walker writes `factsRef` before `policyRef` | 10 |
| no comma between the first two list elements | 13 |
| numbers lose their leading digit | 18 |
| the fingerprint sink counts a value without hashing it | 7 |
| the byte sink writes a value without advancing | 11 |

Before the two earlier walkers were removed, a temporary test compared them with the new one over 3,306,584 events (seed 20261230): every combination of the enum values, the withheld flag and the presence of each optional member that the constructor accepts, every list length on the largest events, the digit boundaries of both numbers and three million random events. Size, fingerprint and bytes were identical, and each record parsed back to an equal event. With two members swapped on purpose it failed at the first event. That test held a copy of the removed code and is not kept.

### Refused read page mutations

Checked on 30 December 2026 on Linux, one edit at a time in a scratch copy, rebuilt with `--no-incremental` after each (warnings not as errors), over `EfAuditReaderRefusedPageTests` and `EfReaderDiagnosticsTests` (27). Before the change, the two refusal tests found `Count` of a refused page returned, and the integrity warning tests found no `Query` field.

| Mutation | A test that failed |
| --- | --- |
| `Count`, the row indexer, `Events` or either page's `NextCursor` not refused (five edits) | `EveryMemberThatDescribesResults_ThrowsOnARefusedPageOfEitherKind`, `ARefusedRead_ReturnsAPageWhoseContentsCannotBeRead` |
| either page's `HasMore` reads the field, not the refusing property (two edits) | the same two |
| only `StorageUnavailable` refused | the same two |
| `OperationAfter` or `TimeAfter` dropped from the query's name (two edits) | `AWarningOfAReadWithACursor_NamesItsKindOfQuery` |
| the integrity warning names `Point` whatever the query | `AWarningOfAReadWithACursor_NamesItsKindOfQuery` |

### Hangul filler mutations

Checked on 30 December 2026 on Linux, one edit at a time to the guard in `AuditFieldRules.CheckIdentifier`, rebuilt after each (warnings not as errors), over the 24 cases for the fillers on SQLite and PostgreSQL. With the guard removed, 19 failed; the other five are the neighbouring letters.

| Mutation | A test that failed |
| --- | --- |
| any one of the four code points left out (four edits) | `AHangulFiller_IsRejected_InEveryIdentifierFieldAndEvidenceReference_WithoutEchoingTheValue`, `AWriterIdHoldingAHangulFiller_IsRefusedByEveryWriterAndReceipt_WithoutEchoingIt`, `ARowStoredWithAHangulFiller_IsCorruptOnTheValidatedPaths_AndRowPagesStillReturnIt`, `TheBlankLookingCharacters_TheEventReferenceNames_AreRejected` |
| `U+115F` to `U+1160` widened to the range up to `U+1161` | `ALetterBesideAHangulFiller_IsStillAccepted` |
| the visible neighbour `U+3163` refused too | `ALetterBesideAHangulFiller_IsStillAccepted`, `ARowStoredWithAHangulFiller_IsCorruptOnTheValidatedPaths_AndRowPagesStillReturnIt` |

### JSONL shortcut mutations, for 0.2.0

Checked on 30 December 2026 on Linux, one edit at a time in a scratch copy, rebuilt with `--no-incremental` after each (warnings not as errors), over the `Jsonl` and `DocumentedLimit` tests (249). Before the change, 19 of the new and changed tests failed, each for its stated reason.

| Mutation | A test that failed |
| --- | --- |
| files ordered by the timestamp first | `AClockSteppedBackwards_TheQuotaStillDeletesTheOldestWrittenFileFirst`, `TheNewestFileWhoseEndIsChecked_IsTheOneWithTheGreatestNumber` |
| the number restarts for a new timestamp, or is not continued from the existing files (two edits) | `ARestartWithTheClockBehind_ContinuesFromTheGreatestNumber_...` |
| `GetStatistics` takes the write lock | `StatisticsReturnWhileAWriteIsStuck_...`, `StatisticsReturnWhileARetentionPassIsStuck` |
| the published copy written without its lock | `EverySnapshotTakenDuringWrites_IsOfOneMoment` |
| the length, or the modification time, not compared (two edits) | `AWriteAfterTheOpenFileChanged_...` |
| the keys of a changed file kept, or the check made only for an unknown key (two edits) | `ARetryOfAnEventWhoseLineWasInTheChangedFile_IsWrittenAgain_NotADuplicateRetry` |
| no check in `Dispose` | `TheOpenFileDeletedAfterTheLastWrite_IsReportedByDispose` |
| a changed file not marking the writer degraded | `AWriteAfterTheOpenFileChanged_...` |
| the group write bit, or the others write bit, allowed (two edits) | `AnExistingDirectoryThatOthersMayWriteTo_IsRefused_...` |

### JSONL refusal mutations, for 0.2.0

Checked on 30 December 2026 on Linux, one edit at a time in a scratch copy, rebuilt with `--no-incremental` after each (warnings not as errors), over the `JsonlAuditWriter` tests (213). Before the change, the tests of the setting, the messages and the recovery from a sequence too great to count past failed, each for its stated reason. `ATruncationBetweenTheCheckAndTheWrite_IsNeverReported` holds a documented limit and passed before and after.

`AReadOnlyFileSystem_IsNamedAsTheReason` needs a read-only file system that is already mounted: it uses a `squashfs` mount (a Linux machine with snaps has several) and is inconclusive where there is none. The tests that take a permission away are inconclusive in a process that bypasses permissions (root).

| Mutation | A test that failed |
| --- | --- |
| the setting also allows others, or is ignored (two edits) | `AnExistingDirectoryThatOthersMayWriteTo_IsRefused_...`, `WithTheGroupAllowed_...` |
| the setting named where others may write | `AnExistingDirectoryThatOthersMayWriteTo_IsRefused_...` |
| no second listing after a number too great | `ASuffixLongerThanAnyNumberFits_...` |
| the refusal to list not explained | `AWriterThatFailsToStartAfterTakingTheLock_ReleasesIt` |
| the refusal of the lock file not explained | `ALockFileThatMayNotBeReadAndWritten_...`, `ADirectoryThatMayNotBeUsed_...` |
| the refusal to create or reach not explained | `ADirectoryThatCannotBeCreatedOrReached_...` |
| a read-only file system not recognised | `AReadOnlyFileSystem_IsNamedAsTheReason` |

### JSONL restart window and persistent failure mutations, for 0.2.0

Checked on 30 December 2026 on Linux, one edit at a time in the change's tree, rebuilt after each and restored, over the `JsonlAuditWriter` and `JsonlWriterDiagnostics` tests (259). Before the change, with only the test seam's signature adapted, 21 of the new and changed tests failed. The guards that pass both before and after (a left file that is no longer as it was left, a huge file of NUL bytes) are held by the mutations below. All 17 were killed. Added after the review the same day, over the same tests (264): the last four rows, all killed. Before their fixes, the link that leads nowhere and the widened mode failed; the other two tests guard behaviour that already held.

The tests run the writer's own file opener behind the failure seam (`JsonlAuditWriter.OpenFileStream`), so opening the empty file again is the production code.

| Mutation | A test that failed |
| --- | --- |
| a link is read for the window | `ALineBehindALink_IsNotInTheDirectory_AndIsNotRemembered`, `PipesAndLinksToThem_AmongTheOlderFiles_AreNotOpened` (which blocks) |
| the left file opened through a link, or with bytes in it (two edits) | `AFileLeftBehindThatIsNoLongerAsItWasLeft_IsNotWrittenTo` |
| the left file opened with a create mode, which .NET refuses | `TheFileThatCouldNotBeDeleted_TakesTheNextLines_UnderItsName` |
| the left file forgotten when no file can be opened | `WhenNoFileCanBeOpened_TheOneLeftBehindIsStillTriedNextTime` |
| the directory listed again for the left file | `TheFileThatCouldNotBeDeleted_TakesTheNextLines_UnderItsName` |
| no bound on the bytes read, or no quota cap on it (two edits) | `NoMoreIsRead_ThanTheLongestLinesOfTheWindow`, `NoMoreIsRead_ThanTheQuota_HoweverLargeTheWindow`, `AHugeFileOfNulBytes_CostsNoMoreThanTheWindowsLines` |
| no bound on the files read | `NoMoreFilesAreRead_ThanTheWindowHoldsKeys` |
| the first line of a file skipped | `AfterARestart_ARetryOfAHeldEvent_IsADuplicateRetry_AndADifferentEventWithItsKeyIsAConflict` |
| the incomplete last line taken | `OnlyALineThatIsExactlyWhatTheWriterWrites_IsRemembered` |
| the oldest line of a key wins | `OfTwoLinesWithOneKey_TheNewestWins_AndTakesItsPlaceInTheWindow` |
| the window filled newest first | `TheWindowHoldsTheNewestKeysOfTheNewestFiles_AndEvictsTheOldestOfThemFirst` |
| a key read back without its file's name | `AKeyReadAtStart_IsForgottenWithItsFile_ByTheQuotaAndByAge` |
| the tail check reads by the listed length | `ANewestLinkToACompleteFile_IsNotAnIncompleteTail_WhateverItsLength` |
| the tail check stops at an empty file, or a link to one (two edits) | `AnEmptyNewestFile_DoesNotHideTheTornTailOfTheFileBeforeIt` |
| the start of a line longer than the writer writes is not marked, so its head is taken as a line | `TheHeadOfALongLine_EndingWhereAReadDoes_IsNotTaken` |
| the tail check stops at a link that leads nowhere | `ANewestLinkThatLeadsNowhere_DoesNotHideTheTornTailOfTheFileBeforeIt` |
| the left file opened whatever its mode | `AFileLeftBehindThatIsNoLongerAsItWasLeft_IsNotWrittenTo` |
| the left file's mode held to `0600`, not to what its own file had | `WhereEveryNewFileHasAWiderMode_TheEmptyFileIsStillWrittenToAgain` |

## Package validation against 0.1.0

`dotnet pack` compares the public API of the packed library with the 0.1.0 package from nuget.org, which restore downloads. NuGet takes it from the global packages folder when that already holds version 0.1.0, and a package of that number built before the release is not the published one, so use an empty folder (`NUGET_PACKAGES`) where one may exist. A CI runner starts with none.

Checked by hand on 29 December 2026, SDK 10.0.116, in a throwaway clone with an empty packages folder, in the order of `ci.yml`: `dotnet restore` downloaded the signed 0.1.0 package (commit `de2fc20`), `dotnet build --no-restore` had no warning, and `dotnet pack --no-build` reported that no breaking change was found. With `-p:EnableStrictModeForBaselineValidation=true`, which also reports additions, the one finding was the assembly version (CP0003), so the public API was then that of 0.1.0.

Checked again on 30 December 2026 in the same way (empty packages folder, a copy of the tree, the library project only), after 0.2.0 gained the properties `EfAuditReader<TContext>.IntegrityViolations` and `LogMirrorAuditWriter.LoggingFailures`: the pack passed, and in strict mode the findings were those two additions (CP0002, on the packed library and not on the baseline) and the assembly version (CP0003). So at that point the public API was that of 0.1.0 and the two properties; `JsonlAuditWriterStatistics.OpenFilesChanged` and `JsonlAuditWriterOptions.AllowGroupWritableDirectory`, both additions, came later the same day.

Each mutation below changed the code and the `PublicAPI.Shipped.txt` line together, built with no warning and was then packed. The parameter-name rule (`ApiCompatEnableRuleCannotChangeParameterName`) is off unless set.

| Mutation | Pack |
| --- | --- |
| `AuditReceipt.IsCommittedFor` made internal and its line deleted | fails, CP0002 |
| its return type changed to `bool?` | fails, CP0002 |
| its parameter `entry` renamed | fails, CP0017 |
| the value of `AuditReceiptReason.StorageUnavailable` changed | fails, CP0011 |
| the constant `Web3AuditEvent.MaxCodeLength` changed from 48 to 49 | **passes** |
| the default of the constructor's `comparison` parameter changed | **passes** |

So a changed constant or default value is held by the `PublicAPI` line and review alone, apart from where a test pins the value.

The validation target is incremental: a pack whose inputs have not changed skips it (`Skipping target "RunPackageValidation"`), and a setting given on the command line, or a different baseline package, is not among those inputs (an edit of the project file is). After changing either, pack from a tree with no `obj` folder, as a CI runner does.

## Verification matrix

What a pull request needs before it is ready, as a numbered procedure. Run it from the repository root, on a machine where no benchmark is running (never build or test beside one). Record what you ran and what it printed: a step you did not run is not passed.

1. **Restore.** `dotnet restore EccentricWare.Web3.Auditing.slnx` succeeds (nuget.org through the user-level configuration, plus the SDK's `library-packs` source).
2. **Release build.** `dotnet build EccentricWare.Web3.Auditing.slnx -c Release --no-incremental` prints 0 warnings and 0 errors. Warnings are errors, so check the error count before trusting any test count.
3. **The full suite, ten consecutive times.** `dotnet test EccentricWare.Web3.Auditing.slnx -c Release --no-build`, repeated ten times in a row (for example `for i in $(seq 1 10); do dotnet test EccentricWare.Web3.Auditing.slnx -c Release --no-build || break; done`). Every run passes. Ten runs are the check for the timing-dependent tests listed in [R-34](roadmap.md#other-items): one green run does not show a flaky test is not flaky. Note the number of skipped tests; it should be the same in every run.
4. **Invariant globalization.** One run with `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` set, the same command. Expect every test that is not skipped to pass. Skips and inconclusive results are by design: tests that build a non-ASCII identifier (the library fails closed without normalisation), Unix permission tests on Windows or as a privileged user, and tests that need a file a platform will not delete.
5. **The documentation tests from a path that contains "scratchpad".** Copy the repository (without `bin`, `obj`, `deps` and `.git`) to a folder whose path has a `scratchpad` component and run `dotnet test EccentricWare.Web3.Auditing.slnx -c Release --filter "FullyQualifiedName~Documentation"` there. The link check tests the repository-relative path, so a checkout under a folder with that name must still pass. Delete the copy afterwards.
6. **The resolved packages.** `dotnet list EccentricWare.Web3.Auditing.slnx package --include-transitive` shows no new runtime dependency (see Package and dependency inspection), and `dotnet list EccentricWare.Web3.Auditing.slnx package --vulnerable --include-transitive` reports no vulnerable package.
7. **A scratch pack.** `dotnet pack src/EccentricWare.Web3.Auditing -c Release -o <directory outside the repository>`, restored and packed with a `NUGET_PACKAGES` folder that holds no locally built package of the baseline version ([package validation](#package-validation-against-010)). The pack must report no breaking change. Unzip the `.nupkg` and `.snupkg` and read the nuspec (version, licence expression, copyright, a dependency group of exactly the three approved runtime packages as minimum versions) and the contents (the library for `net10.0`, its XML documentation, the package README, `LICENSE`, the pdb in the symbol package). Delete the output: it is not a release artefact and must never be pushed.
8. **No local folder is a build input.** `dotnet msbuild <project> -getItem:Compile -getItem:None` for the library, the tests and the benchmarks: no item whose repository-relative path starts with `deps/`, `docs/specs/` or `scratchpad/`. (Use the repository-relative path: a checkout may itself sit under a folder with one of those names.)
9. **Native AOT, by hand.** After any change to the EF code, repeat the manual publish described under Package and dependency inspection. The Roslyn analysers do not see what ILC sees, and no test runs it.
10. **Benchmarks, only when the change can move a cost.** Rerun a benchmark only after a change to the write path, rotation, retention, the durability check, the resolution read or the benchmark code, and only on a machine with nothing else running (check `uptime` and `ps`, sample the machine with `vmstat -t 5`, put `AUDITING_BENCH_DIRECTORY` on a real disk, and keep a noisy run rather than dropping it). The raw files in `docs/performance-data/` are trimmed as the Measurement rules below say: the report tables, the iteration lines and the tally lines are kept, and the raw BenchmarkDotNet log is dropped because its build command lines carry local paths. Update [performance](../performance.md) in the same change.

### Results of the run for the audit corrections

Run on 24 December 2026 on the working tree that became the audit-corrections commit (Linux x64, SDK 10.0.116, runtime 10.0.16, `MSBUILDDISABLENODEREUSE=1`, no benchmark running), by the main thread:

| Step | Result |
| --- | --- |
| Restore | all projects up to date |
| Release build, `--no-incremental` | 0 warnings, 0 errors |
| The full suite, ten consecutive runs | 685 passed, 0 failed, 0 skipped in every run (19 to 21 s each) |
| One run with `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` | 639 passed, 46 skipped by design, 0 failed |
| The Documentation, BuildInput and PublicSurface tests from a copy under a path containing "scratchpad" | 130 passed |
| `dotnet list package --vulnerable --include-transitive` | no vulnerable packages in the shipping, test or benchmark project |
| `dotnet list package` for the shipping project | the two EF Core packages at 10.0.15, the private analyser 5.6.0 and the implicit `Microsoft.NET.ILLink.Tasks` 10.0.16 |
| A scratch `dotnet pack` | the nuspec dependency group is exactly the two EF Core packages (`10.0.15`, `exclude="Build,Analyzers"`); version 0.1.0, `GPL-3.0-only`, copyright EccentricBlock; the package holds the dll, its XML documentation, `LICENSE` and `README.md` |
| `dotnet msbuild -getItem` for the three projects | no `deps/`, `docs/specs` or `scratchpad` input |

A first series of ten runs failed one test every time. The cause was a stale binary: a mutation had been built, the source was restored, and the runs used `--no-build`. After a clean `--no-incremental` rebuild the series was repeated and passed. This is the trap the Mutation checks section warns about; the table above is the repeated series. The Native AOT checks and the benchmarks were not part of this run: their evidence is in [performance](../performance.md) and the `aot-*.txt` files.

### Results of the run for the read API

Run on 26 December 2026 on the working tree with the read API, the fixes from its reviews and the validated point lookup on the reader's own command (Linux x64, SDK 10.0.116, `MSBUILDDISABLENODEREUSE=1`, a shared machine at a load average of about 15 to 30, Docker available). It was run in a scratch copy, before the change was committed.

| Step | Result |
| --- | --- |
| Release build, `--no-incremental` | 0 warnings, 0 errors |
| The full suite, ten consecutive runs | 1,128 passed, 0 failed, 2 skipped (the large PostgreSQL tests) in every run, 50 to 87 s each |
| One run with `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` | 1,078 passed, 52 skipped by design, 0 failed |
| The large PostgreSQL tests, `AUDITING_PG_HEAVY=1` | 2 passed, 1 m 28 s |
| The documentation tests from a path containing "scratchpad" | passed as part of the runs above |
| `dotnet list package --vulnerable --include-transitive` | no vulnerable package in the shipping, test or benchmark project |
| A scratch `dotnet pack` with `scripts/check-package.sh` | passed; the dependency group is exactly the three approved packages |
| `dotnet msbuild -getItem` for the three projects | no `deps/`, `docs/specs` or `scratchpad` input |
| Native AOT and trimmed publishes | [`aot-reads.txt`](../performance-data/aot-reads.txt), summarised in [compatibility](../compatibility-and-versioning.md#the-reader-under-native-aot-and-trimming) |

No benchmark was run: the soak and the BenchmarkDotNet benchmarks of the reads against the budgets were still to do then, and the allocation figures are [one exploratory measurement](../performance-data/read-allocations.txt).

### Results of the run for the soak

Run on 27 December 2026 on the tree with the soak run added (Linux x64, SDK 10.0.116, `MSBUILDDISABLENODEREUSE=1`, a shared machine at load averages of about 12 to 50, Docker available), in a scratch copy, before the change was committed.

| Step | Result |
| --- | --- |
| Release build, `--no-incremental` | 0 warnings, 0 errors |
| The full suite, one run | 1,234 passed, 0 failed, 3 skipped (the large PostgreSQL tests) |
| One run with `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` | 1,183 passed, 54 skipped by design, 0 failed |
| The full suite with `AUDITING_PG_HEAVY=1` | 1,237 passed, 0 failed, 0 skipped |
| The `postgres-heavy` job's test command | 3 passed in 4 m 25 s |
| [The soak run](#the-soak-run) on the final code: three times on its own (one of them with sixteen CPU-bound processes added), once in the job's command and once in the full suite with `AUDITING_PG_HEAVY=1` | passed every time, with no invariant violation |

Ten consecutive runs, the vulnerable-package check, the pack and the Native AOT publishes were not repeated: the change adds a test and documentation, and no package or library code.

### Results of the run for the read-path measurements

Run on 27 December 2026 on the tree with the `read-path` measurements added (Linux x64, SDK 10.0.116, `MSBUILDDISABLENODEREUSE=1`, a shared machine at load averages of about 8 to 12, Docker available), in a scratch copy, before the change was committed.

| Step | Result |
| --- | --- |
| Release build, `--no-incremental` | 0 warnings, 0 errors |
| The full suite, one run | 1,234 passed, 0 failed, 3 skipped (the large PostgreSQL tests) |
| One run with `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` | 1,183 passed, 54 skipped by design, 0 failed |
| The documentation tests from a path containing "scratchpad" | passed as part of the runs above |
| `dotnet msbuild -getItem` for the benchmark project | no `deps/`, `docs/specs` or `scratchpad` input; the one new item is the checked-in PostgreSQL script |
| The measurements | every `read-path` phase ran, the timing phases twice; results, and which timings are only indicative, in [performance](../performance.md#reads-and-the-ef-write-on-postgresql) |

Ten consecutive runs, the large PostgreSQL tests, the vulnerable-package check, the pack and the Native AOT publishes were not repeated: the change adds measurement code and documentation, and no package or library code.

### Results of the run for the PostgreSQL COMMITTED rule

Run on 28 December 2026 on the working tree with the change applied, the opt-in `StrictDurabilityCheck` included (Linux x64, SDK 10.0.116, a shared machine at one-minute load averages of about 6 to 42, Docker available), before the change was committed.

| Step | Result |
| --- | --- |
| Release build, `--no-incremental` | 0 warnings, 0 errors |
| The full suite, one run | 1,331 passed, 0 failed, 4 skipped (the large PostgreSQL tests), 1 m 12 s |
| One run with `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` | 1,280 passed, 55 skipped by design, 0 failed |
| The full suite with `AUDITING_PG_HEAVY=1` | 1,335 passed, 0 failed, 0 skipped, 5 m 33 s |
| The `postgres-heavy` job's test command | 4 passed in 4 m 30 s, the soak run once with the check off and once with it on |
| Native AOT publish of a consumer with the whole package rooted (`TrimmerRootAssembly`), warnings allowed, before and after | exit 0 both times, the same 124 distinct warning lines, none naming this package ([`aot-strict-check-rooted.txt`](../performance-data/aot-strict-check-rooted.txt)); the program only starts, so nothing about the PostgreSQL path at run time under Native AOT is claimed |

Ten consecutive runs, the vulnerable-package check and the pack were not repeated: the change adds no package, and its new public API is the one option (two lines in `PublicAPI.Unshipped.txt`). The `write-profile` and `throughput` phases of `read-path` were run before and after the check, and `write-profile` again for the default path after the check became opt-in ([performance](../performance.md#the-postgresql-durability-check)). The exploratory spikes are unchanged by this work.

### Results of the run on the finished reads and migrations branch

Run on 28 December 2026 on commit `5a6eaf0` (Linux x64, SDK 10.0.116, runtime 10.0.16, `MSBUILDDISABLENODEREUSE=1`, a shared machine at one-minute load averages of about 4 to 15, other projects' containers running, Docker available, no benchmark running). The run was made in the working tree, whose only difference from the commit was an uncommitted edit to `AGENTS.md`; the copy, the clone and the Native AOT sources were taken from the commit. No step failed. The only raw output kept in the repository is that of the step 9 publishes and runs, in [`aot-reads-migrations-final.txt`](../performance-data/aot-reads-migrations-final.txt).

| Step | Result |
| --- | --- |
| 1. Restore | succeeded |
| 2. Release build, `--no-incremental` | 0 warnings, 0 errors |
| 3. The full suite, ten consecutive runs (`--no-build`) | 1,331 passed, 0 failed, 4 skipped (the large PostgreSQL tests) in every run, 64 to 71 s each |
| 4. One run with `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` | 1,280 passed, 55 skipped by design, 0 failed |
| 5. The documentation tests from a `git archive` copy under a path containing "scratchpad" | 119 passed, 0 failed |
| 6. `dotnet list package --include-transitive` | the shipping project resolves the three runtime packages at 10.0.15 with their transitive packages, the private analyser 5.6.0 and the implicit `Microsoft.NET.ILLink.Tasks` 10.0.16 |
| 6. `dotnet list package --vulnerable --include-transitive` | no vulnerable package in the shipping, test or benchmark project (nuget.org) |
| 7. A scratch `dotnet pack` and `scripts/check-package.sh` | passed: version 0.1.0, `GPL-3.0-only`, copyright EccentricBlock, a dependency group of exactly the three approved packages at 10.0.15, `LICENSE` identical to the repository file, the library, its XML documentation and `README.md`, and the pdb in the symbol package. The output was not pushed |
| 8. `dotnet msbuild -getItem` for the three projects | no `deps/`, `docs/specs/` or `scratchpad/` input. The copy of step 5 and the clone below hold neither `deps/` nor `docs/specs/` and built and passed, and the packages hold no file from them |
| 9. Native AOT publish, memory and JSONL consumer, warnings as errors | exit 0, no warning, no EF Core file in the output and no `Microsoft.EntityFrameworkCore` string in the binary; it ran and printed ACCEPTED / `Retained` for both writers |
| 9. Trimmed self-contained publish of the same consumer | exit 0, no warning, no EF Core file; `Microsoft.Extensions.Logging.Abstractions.dll` is in the output; it ran and printed the same |
| 9. Native AOT publish with the whole package rooted, warnings allowed | exit 0, 124 distinct warning lines, none naming this package; the program only starts |
| 9. Native AOT publish of a consumer of the EF writer (SQLite, no compiled model) | warnings as errors: exit 1 with 9 distinct errors, all at the consumer's own call sites. Warnings allowed: exit 0, 568 distinct warning lines, 16 at the consumer's call sites and 552 from ILC, none of the 552 naming this package. The binary fails at run time (exit 2, `Model building is not supported when publishing with NativeAOT`), as on 24 December |

The consumer programs of step 9 are those kept in [`aot-lite-native.txt`](../performance-data/aot-lite-native.txt), [`aot-ef-strict.txt`](../performance-data/aot-ef-strict.txt) and [`aot-strict-check-rooted.txt`](../performance-data/aot-strict-check-rooted.txt). The last of these covers only the rooted publish, which is why all the publishes of step 9 were repeated. The two memory and JSONL publishes were then repeated once more from the same commit, to log their output files and a string search: that is the source of what the two rows above say about files and strings, and it is the last four sections of [`aot-reads-migrations-final.txt`](../performance-data/aot-reads-migrations-final.txt). Not published again: the framework-dependent publish, the memory and JSONL consumer's own rooted variant, the consumers with a compiled model, the migration helper, the log mirror and the logger consumers of [`aot-diagnostics.txt`](../performance-data/aot-diagnostics.txt). No PostgreSQL path was run under Native AOT.

Reverting `5a6eaf0` was tried in a throwaway clone: `git revert --no-commit 5a6eaf0` applied without conflict and left the tree of `c58fdb3`, the Release build had 0 warnings and 0 errors, and the full suite had 1,234 passed, 0 failed and 3 skipped (the large PostgreSQL tests). That was while it was the newest commit. A later commit changed some of the same files, and the same command now stops on conflicts in this page, the decision log and `EfDocumentationTests.cs`; no hand-resolved tree has been built or tested.

Not run: step 10 (no benchmark: the machine was not free for one; the measurements of the durability check are those of the section above) and the large PostgreSQL tests, which are not a step of the matrix.

## Continuous integration

Two workflows exist in `.github/workflows`, and both have run on GitHub. `release.yml`, in an earlier two-job form, published 0.1.0 on 28 December 2026 ([Releasing](change-checklist.md#releasing-through-releaseyml)); its three-job form had not run on GitHub on 30 December 2026. `ci.yml`'s first run, on a pull request (run 51766212123, 25 December 2026), passed all eleven steps on an `ubuntu-24.04` runner, and the run of commit `ba18098` (run 52150563087, 27 December 2026) passed both of its jobs. What follows is what the workflows are written to do, checked locally by running each shell step with the same flags and by `actionlint`.

`ci.yml` (push to `main`, pull request, manual run; two jobs on `ubuntu-24.04`) has a `build-test-pack` job that installs only the SDK 10.0.1xx band into a private folder (the runner image's newer bands would otherwise satisfy `global.json`'s `latestFeature`), restores and builds the solution in Release (warnings are errors; the benchmark project is compiled, never run), runs the test suite with `--blame-hang-timeout 10m` and a TRX log, runs it again with `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`, fails if `dotnet list package --vulnerable --include-transitive` reports a vulnerable package, packs to a folder outside the checkout (restore has downloaded the 0.1.0 package, and the pack fails if a [public member of it is missing or re-typed](#package-validation-against-010)) and runs `scripts/check-package.sh` on the result, and uploads the TRX files. That suite includes the light [PostgreSQL tests](#postgresql-tests). The second job, `postgres-heavy` (20 minute timeout), builds the same way and runs only the large PostgreSQL tests, with `AUDITING_PG_HEAVY=1` and `--filter "TestCategory=PostgresHeavy"`; it has run and passed on GitHub with all three large tests, the reader's million-row plan test and the soak run among them (commit `ba18098`). A test that skips itself counts as failed in that run, and so does a filter that selects no test (`MSTest.MapInconclusiveToFailed`, `TreatNoTestsAsError`). `release.yml` has three jobs: `package` restores and builds the library project alone, packs it, runs `scripts/check-package.sh` against the release commit and records the hashes; `gates` runs both test runs, the large PostgreSQL tier and the vulnerable-package check on another runner; `publish` needs both ([Releasing](change-checklist.md#releasing-through-releaseyml)).

What CI does **not** run, so it is still the verification matrix's job:

| Not in CI | Where it stays |
| --- | --- |
| Windows, macOS and arm64 | The tests have been verified on Linux x64 only ([R-21](roadmap.md#other-items)); jobs for the other platforms are [R-35](roadmap.md#other-items) |
| Ten consecutive full runs (the flake check) | Matrix step 3; CI runs the suite once, plus once under invariant globalization |
| The documentation tests run from a copy under a differently named folder | Matrix step 5 |
| The dependency graph review, the `-getItem` build-input check, Native AOT and trim | Matrix steps 6, 8 and 9 (CI checks the vulnerable list and the packed dependency group only) |
| Benchmarks | Matrix step 10; never in CI |

## Measurement

Programs in `bench/EccentricWare.Web3.Auditing.Benchmarks`:

```text
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- --filter '*AppendBenchmarks*' '*FirstPassBenchmarks*' --artifacts artifacts/bdn
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- retained
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- contended 3
AUDITING_BENCH_DIRECTORY=<directory on a real disk> dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- --filter '*JsonlWriterBenchmarks*' '*EfWriterBenchmarks*' --artifacts artifacts/bdn
AUDITING_BENCH_DIRECTORY=<directory on a real disk> dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- jsonl-rotation 200000
AUDITING_BENCH_DIRECTORY=<directory on a real disk> dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- jsonl-start 50
AUDITING_BENCH_DIRECTORY=<directory on a real disk> dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- spike <name> <output directory>
AUDITING_BENCH_DIRECTORY=<directory on a real disk> dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- read-path <output directory>
```

- **`read-path <directory> [phase...]`** (`ReadPath/`): the read path and the EF write path on PostgreSQL, measured against the approved budgets. It needs a Docker daemon and creates the table with the checked-in script. Without a phase it runs them all, the load-independent ones first, and each writes `read-path-<phase>.txt` into the directory, beside `read-path-environment.txt` (image, limits, server settings). The kept outputs are `docs/performance-data/read-path-*.txt`, and [performance](../performance.md#reads-and-the-ef-write-on-postgresql) owns the figures.
  - `allocation`: BenchmarkDotNet `MemoryDiagnoser`, in this process so that one server serves every case; each kind of read, first and continuation pages, a pooled and a non-pooled factory, without a logger and with one whose `Warning` level is enabled. Append the `Summary` and `Hints` blocks of the console output to the kept file.
  - `allocation-floor`: the median and the smallest of 400 single calls of the same cases, and what each further row of a larger page costs, median against median. A budget of 2 bytes a further row is finer than BenchmarkDotNet's mean, which carries what else the process allocated. Judge by the median: a PostgreSQL read's allocation has more than one level, up to about 1.3 KiB apart, so one page size's minimum can fall in the lower level when another's does not, and their difference then reads as a cost per row that is not there. A whole run of one case, which is one reader, can sit on the higher level, and its median with it: repeat the phase before you believe a surprising per-row figure. The minimum is information only.
  - `index-cost`: WAL and index bytes of one server-side insert of 500,000 rows with the primary key alone, with each secondary index, and with both.
  - `write-profile`: bytes of one EF write and of its parts on PostgreSQL and SQLite, and the types the runtime's allocation sampling sees during writes.
  - `latency`: 2,000,000 rows (one scope of 1,000,000, and 10,000 scopes of 100). Each read in a closed loop with 1 and 8 callers (service times; client CPU is the whole process's CPU divided by calls) and in an open loop at two fixed arrival rates (each latency counted from the time the call was due), 10,000 calls each, with `SELECT 1` through the same path first and last. The 1,000-row pages by operation come only from the first 100,000 rows of the hot scope and those by time from all of it, so the two are [not comparable](../performance.md#the-1000-row-pages-by-operation-and-by-time).
  - `cold`: each read with PostgreSQL's buffers and the operating system's cache of the data files dropped, then again.
  - `throughput`: reads of 50 rows a second with 8 readers, and the writer's rate beside 0, 1 and 8 readers, in reversed order in the second round.

  `AUDITING_BENCH_CPUSET=0-3` pins the container; start the program under `taskset -c 4-15` to keep the load generator off those CPUs. Run `latency`, `cold` and `throughput` only when the one-minute load average is below about 6; every line records the load. With `AUDITING_BENCH_WAIT_MINUTES=60` each of these phases first waits, after the table is loaded, for that average, until 60 minutes after the first wait began, and then measures whatever the load is.
- **BenchmarkDotNet, the memory writer (`AppendBenchmarks` and `FirstPassBenchmarks`; the second isolates the once-per-event size and fingerprint pass with a per-iteration batch of fresh events)**: warm append cost and allocation (events prebuilt, a pool larger than the capacity forces one eviction per append), duplicate retries (same and equal-but-distinct instance), cached reads, and the cold costs of constructing an event, its first size and fingerprint pass, and a first append.
- **BenchmarkDotNet, the JSONL writer (`JsonlWriterBenchmarks`)**: a warmed append on default options, in a directory on disk, from a pool of 1,024 distinct events (larger than the 256-key window, so no call is a duplicate). Event construction and the first size and fingerprint pass are in setup. The writer's own byte encoding, the write and the flush are inside the measured call, and so is the amortised rotation (about one per 30,000 appends). A cleanup check fails the run if any measured receipt was not ACCEPTED / `Retained`, or if any was a duplicate.
- **BenchmarkDotNet, the EF Core writer (`EfWriterBenchmarks`)**: one COMMITTED write to a SQLite file, once with `journal_mode=delete` and `synchronous` EXTRA and once with `wal` and FULL (`[Params("delete", "wal")]`, run in that order). Setup sets the mode explicitly (EF Core's `EnsureCreated` leaves a new file in WAL, so leaving it alone would run both parameters in WAL: the first version did), then reads `journal_mode` and `synchronous` back on a connection from the measured factory and fails the run if they are not what the parameter needs (`delete` with 3, `wal` with 2). Check the `// EF setup: effective journal_mode=...` lines in the log. The factory builds its options once, as `AddDbContextFactory` would (the documented sample factory builds them on every call, which was not measured), and adds an interceptor only for `delete`, which sets `synchronous=EXTRA`: the writer verifies `synchronous` and `journal_mode` itself on every measured write (three reads, inside the measured call). Every stored event needs a new key, so each iteration (exactly 128 invocations, `invocationCount`) is preceded by an `[IterationSetup]` that builds fresh events and warms their size and fingerprint; that setup is outside the measured region. The setup write must be COMMITTED, and the cleanup check fails the run if any measured receipt was not COMMITTED / `Retained`. The schema is created by `EnsureCreated` in benchmark setup only. The benchmark project references `Microsoft.EntityFrameworkCore.Sqlite` (the approved test and benchmark pin); `TheSqliteProviderIsATestAndBenchmarkDependencyOnly` keeps it out of every other project.
- **`AUDITING_BENCH_DIRECTORY`**: the parent of the scratch directories the file benchmarks create (deleted when they finish). When unset they use the system temporary directory, which on many Linux machines is a RAM file system where `fsync` costs nothing, so a durability measurement there means nothing. `df -T <directory>` before a run tells you.
- **`spike <name> <directory>`**: one exploratory measurement made before the read path and PostgreSQL support exist (`Spikes/`); each writes `spike-<name>.txt` into the directory. All but the SQLite, `in-process` and `row-values` scenarios start a PostgreSQL container, so they need a Docker daemon and pull the pinned image from Docker Hub. The kept outputs are `docs/performance-data/read-spike-*.txt` (in `read-spike-baseline-sqlite.txt` the `delete` pass ran at `synchronous=FULL` and its writes answered COMMITTED; the same pass now expects ACCEPTED and its write line is named `ef_write_Accepted`), and the [decision log](decision-log.md#reads-migrations-postgresql-verification-and-logging-third-increment-proposal) owns the figures taken from them. It is not BenchmarkDotNet and not a source for [performance](../performance.md).
- **`retained [writes]`**: `writes` is the number of appends per case (default 1,000,000). A million appends per case with fixed limits, retained and evicted counts, and managed heap growth against encoded size. It warms up for two million appends and pauses so the tiered JIT settles; without that the first case reads about three times slower.
- **`contended [seconds]`**: `seconds` is the measured duration of each cell after a fixed 1 second warm-up (default 3; the command above passes 3). One shared writer at 1, 8 and 32 threads in three modes, total and per-thread throughput and allocation per operation.
- **`jsonl-rotation [writes]`**: the JSONL writer under a 64 KiB file size and a 256 KiB quota (default 200,000 appends, so about 1,700 rotations). Pass 1 times the appends and counts allocation and garbage collections with nothing else in the loop. Pass 2 lists the directory after every write and counts any write after which the bytes on disk exceed the quota. It prints rotations, quota and age deletions, retained bytes, whether the counters balance and whether retention stayed within the quota.
- **`jsonl-start [constructions]`**: the time and allocation of constructing the JSONL writer over directories that hold no file, full 16 MiB files of events (default and large windows), NUL bytes and lines the event constructor refuses (default 50 constructions a case, after one reported apart). The files are in the operating system's cache.
- **The rotation scenario's "balance" line** adds up the writer's own counters (appended = deleted + on disk), so it checks the bookkeeping and not the disk. The independent evidence is pass 2, which lists the directory after every write and sums the file sizes. Quote the listing, not the balance, as the check that retained bytes stayed within the quota.
- **Controls.** When a figure moves between sessions, alternate the old and new code on the same machine (build the old one from `git archive <commit>` in a scratch directory) before attributing the change to the code, and reverse the order of anything that always runs in the same order (BenchmarkDotNet runs `[Params]` values in sorted order: rename the values in a scratch copy to reverse them). The 24 December re-measurement did both, and its controls are in `writers-rerun-controls.txt`.
- **Say what is inside the measured call** in the page: for the JSONL benchmark the writer's own encoding, the write and the amortised rotation and deletion; for the EF benchmark a context from the factory, the connection, the three durability reads and the commit, with a factory that builds its options once.

Rules:

- Always pass `--artifacts artifacts/bdn` (or another path outside the repository or under a git-ignored folder). Without it BenchmarkDotNet writes `BenchmarkDotNet.Artifacts/` into the current directory. That folder is now git-ignored, but keep the habit.
- **Run the benchmarks alone.** Before a run check `uptime` and `ps` for other `dotnet` or test processes, and never build or test while one runs. BenchmarkDotNet builds its own project at the start of each class; that is part of its run. Record hardware (`lscpu`), OS (`uname -a`), runtime, the load average before and after, and sample the machine during the run (`vmstat -t 5` in the background): `docs/performance-data/writers-rerun-environment.txt` shows the form. A machine shared with other users will not be quiet: say how busy it was, repeat the run, and keep a noisy run instead of dropping it.
- BenchmarkDotNet's default outlier handling removes upper outliers before it computes the mean. The log's `WorkloadActual` lines hold every iteration, its `// * Summary *` section holds the warnings (for example `MultimodalDistribution`) and its `// * Hints *` section the outliers it removed: keep all three with the results. The memory-writer BenchmarkDotNet files from 23 December lack the iteration lines, the warnings and the hints; do not quote a BenchmarkDotNet warning that is not in a kept file.
- Do not keep the raw BenchmarkDotNet `.log` as it is: its build command lines carry local paths, which tracked files must not. Keep the report tables, the iteration and tally lines (`// Benchmark:`, `WorkloadActual`, `WorkloadResult` and the `// ... tally` lines), as the 24 December 2026 files do.
- Make no contended performance claim from a virtual machine. State the limits as [performance](../performance.md) does. Say that a SQLite figure reflects the file system and the `fsync` behaviour of the machine it ran on, and make no claim about another database, disk or operating system.
- Update [performance](../performance.md) and the raw files under `docs/performance-data/` in the same change. Never quote a number you did not run.

## Package and dependency inspection

- `dotnet list EccentricWare.Web3.Auditing.slnx package --include-transitive` shows, for the shipping project, the three runtime packages `Microsoft.EntityFrameworkCore`, `Microsoft.EntityFrameworkCore.Relational` and `Microsoft.Extensions.Logging.Abstractions` (10.0.15) with their transitive packages, the private `Microsoft.CodeAnalysis.PublicApiAnalyzers` and the implicit auto-referenced `Microsoft.NET.ILLink.Tasks`. The last comes from `IsAotCompatible`, is restored from the SDK's `library-packs` source and is not in the nuspec. No provider package should appear for the shipping project; the Sqlite provider, with `Microsoft.Data.Sqlite.Core` and `SQLitePCLRaw`, appears only under the test project. The dated resolved graph is in the [decision log](decision-log.md#resolved-dependency-graph-26-december-2026). `dotnet list package --vulnerable --include-transitive` reported nothing on 26 December 2026.
- Check `project.assets.json` for each project: `packageFolders` is the user NuGet cache and `sources` are nuget.org (through the user-level configuration) plus the SDK's implicit `library-packs` folder. There is no repository `nuget.config`. No `project` entry points under `deps/`.
- `dotnet msbuild <project> -getItem:Compile -getItem:None` for each project: no path under `deps/`, `docs/specs/` or `scratchpad/`.
- **Pack inspection.** Run `dotnet pack src/EccentricWare.Web3.Auditing -c Release -o <temp directory outside the repository>`, unzip the `.nupkg` and `.snupkg` to look, then delete the directory. The package is named for the version in `Directory.Build.props` (0.2.0) and is **not** a release artefact: it must never be pushed. Check the nuspec for `<version>0.2.0</version>`, `<license type="expression">GPL-3.0-only</license>` and `<copyright>Copyright (C) 2026 EccentricBlock</copyright>`, that `LICENSE` is identical to the repository file, and that the dependency group has exactly the three approved runtime packages, each `version="10.0.15"` (a minimum, no upper bound) with `exclude="Build,Analyzers"`. Expect the library for `net10.0`, its XML documentation, the package README, `LICENSE`, the nuspec, and a symbol package with the pdb.
- **Trim and AOT.** Run by hand, not automated, and repeated after any change to the EF code: in a scratch tree outside the repository (a copy of the shipping project, the props and `global.json`, with a consumer project that references the copy), `dotnet publish <consumer> -c Release -r linux-x64 -o <out>` with `PublishAot` and warnings as errors for a consumer of only the memory and JSONL writers (expect no warning, no EF assembly in the output, a run that writes a line), the same with `-p:PublishAot=false -p:PublishTrimmed=true --self-contained`, a rooted run (`<TrimmerRootAssembly Include="EccentricWare.Web3.Auditing" />`, `-p:TreatWarningsAsErrors=false`) to see what ILC says about the EF types, and a consumer that uses the EF writer and reader. Run the reader in it twice, with a compiled model from `optimize --nativeaot` and with one from `optimize` alone: the suite reads a model that stores no type mapping only without a conversion, and publishes nothing ([reader checks](#ef-core-reader-and-a-conversion-declared-by-provider-type-after-010)). Findings and limits are in [compatibility](../compatibility-and-versioning.md#trimming-and-native-aot). The 24 December 2026 run is kept in `docs/performance-data/aot-*.txt` (consumer programs, command lines, versions and outputs, with local paths replaced by `<scratch>`): keep the next run's evidence the same way. ILC prints one summary warning per assembly unless `-p:TrimmerSingleWarn=false` is passed, which is needed to count distinct warnings. Restoring with a `NuGet.config` that has one local source (the package cache) is a quick check that nothing beyond the approved pins is needed. An AOT smoke project and a consumer-smoke project (restoring the packed package) are planned in the [roadmap](roadmap.md) (R-11). Delete the scratch tree afterwards.
