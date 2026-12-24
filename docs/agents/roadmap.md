# Roadmap

The single place for planned work on this package. An item that is not here, or in the [decision log](decision-log.md) as a decision, is not planned. Entry point: [agent-start-here.md](../../agent-start-here.md).

- Version numbers are the maintainer's. "Next release after 0.1.0" means the first release that follows 0.1.0, whatever its number. "When the first durable writer is built" is a trigger, not a date.
- For 0.1.0 the release checklist's required steps are the version, licence and holder confirmation, the tag, the README links, the public API move and the pack check. The `CHANGELOG` and `SECURITY.md` are recommended before the first publish; CI and the smoke projects are the maintainer's call for 0.1.0 (their targets below say when each is planned).
- Nothing here authorises an agent to tag, publish or release. The [release checklist](change-checklist.md#release-checklist-the-maintainers-gate-agents-never-tag-publish-or-release) is the maintainer's gate.
- When you start, finish or change an item, update this page in the same change. The [documentation tests](../README.md#what-the-tests-check-in-these-pages) fail if this page is deleted, unlinked from the entry document or the decision log, or loses the R-1 item.

## Planned items

| ID | Item | Trigger | Owner | Target | Status |
| --- | --- | --- | --- | --- | --- |
| R-1 | `IAuditWriter` capability members (writer identity and durability level) | The first durable (EF Core) writer is built | Maintainer decided; implementer builds | In the change that adds the first durable writer, or the release before it | Done on the feature branch `feature/auditing-writers-jsonl-ef` (unmerged, unreleased); durable-writer numbers await confirmation |
| R-2 | EF Core durable writer (`EccentricWare.Web3.Auditing.EntityFrameworkCore`, in this package) | A route needs required pre-action evidence | Maintainer decided (one package, EF Core a hard dependency); implementer builds | The second increment | Done on the feature branch `feature/auditing-writers-jsonl-ef` (unmerged, unreleased), against SQLite only (the maintainer's amendment); implementation choices await confirmation; PostgreSQL unverified ([R-15](#other-items)); cost measured once on a SQLite file, with noisy results ([performance](../performance.md#the-jsonl-and-ef-core-writers)) |
| R-3 | JSONL file writer matching the canonical record and fingerprint | A host needs file evidence for best-effort or local routes | Maintainer decided (the default writer); implementer builds | The second increment, before the EF writer | Done on the feature branch `feature/auditing-writers-jsonl-ef` (unmerged, unreleased); implementation choices await confirmation; cost measured (append and rotation, noisy), Windows not tested |
| R-4 | `ILogger` adapter | A host wants audit events mirrored to diagnostics | Maintainer | When needed | Not started |
| R-5 | Integrity checkpoints and signing | Tamper evidence is required | Maintainer | When needed | Not started |
| R-6 | Security projection and RPC sink adapter | The Security package and the host adopt this contract | Other packages and the host | Outside this repository | Not started |
| R-7 | Repository `nuget.config` with nuget.org only and source mapping | Packages beyond the approved pins are expected | Maintainer | When triggered | Decided as conditional |
| R-8 | `CHANGELOG` | Before the first publish (recommended) | Maintainer | With the release | Not started |
| R-9 | `SECURITY.md` | Before the first publish (recommended) | Maintainer | With the release | Not started |
| R-10 | CI workflow without release or tag triggers | The maintainer wants automated builds | Maintainer | Next release after 0.1.0 | Not started |
| R-11 | AOT smoke project and consumer-smoke project | CI exists, or before relying on the packed package | Maintainer | After R-10 | Not started |
| R-12 | Per-file licence notices (optional) | The maintainer wants them | Maintainer | Optional | Not started |
| R-13 | Release checklist run | The maintainer decides to publish | Maintainer | At every release, starting with 0.1.0 | Checklist written |
| R-14 | Measurement beyond what is recorded: a quiet or dedicated machine, per-write latency percentiles, concurrency for the JSONL and EF writers, a grown table, Windows | A host exists, or a requirement is measured | Maintainer | When triggered | Partly done: the JSONL append, the EF write on SQLite and JSONL rotation were measured on 24 December 2026, on a shared machine, noisily |
| R-15 | PostgreSQL verification, including sustained concurrency | A host wants the EF writer on PostgreSQL, or sustained concurrent gateway use | Maintainer | When triggered | Not started |
| R-16 | Split the EF code into its own package | A consumer objects to receiving EF Core for the JSONL or memory writer | Maintainer | When triggered | Not started (kept cheap by a test) |
| R-17 | Scoped time index for the EF table | Browsing or purging by time is needed | Maintainer | When triggered | Not started |
| R-18 | EF writer statistics | A host needs counters or a health signal from the EF writer | Maintainer | When triggered | Not started |
| R-19 | Native AOT with a compiled model for the EF writer | A host wants the EF writer in a Native AOT application | Maintainer | When triggered | Not started |
| R-20 | Retry inside the audit operation, and context pooling | A measured need, or a provider with transient failures | Maintainer | When triggered | Not started |

## R-1: IAuditWriter capability members (writer identity and durability level)

**Status.** Done on the feature branch (unmerged, unreleased): the members, the enum, the new receipt reasons, the invariant `only-durable-writers-commit` and the corrected guidance are implemented with tests. The enum value names and numbers, the two new reasons and the invariant are implementation decisions awaiting the maintainer's confirmation ([decision log](decision-log.md#decided-during-implementation-second-increment-unit-a)). **Trigger.** The first durable (EF Core) writer is built; the members landed ahead of it, in the same increment. **Version.** Additive public API, so a minor increment under the [compatibility policy](../compatibility-and-versioning.md#policy). The maintainer chooses the number.

**Why.** A host that requires durable evidence could not ask a writer who it is or whether it can commit, and kept an allow-list of writer types and a type check that rejected `MemoryAuditWriter`. The verification design says to reject an unsuitable writer at configuration time. The interface can now describe the writer ([durable evidence](../durable-evidence.md#choosing-and-checking-the-authoritative-writer)).

**As built.** The two members are default interface members, so existing one-method implementers keep working.

```text
public enum AuditWriterDurability { Unspecified = 0, Volatile = 1, BestEffortPersistent = 2, Durable = 3 }

public interface IAuditWriter
{
    Task<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken);
    string? WriterId => null;
    AuditWriterDurability Durability => AuditWriterDurability.Unspecified;
}
```

- `MemoryAuditWriter` implements both (its `WriterId` property, and a public `Durability` property that returns `Volatile`).
- A host rejects every level other than `Durable` on a route that requires durable evidence, and compares `WriterId` with its configured identity.
- This guards against misconfiguration. It does not stop a writer that lies. Receipts are still checked with `IsCommittedFor`, which stays the gate.
- `AuditReceiptReason` gained `Saturated = 6` and `StorageUnavailable = 7`, both allowed only with FAILED. No writer returns them yet.

**Verified facts** (a scratch experiment on SDK 10.0.116, net10.0, deleted afterwards):

- Two classes compiled against a one-method interface (one implementing it implicitly, one explicitly) kept running unchanged when the interface assembly was replaced by one that gained two default members. They were not recompiled.
- Code compiled against the new interface, calling the new members through an interface reference on those old implementers, got the defaults (`null` and `Unspecified`). An implementer written for the new interface overrides them.
- Caveats found:
  - Default members are reachable only through an interface-typed reference, not through the class type.
  - An implementer that already has a same-named member of a **different type** does not implement the new member; it silently falls back to the default. In the experiment a public `Durability` of another enum type was ignored and reported `Unspecified`. An existing member is non-virtual, so even a same-named, same-typed one is not picked up until the implementer is recompiled against the new interface (the default wins until then); after recompiling, the name and type must match exactly for it to implement the new member.
  - Explicit implementation of a default member has to name the interface.
  - Not tested: Native AOT, and mocking frameworks.

**Acceptance criteria.**

- [x] The members are added to `IAuditWriter` with their `PublicAPI.Unshipped.txt` lines (ten additive lines, `PublicAPI.Shipped.txt` untouched).
- [x] A test pins the default behaviour: an old-style implementer (one method only, implicit and explicit) reports `Unspecified` and a `null` identity (`AnOldStyleOneMethodImplementer_ReportsUnspecifiedAndANullIdentity_ThroughTheInterface`).
- [x] `MemoryAuditWriter` reports `Volatile` and its `WriterId` through an interface reference, and its interface map points at its own members (`WriterCapabilityTests`).
- [x] A host-sample test rejects `Unspecified`, `Volatile`, `BestEffortPersistent` and a wrong identity for a durable route, accepts a fake durable writer that reports `Durable`, and shows the gate stays `IsCommittedFor` (`RequireDurableWriterSample_*` in `DocSampleTests`).
- [x] Docs updated: the interim guidance in [durable evidence](../durable-evidence.md) is replaced, [implementing a writer](../implementing-a-writer.md), [compatibility and versioning](../compatibility-and-versioning.md), [errors and outcomes](../errors-and-outcomes.md), concepts, glossary, troubleshooting, the package README and the XML docs.
- [x] The decision log is updated and this item is marked done.
- [x] The pin in `PublicSurfaceTests` that held the interface to one method is replaced by one that pins one abstract method, two default members, the enum numbers and the reason numbers.
- [x] The invariant `only-durable-writers-commit` is documented and held by tests: a reusable outcome battery over a writer registry, a reflection test that fails for a writer type missing from the registry, and checks that every registered writer reports a non-null `WriterId` and a level other than `Unspecified`. Later writers add one registry entry.

**Risks.** A writer can lie about its identity or durability, so the gate stays `IsCommittedFor`. A same-named member of a different type silently falls back to the default, so a durable writer must be recompiled and tested to report `Durable` through an interface reference: the registry test does this for every writer the package ships. Native AOT and mocking frameworks were not tested.

## R-3: JSONL writer

**Status.** Done on the feature branch (unmerged, unreleased): `JsonlAuditWriter`, `JsonlAuditWriterOptions` and `JsonlAuditWriterStatistics` are implemented with tests, and [the JSONL page](../jsonl-writer.md) documents them. The maintainer has **not confirmed** the implementation choices behind it (the defaults, the file names, the retention rules, ownership, the degraded rule and the others in the [decision log](decision-log.md#decided-during-implementation-second-increment-unit-b)); they are "awaiting confirmation". **Trigger.** File evidence for best-effort and local routes; the maintainer made it the default writer. **Version.** Additive public API (51 lines in `PublicAPI.Unshipped.txt`), so a minor increment under the [compatibility policy](../compatibility-and-versioning.md#policy). The maintainer chooses the number.

**As built.** A directory-based writer: one canonical record plus `\n` per line, files named by UTC creation time and a sequence, one owner per directory (an exclusive lock file), rotation by size under a storage quota with expiry by age at rotation (no timer), an incomplete-tail check at start, a recent-key window for deduplication, an admission counter before any work, Unix modes `0600` and `0700`, counters and a sticky degraded flag. `BestEffortPersistent`; never COMMITTED.

**Acceptance criteria.**

- [x] One bounded canonical record per line, byte for byte the library's record, tested against the independent encoder and `System.Text.Json` (`JsonlAuditWriterFormatTests`).
- [x] One serialising owner per directory, held for the writer's lifetime (`ASecondWriterOnTheSameDirectory_FailsWithAnIOException_WhileTheFirstIsAlive` and the other ownership tests). Observed across processes by hand on Linux, not automated.
- [x] Rotation under a quota and expiry by age on rotation, deletions counted, the current file never deleted (`JsonlAuditWriterRotationTests`).
- [x] Incomplete tail detected before appending, existing bytes never modified (hashed before and after), a new file started, degraded reported (`JsonlAuditWriterTailAndOwnershipTests`).
- [x] Admission capped by a counter before anything is built, `Failed` / `Saturated` (a new reason) beyond it, no queue, no timer, no `Task.Run`, cancellation honoured before the write starts (`JsonlAuditWriterConcurrencyTests`, `PublicSurfaceTests`).
- [x] Identical retries deduplicated and conflicts rejected inside a bounded window, comparing events; the window's end and the duplicates it allows are documented and tested (`JsonlAuditWriterOutcomeTests`).
- [x] ACCEPTED once the line is written and flushed to the operating system; FAILED / `StorageUnavailable` only when nothing was written; UNKNOWN for any failure during or after the write; never COMMITTED, held by the registry battery and the `only-durable-writers-commit` test (`JsonlAuditWriterFailureTests`, `WriterCapabilityTests`).
- [x] Unix file modes `0600` and directory `0700`; Windows behaviour documented ([the JSONL page](../jsonl-writer.md#permissions)).
- [x] Counters and a degraded flag, like `MemoryAuditWriterStatistics`.
- [x] Docs, invariants (`jsonl-*`), public API lines and the decision log updated.
- [x] Measured cost of an append and of rotation, in `JsonlWriterBenchmarks` and the `jsonl-rotation` scenario: about 1.8 to 2.1 µs and 153 B per warmed append over four noisy runs, and retained bytes within the quota after every one of 200,000 writes with the counters balanced, on a shared virtual machine that was not idle ([performance](../performance.md#the-jsonl-and-ef-core-writers); raw data in `docs/performance-data/`). No `fsync` is involved and Windows was not measured.
- [x] A synthetic host gated on `IsCommittedFor` never dispatches on a JSONL receipt that is ACCEPTED, and a best-effort route that accepts ACCEPTED dispatches once (`WriterBackedFlowTests`).

**Not done, not tested, or deferred** (no item number yet; the maintainer decides whether any becomes one):

- Windows: the sharing mode, the inherited access control list and deleting a file a reader holds are documented from platform rules and were **not** run.
- Ownership across processes is observed by hand on Linux, not by an automated test. It is advisory: another program, a file system without `flock` (some network file systems) or `DOTNET_SYSTEM_IO_DISABLEFILELOCKING=1` bypasses it.
- No `fsync` option, so no durable file writer. If a host wants file evidence that survives a power loss, that is a separate decision (a `Durable` writer needs verification this writer does not do).
- No read, tail or archive API: a host reads the files itself ([the JSONL page](../jsonl-writer.md#reading-the-files)). No copy-out before expiry.
- No integrity checkpoints or signing ([R-5](#other-items)); anyone with write access can change a file.
- No rebuild of the recent-key window from the files at start, so a restart can write a duplicate line.
- Existing directory permissions are not checked (`shortcut: existing directory permissions are not checked, upgrade when a host needs enforcement`).
- The statistics counters for writes refused before the lock (saturated and pre-cancelled) can lag a snapshot taken under load.
- The known limits in [the JSONL page](../jsonl-writer.md#known-limits): ordering by the file-name clock, statistics and `Dispose` waiting behind a write, an open file deleted under the writer not noticed until a rotation.

**Risks.** Retention deletes evidence that has not been copied, and a quota sized too small deletes evidence before its age (watch `QuotaDeletedFiles`). A degraded writer keeps writing, so a host must act on `IsDegraded`. A write blocks its caller while an earlier one finishes, bounded by `MaxWaitingWrites`.

## R-2: EF Core writer

**Status.** Done on the feature branch (unmerged, unreleased), **against SQLite only**: the maintainer amended the original "against SQLite and PostgreSQL" to SQLite for now, with PostgreSQL verification as [R-15](#other-items). `EfAuditWriter<TContext>`, `EfAuditWriterOptions`, `Web3AuditRecord`, `AddWeb3Auditing` and `StageWeb3Audit` are implemented with tests, and [the EF page](../ef-writer.md) documents them. The implementation choices behind it (the order of the checks, the options and defaults, the column lengths and names, the three extra rules, the trim and AOT annotations) are "awaiting confirmation" ([decision log](decision-log.md#decided-during-implementation-second-increment-unit-c)). **Trigger.** A route needs required pre-action evidence; the maintainer put the code in this package, with EF Core as a hard runtime dependency, instead of a companion package. **Version.** Additive public API (61 lines in `PublicAPI.Unshipped.txt` for this unit) plus two new runtime dependencies, so a minor increment under the [compatibility policy](../compatibility-and-versioning.md#policy). The maintainer chooses the number.

**As built.** A table `web3_audit_events` (key `scope`, `event_id`; one index on `scope`, `operation_id`, `item_ordinal`; portable scalar columns; the canonical record in a `record` column), `modelBuilder.AddWeb3Auditing()`, `db.StageWeb3Audit(entry)` (tracks a row, never a receipt), and an independent writer over an `IDbContextFactory<TContext>`. `Durable` as a capability. COMMITTED only when durability is verified (SQLite: `synchronous` FULL or EXTRA on the writer's own connection and a file database; another provider: only with `AssertDurableCommit`), otherwise ACCEPTED. One portable resolution read after any failed save. Bounded concurrency and waiting with `Saturated`. An ambient transaction or a transactional context is rejected loudly. No `EnsureCreated`, `Migrate`, `DbContext` or `Task.Run`.

**Acceptance criteria.**

- [x] The model: table, composite key, index, columns, types and lengths, no provider-specific type, no time index (`EfModelTests`).
- [x] Staging tracks one row, saves nothing, yields no receipt, is rolled back with the caller's transaction and has no per-event limit (`EfModelTests`).
- [x] The independent writer: a clean context from the factory, own connection, outside any business transaction; an ambient `System.Transactions` transaction and a context with a transaction are rejected; no `EnsureCreated`, `Migrate` or `DbContext` (`EfAuditWriterReceiptTests`, `EfBoundaryTests`).
- [x] COMMITTED only when durability is established: SQLite `synchronous` FULL or EXTRA on the writer's connection and a file; another provider only with `AssertDurableCommit`; ACCEPTED otherwise (`EfAuditWriterReceiptTests`, `EfAuditWriterBatteryTests`).
- [x] A primary-key violation, or any failed save, is resolved by one read of the stored record on a fresh context: identical gives `DuplicateRetry`, different gives FAILED / `Conflict`; records are compared, never fingerprints alone (`EfAuditWriterReceiptTests`, `EfAuditWriterResolutionTests`).
- [x] An uncertain save is UNKNOWN after at most one bounded read, which can upgrade it to COMMITTED or FAILED / `Conflict` but never to FAILED because the row was absent (`EfAuditWriterResolutionTests`).
- [x] Cancellation before dispatch is FAILED / `Cancelled`; after dispatch it is resolved, never reported as cancelled (`EfAuditWriterReceiptTests`, `EfAuditWriterResolutionTests`).
- [x] Bounded concurrency and waiting; saturation is FAILED / `Saturated` without touching the database; one admitted writer for SQLite; no `Task.Run` (`EfAuditWriterConcurrencyTests`, `EfBoundaryTests`).
- [x] A real SQLite file, several writers on one file, in the delete and WAL journal modes (`EfAuditWriterConcurrencyTests`).
- [x] The reason matrix needed no further change (`Saturated` and `StorageUnavailable` were added in unit A).
- [x] No type outside the EF namespace refers to an EF Core type (`EfBoundaryTests`).
- [x] The trim and Native AOT decision, run by hand and pinned by tests ([compatibility](../compatibility-and-versioning.md#trimming-and-native-aot)).
- [x] Build inputs: the two approved runtime pins and the test and benchmark Sqlite pin, the nuspec dependency group pinned by a test (`BuildInputTests`).
- [x] Docs, invariants (`ef-*`), public API lines and the decision log updated.
- [ ] Against PostgreSQL: **not done**, by the maintainer's amendment: [R-15](#other-items).
- [x] Measured cost of a COMMITTED write on a SQLite file with `synchronous=FULL`, in `EfWriterBenchmarks`: about 1.1 to 1.6 ms and about 68 KB per write in the three runs on a machine about 73 per cent idle, 2.0 to 3.3 ms in one run during heavy disk reads of unidentified cause, with errors of 13 to 36 per cent of the mean. Noisy, one machine, one file system, no percentiles ([performance](../performance.md#the-jsonl-and-ef-core-writers)). SQLite only: PostgreSQL was **not** measured.
- [x] A synthetic host over the EF writer on a real SQLite file: a matching approval is COMMITTED and dispatched exactly once, a denied and an unknown decision are withheld, an injected failure withholds, an UNKNOWN receipt withholds and its retry resolves as COMMITTED / `DuplicateRetry` and dispatches once (`WriterBackedFlowTests`).

**Not done, not tested, or deferred.**

- Only SQLite is tested. The "another provider" branch is tested against the real SQLite provider presented under another provider name, which proves the branch and nothing about any other database.
- On SQLite a write blocks its calling thread while the database is busy (the provider runs async calls synchronously), for up to `CommandTimeout`, and again for `ResolutionTimeout` after a failed save. A cancellation token cannot interrupt it.
- A Native AOT host that uses the EF writer is unverified (it needs a compiled model: [R-19](#other-items)).
- No statistics ([R-18](#other-items)), no time index ([R-17](#other-items)), no read API, no migrations, no `DbContext`, no retry or context pooling ([R-20](#other-items)).
- The durability check is the provider's own settings: no check of the file system, the journal mode or the disk's write cache.
- Windows was not tested.
- The EF write was measured on SQLite only, on one shared virtual machine, with noisy results and no per-write percentiles; nothing is claimed for another provider, disk or operating system.

**Risks.** A host that sets SQLite `synchronous` to `NORMAL` or `OFF` gets ACCEPTED and cannot satisfy a durable route, which is intended. A host that asserts durability for another provider without checking it gets COMMITTED that the writer cannot back: the assertion is the host's. A case-insensitive database turns two distinct keys into a `Conflict` (fail closed). EF Core is a runtime dependency of every consumer, including one that only uses JSONL.

## Other items

Each has a trigger and a one-line definition of done.

- **R-2 EF Core durable writer.** Trigger: a route needs required pre-action evidence, the only route that initially qualifies. Done when: a writer that can return COMMITTED is idempotent by (scope, event ID), rejects conflicting content, reads stored content back before COMMITTED on a retry, returns UNKNOWN on an ambiguous commit, and passes the [writer checklist](../implementing-a-writer.md#what-to-test) against SQLite (and PostgreSQL: R-15). Done on the feature branch, in this package and against SQLite only: see [R-2: EF Core writer](#r-2-ef-core-writer).
- **R-3 JSONL writer.** Trigger: file evidence is wanted. Done when: it writes one bounded canonical record per line (matching the [canonical record](../encoded-size-model.md) byte for byte, tested against the library), with one serialising owner per file, rotation under a quota and detection of an incomplete tail. Done on the feature branch: see [R-3: JSONL writer](#r-3-jsonl-writer).
- **R-4 `ILogger` adapter.** Trigger: a host wants events mirrored to diagnostics. Done when: an adapter maps events to log entries with no payload beyond the event's allowlisted fields, and logging stays off the hot path.
- **R-5 Integrity checkpoints.** Trigger: tamper evidence is required. Done when: signed checkpoints with independent retention and gap verification exist, and the claim in the docs is stated precisely.
- **R-6 Security projection and RPC sink adapter.** Trigger: the other packages adopt this contract. Done when: the projection (in the Security package) builds events using the [check-state convention](../event-reference.md#check-states) and the RPC sink adapter (in the host) forwards observations, with no dependency added to this package.
- **R-7 `nuget.config` with source mapping.** Trigger: packages beyond the approved pins are expected. Done when: a repository `nuget.config` clears the sources, lists nuget.org only, maps every package, and a restore from an empty package cache succeeds. Note, verified on a scratch copy: a mapping that does not name `Microsoft.NET.ILLink.Tasks` (the implicit package `IsAotCompatible` adds) fails a cold restore with NU1100, because the SDK's `library-packs` source is "not considered" once mapping is on. Map that package to nuget.org, or use a `*` pattern, and always test a cold restore.
- **R-8 `CHANGELOG`.** Trigger: before the first publish. Done when: a changelog records 0.1.0.
- **R-9 `SECURITY.md`.** Trigger: before the first publish. Done when: it says how to report a vulnerability and which versions are supported.
- **R-10 CI workflow.** Trigger: the maintainer wants automated builds. Done when: a workflow builds and tests on push and pull request, has no `tags:` trigger and no publish step (the build-input test enforces this), and sets the `CI` environment so the deterministic-build property applies.
- **R-11 AOT and consumer smoke projects.** Trigger: CI exists. Done when: a Native AOT smoke app and a consumer app that restores the packed package both run in CI, with no new package pins unless approved.
- **R-12 Per-file licence notices.** Optional, not required for the licence to apply.
- **R-13 Release checklist.** Done when: every step in the [release checklist](change-checklist.md#release-checklist-the-maintainers-gate-agents-never-tag-publish-or-release) is complete. Agents do not run it.
- **R-14 Measurement.** Trigger: a host exists, or a requirement is measured. Done when: latency percentiles, GC pauses and host-level figures are recorded in [performance](../performance.md). A lock-free or sharded writer is built only against a measured requirement. Recorded so far: the memory writer (23 December 2026) and the JSONL append, the EF write on a SQLite file and JSONL rotation (24 December 2026), on a shared virtual machine that was not quiet. Still missing: a repeat on a quiet or dedicated machine (the EF figures moved by a factor of two with the machine's load), per-write latency percentiles for the JSONL and EF writers, concurrent producers on the JSONL and EF writers, a large or long-lived table, events larger than the 562-byte one, Windows, and PostgreSQL ([R-15](#other-items)).
- **R-15 PostgreSQL verification, including sustained concurrency.** Trigger: a host wants the EF writer on PostgreSQL, or sustained concurrent gateway use (SQLite is a serial writer and blocks its calling thread while busy). Done when: the EF tests run against PostgreSQL (the model, `Committed` only with an asserted or verified durable commit, the resolution rule on a real primary-key violation, concurrent writers under sustained load, cancellation after dispatch), the durable-commit settings the writer should check or the host should assert are decided and documented, the provider-specific migration is shown, and the Npgsql provider is a test-only pin the maintainer approved. Until then no PostgreSQL support is claimed.
- **R-16 Split the EF code into its own package.** Trigger: a consumer objects to receiving EF Core for the JSONL or memory writer. Done when: `EccentricWare.Web3.Auditing.EntityFrameworkCore` is a separate package that depends on this one, this package has no runtime package dependency again (`runtime-dependencies-are-the-two-approved-ef-packages` returns to its old meaning), the public namespace and types are unchanged, and a migration note says what moves. It stays cheap because no type outside the EF namespace refers to an EF Core type (`EfBoundaryTests`).
- **R-17 Scoped time index for the EF table.** Trigger: browsing or purging by time is needed. Done when: a justified index (scope, then `observed_at_ms`) is added to the mapping with its migration note, the query plans are checked, and the schema table in [the EF page](../ef-writer.md#the-schema) is updated. Do not derive causal order from timestamps.
- **R-18 EF writer statistics.** Trigger: a host needs counters (writes by outcome, resolution reads, saturated, durability not verified) or a health signal. Done when: an immutable snapshot type like the other writers', balancing counters and tests that every write ends in exactly one counted outcome. Not built in this increment: it was an open question and a public type.
- **R-19 Native AOT with a compiled model for the EF writer.** Trigger: a host wants the EF writer in a Native AOT application. Done when: a compiled model that includes `Web3AuditRecord` is generated and a Native AOT publish of a consumer that uses the writer runs and stores a row, with the warnings that remain listed (they are EF Core's). The first run, with a stock model, failed with "Model building is not supported when publishing with NativeAOT. Use a compiled model.": see [compatibility](../compatibility-and-versioning.md#trimming-and-native-aot).
- **R-20 Retry inside the audit operation, and context pooling.** Trigger: a measured need, or a provider with transient failures. Done when: a bounded retry confined to the audit operation (EF Core's execution strategy, or the writer's own) is justified, its effect on the receipt rules is decided and tested, and context pooling is added only after measuring setup cost and testing tenant and connection-state reset. The writer retries nothing today. Baseline for the setup-cost measurement: a write through the EF writer allocated about 68 KB per call in the 24 December 2026 runs; where it goes was not profiled.
