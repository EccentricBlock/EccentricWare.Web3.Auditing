# Change checklist

Use this for any change to behaviour or public API. Entry point: [agent-start-here.md](../../agent-start-here.md). The binding rules are in [AGENTS.md](../../AGENTS.md).

## Before you edit

- [ ] Read the affected code, its callers, its tests, the documentation page that owns it and the invariants in [architecture and invariants](architecture-and-invariants.md).
- [ ] Check repository state: branch, protection, unrelated staged or unstaged work. Preserve it. Only the main thread stages, commits or pushes.
- [ ] State the observable acceptance criteria. Decide whether the change touches a contract: receipt semantics, a limit, the allowlist, the canonical record or fingerprint, the schema version or the public API.
- [ ] If the change adds a package, stop and ask the maintainer. A needed change in `deps/` (RPC or DataTypes) is a separate change in that repository.

## Test first

- [ ] Add or update an automated test that fails for the reason you are fixing or adding. **For a defect, run the new test on the unfixed code and see it fail for the stated reason before you fix it.**
- [ ] Cover normal behaviour, both sides of every boundary (in UTF-8 bytes with multibyte characters), invalid and adversarial input and failure paths.
- [ ] For writer changes, assert invariants under contention and extend the differential test if behaviour changes.
- [ ] After the change, mutate the new logic once and confirm a test fails ([testing and measurement](testing-and-measurement.md)).

## Implement

- [ ] Keep the simplest readable solution. No background queue, no `Task.Run`, no LINQ on the append path, no pooling, no custom allocator unless a measurement justifies it.
- [ ] XML-document every public member.
- [ ] Update `PublicAPI.Unshipped.txt`. Copy the line the RS0016 diagnostic prints for a new member; RS0017 names a stale line (a declared signature that no longer exists) to delete when a signature changes. For a change or removal before the first release, delete or edit the line; after a release use a `*REMOVED*` line for the old signature plus a line for the new one. `dotnet format analyzers` applies nothing here. Do not edit `PublicAPI.Shipped.txt`.
- [ ] A constructor change affects every caller: parameter order and defaults are public API (compiled callers break). Add optional parameters at the end only, then update the constructor block in [event-reference](../event-reference.md) (a test compares it with the reflected constructor), `EventSpec.Build`, `RandomEvents`, `BenchEvents`, the samples and the tests that call it. **Policy** ([compatibility and versioning](../compatibility-and-versioning.md#policy)): add optional parameters only at the end, record a `*REMOVED*` line for the old signature plus a line for the new one in `PublicAPI.Unshipped.txt`, never reorder or retype a parameter, and consider static factories before 1.0.
- [ ] Update `PublicSurfaceTests` for a new public type and the package README type list.
- [ ] Do not change the version and do not add another version or release input (`BuildInputTests` fails if you do).

## If you add or change an event field

Every coupled place, in one change. "Enforced" names the test that fails if you forget it; "manual" means nothing fails, so check it yourself. A throwaway experiment (an optional `string?` field added to the constructor and the property, then reverted) showed which are which.

- [ ] The constructor parameter (position, default), its XML `param` tag (the build fails without it, CS1573) and its `PublicAPI.Unshipped.txt` lines (the build fails without them, RS0016). **Enforced by the build.**
- [ ] The validation in `AuditFieldRules`, the kind rules in `ValidateKindRules` and the XML docs. **Manual**, except that a string property missing from the test helpers fails the next item.
- [ ] `EventSpec.WithField` and the `EventSpec.RequiredIdentifierFields`, `OptionalIdentifierFields` and `AllIdentifierFields` lists (the per-field rejection tests walk them; `ReferenceFields` derives from them). **Enforced by** `EveryPublicStringProperty_IsInTheIdentifierFieldLists_OrDocumentedAsExcluded` and `TheIdentifierFieldLists_AreExactlyTheConstructorsStringParameters`. The hard-coded name lists that used to sit in `Web3AuditEventValidationTests` now derive from `EventSpec`. The two read-back switches there (`ReadField`, `ReadBack`) still need an arm for a new field: a missing arm fails loudly in the default branch, so this is enforced by those tests.
- [ ] `EventSpec` itself (a property, and `EventSpec.Build`) and the variant table `EventVariants.Table()`. **Enforced by** `EveryPublicContentProperty_HasVariants_SoANewFieldCannotBeForgotten` and the equality and fingerprint tests that walk it.
- [ ] `MaximalEvents` (decision and outcome specs): the field must be non-default in one of them. **Enforced by** `EveryContentProperty_IsNonDefaultInAMaximalEvent`. `EncodedSizeTests` uses `MaximalEvents`, not a second hand-built copy.
- [ ] `Equals` and `GetHashCode`. **Enforced by** the variant tests (a field left out of `Equals` fails them).
- [ ] The canonical size and fingerprint pass in `AuditEncodedSize` (one pass for both) and `Web3AuditEvent.ComputeCanonical`. **Manual** for a field nobody sets; once `MaximalEvents` sets it, `LargestValidDecision_FitsTheDefaultPerEventLimit` and the fingerprint tests compare it with the independent encoder.
- [ ] The byte encoder `AuditCanonicalEncoder`, which mirrors that pass member by member (a member, its omission rule, its name table or its order). **Enforced by** `AuditCanonicalEncoderTests` (bytes equal the reference text, length equals the cached size, FNV-1a equals the fingerprint, over fixed cases, `MaximalEvents`, every enum value and the random events), once the field is set in those cases.
- [ ] The independent `ReferenceEncoder`. **Manual** (it must be updated by hand; the tests then compare it with the library).
- [ ] The pinned figures in `EncodedSizeTests` (smallest event 128, the worked decision 225, the multibyte examples, the largest valid event) and the fingerprint known-answer vector. **Enforced by** `TheMultibyteSizeTable_AsciiRows_MatchTheCode`, `TheMultibyteSizeTable_NonAsciiRows_MatchTheCode` and `TheDocumentedKnownAnswerFingerprintAndSizes_MatchTheCode` for the documented figures.
- [ ] `RandomEvents` (the 2,000-event generator) and `BenchEvents` (benchmark events). **Manual.**
- [ ] The enum coverage in `EnumEncodingCoverageTests` if the field is an enum written by name. **Enforced by** `TheSpecs_CoverEveryValueOfEveryNamedEnum` for the existing enums. A new enum needs its own loop: **manual**.
- [ ] Receipts, if the field should participate in binding (it already does through the fingerprint). **Manual.**
- [ ] Documentation: [event-reference](../event-reference.md) (fields, rules by kind, limits table), the constructor block there (**enforced by** `TheConstructorSignatureBlock_MatchesTheReflectedConstructor`), [encoded-size-model](../encoded-size-model.md) (members table, worked examples, `json-size` figures: **enforced** for the figures), [errors-and-outcomes](../errors-and-outcomes.md), [privacy](../privacy-and-data-handling.md) and the package README. The prose is **manual**.
- [ ] Raise `Web3AuditEvent.CurrentSchemaVersion` if records an earlier version produced would change (any change to a member name, order, encoding or presence rule). A bump needs a migration note for durable writers that store fingerprints, a re-derivation of the limits and the largest-event figure, and a note in the [decision log](decision-log.md). **Manual.**
- [ ] Rerun the measurements and update [performance](../performance.md) and `docs/performance-data/`. **Manual.**
- [ ] A new field must be an owned, bounded, allowlisted value. No free text, no dictionary, no URL, no borrowed memory. **Review.**

## If you change a limit, allowlist rule or kind rule

- [ ] Update the limits tables in [event-reference](../event-reference.md), [memory-writer](../memory-writer.md), [jsonl-writer](../jsonl-writer.md) and [ef-writer](../ef-writer.md) (tests compare them with the constants, and `TheLimitsTables_LargestEventRow_MatchesAConstructedEvent` compares the largest-event row with a constructed event), the privacy page, the error table and the package README.
- [ ] Re-check that validation still rejects secrets and control characters at the new surface, and run the false-positive corpus.

## If you change receipt or writer semantics

- [ ] Re-prove the invariants: never COMMITTED, bounds before eviction, binding, counters balance, eviction ends deduplication, and `only-durable-writers-commit` (a writer that does not report `Durable` never returns COMMITTED).
- [ ] A new or changed receipt reason: the matrix in `AuditReceipt` (`IsCoherent` and the constructor XML docs), the hand-written lists in `AuditReceiptTests`, the table in [errors and outcomes](../errors-and-outcomes.md#which-reasons-each-status-allows) (**enforced by** `TheCoherenceMatrix_MatchesTheReceiptConstructor`), `PublicSurfaceTests` (the pinned values), `PublicAPI.Unshipped.txt`, the `Describe` sample and the docs that list reasons.
- [ ] A new writer type: type-exact `WriterId` and `Durability` members, one entry in `AuditWriterRegistry` (`TestSupport/`), and the battery in `OutcomeBattery` extended if it reaches a new outcome. **Enforced by** `EveryConcreteWriterInTheAssembly_HasAnEntryInTheRegistry`. A writer that owns files, connections or threads: the registry factory builds them fresh and the `WriterFixture` disposes them and removes any directory, even when a test fails.

## If you change the JSONL writer

- [ ] File format, names, the lock file, rotation, retention, dedup window, counters, or what a receipt means: the six `jsonl-*` invariants in [architecture and invariants](architecture-and-invariants.md) and the tests that hold each.
- [ ] [The JSONL page](../jsonl-writer.md): its limits table, settings table, receipt table and statistics table are checked against the code (`TheLimitsTables_...`, `TheJsonlSettingsTable_...`, `TheJsonlReceiptTable_...`, `TheJsonlStatisticsTable_...`), and so is the sizing example (`TheJsonlSizingExample_IsRecomputedFromItsInputs`); the rest of the prose is not. Update [errors and outcomes](../errors-and-outcomes.md), [troubleshooting](../troubleshooting.md), [privacy](../privacy-and-data-handling.md), [concepts](../concepts.md) and the package README where they restate it.
- [ ] A change to the canonical record is a change to every file the writer has produced ([the model page](../encoded-size-model.md), schema version, [compatibility](../compatibility-and-versioning.md)).
- [ ] Failure behaviour changes get a test through `FaultInjector` (before any byte, part way, after the line, flush, close, open, delete). Keep the internal seam minimal. A new thread, task, timer or parallel call anywhere in the JSONL or memory writer fails `TheJsonlAndMemoryWriters_NeverStartATaskThreadTimerOrParallelWork_InAnyMethodLambdaOrStateMachine`: do not add one without a measured requirement and the maintainer's decision.
- [ ] Rerun the file tests on the platforms you can, and say which you could not (Windows behaviour is documented, not tested).
- [ ] No performance claim without a measurement ([testing and measurement](testing-and-measurement.md#measurement)). The append and the rotation scenario were measured ([performance](../performance.md#the-jsonl-and-ef-core-writers)); rerun `JsonlWriterBenchmarks` and `jsonl-rotation` after a change to the write path, rotation or retention, and update the page.
- [ ] Update [concepts](../concepts.md) (the single source for receipt trust), [memory-writer](../memory-writer.md) (the single source for the retry rule), [durable-evidence](../durable-evidence.md), [implementing-a-writer](../implementing-a-writer.md) and [troubleshooting](../troubleshooting.md).
- [ ] The no-key flow tests are the reference for how a host uses the contract. Keep them passing and truthful.

## If you change the EF Core writer

- [ ] The seven `ef-*` invariants and `runtime-dependencies-are-the-two-approved-ef-packages` in [architecture and invariants](architecture-and-invariants.md), and the tests that hold each. A change to when COMMITTED is returned (the `synchronous` levels, the journal modes, a file database), to the resolution rule or to the order of the checks is a contract change: tightening or loosening it needs the maintainer's explicit acceptance, and `TheSynchronousLevelsThePagesName_AreExactlyTheOnesThatGiveCommitted_AndTheOthersGiveAccepted` and `TheEfDurabilityTable_NamesExactlyTheJournalModesTheWriterTreatsAsCrashSafe` fail until the pages say the same.
- [ ] [The EF page](../ef-writer.md): its schema table, limits table, settings table and receipt table are checked against the code (`TheEfSchemaTable_...`, `TheLimitsTables_...`, `TheEfSettingsTable_...`, `TheEfReceiptTable_...`); prose is not. A column, a length, the key or the index is a change to every host's migration: say so in [compatibility](../compatibility-and-versioning.md) and bump the schema version only if the canonical record changes. Update [errors and outcomes](../errors-and-outcomes.md), [troubleshooting](../troubleshooting.md), [privacy](../privacy-and-data-handling.md), [concepts](../concepts.md), [durable evidence](../durable-evidence.md) and the package README where they restate it.
- [ ] Failures are injected with an EF Core interceptor (`CommandScript`, `PragmaInterceptor`, `TestContextFactory.FailCreate` in `TestSupport/EfTestKit.cs`), never with a seam in the writer. Tests use real SQLite files through `SqliteFile`, which clears the connection pool and deletes the directory, `-wal` and `-shm` files included, even when the test fails. Anything that makes a call wait for a SQLite lock runs it on another thread: the provider executes async calls synchronously.
- [ ] No EF Core type outside the EF namespace (`NoTypeOutsideTheEfNamespace_...`), no provider package in the shipping project, no `Task.Run`, `EnsureCreated` or `Migrate`, and the trim and AOT annotations unchanged unless the decision changes (`EfBoundaryTests`). After a change to EF code, re-run the manual Native AOT publish in [compatibility](../compatibility-and-versioning.md#trimming-and-native-aot): the Roslyn analysers do not see what ILC sees.
- [ ] Only SQLite is tested. Do not claim another provider without running it (roadmap R-15).
- [ ] `WriterBackedFlowTests` is the reference for how a host gates an action on a COMMITTED receipt from this writer (a lost acknowledgement, an UNKNOWN receipt and its retry, an injected failure). Keep it passing and truthful.
- [ ] No performance claim without a measurement. A write on a SQLite file was measured ([performance](../performance.md#the-jsonl-and-ef-core-writers)); rerun `EfWriterBenchmarks` after a change to the write path, the durability check or the resolution read, and update the page. The figure is for SQLite on one machine: no other provider is claimed.

## Constants

Keep `Max*`, the writer defaults and `MinimumEventBytes` as `public const` until 1.0, then move them to `static readonly` if they are expected to change. Changing a `const` value is a recompile-required change for consumers: say so in the change.

## Documentation rules

- One source of truth per fact; link instead of repeating. Single sources: limits in the two limits tables; the retry rule in memory-writer; receipt trust in concepts; hash references in event-reference; durability levels in durable-evidence (a test pins that table); invariants in architecture-and-invariants.
- Every C# block is copied from `DocSamples.cs` and preceded by `<!-- sample: name -->`. Edit the sample first.
- User pages do not refer to "v3" or to documents readers cannot see. State the rule in the page.

## Verify

For a pull request run the full [verification matrix](testing-and-measurement.md#verification-matrix): it states the steps, including the ten consecutive runs, the invariant-globalization run, the documentation tests from a path containing `scratchpad`, the dependency and pack inspections and when a benchmark rerun is needed. The short form:

- [ ] `dotnet build EccentricWare.Web3.Auditing.slnx -c Release --no-incremental` has no warnings.
- [ ] `dotnet test EccentricWare.Web3.Auditing.slnx -c Release` passes, including `DocumentationTests` and `BuildInputTests`.
- [ ] `dotnet list EccentricWare.Web3.Auditing.slnx package --include-transitive`: no new runtime dependency. The shipping project's direct packages are the two approved EF Core packages, the private analyser and the implicit ILLink task; the Sqlite provider appears only under the test project.
- [ ] Nothing under `deps/`, `docs/specs/` or `scratchpad/` is a build input or is staged.
- [ ] If the cost of an append may have changed, rerun the measurements.

## Release checklist (the maintainer's gate; agents never tag, publish or release)

An agent prepares nothing here without the maintainer's instruction. The steps, in order:

- [ ] Review [the roadmap](roadmap.md): is any item triggered or targeted at this release?
- [ ] Confirm the version in `Directory.Build.props` (0.1.0 for the first release). Version numbers are the maintainer's.
- [ ] Confirm the licence (`GPL-3.0-only`) and the copyright holder (`EccentricBlock`) in the project file and both README licence sections.
- [ ] Tag `v0.1.0` on the merged commit. The sibling RPC package's release workflow triggers on `v*` tags (read `deps/EccentricWare.Web3.RPC/.github/workflows/release.yml` for the convention); this repository has no workflow yet, and nothing is created here.
- [ ] Switch the package README's absolute links from `blob/main` to `blob/v0.1.0`.
- [ ] Move the contents of `PublicAPI.Unshipped.txt` into `PublicAPI.Shipped.txt` (keep one `#nullable enable` header; apply `*REMOVED*` lines) and leave only the header in `PublicAPI.Unshipped.txt`.
- [ ] After the first publish, set `EnablePackageValidation` and `PackageValidationBaselineVersion` to 0.1.0 for the next release.
- [ ] Recommended before the first publish: add a `CHANGELOG` and `SECURITY.md` (roadmap R-8, R-9).
- [ ] The maintainer's call for 0.1.0, planned for the release after it: a CI workflow without release or tag triggers (R-10), then the consumer-smoke and AOT smoke projects (R-11). Add release automation only if the maintainer asks for it.
- [ ] Run the [verification matrix](testing-and-measurement.md#verification-matrix), including the pack to a scratch directory (nuspec version, licence expression, copyright, a dependency group of exactly `Microsoft.EntityFrameworkCore` and `Microsoft.EntityFrameworkCore.Relational` as minimum versions, `LICENSE` identical), and delete the output.
- [ ] Update the [decision log](decision-log.md) and the [roadmap](roadmap.md).

## Definition of done

Build with 0 warnings; tests green; `PublicAPI.Unshipped.txt` in step; documentation and the [decision log](decision-log.md) updated; independent read-only review done and material findings resolved or explicitly accepted; the version and any release stay a human gate. The main thread alone commits and pushes, on the current feature branch, and never tags.
