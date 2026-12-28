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
- [ ] A new warning, or a new field on one, goes through `LogSignal`, takes a primitive that can hold no stored or caller text, gets an event ID in its source's range that was never used, a row in [the warning table](../logging.md#warnings-from-the-writers-and-the-reader) and a sentinel test (`diagnostics-carry-no-content-and-change-no-result`).
- [ ] Update `PublicAPI.Unshipped.txt`. Copy the line the RS0016 diagnostic prints for a new member; RS0017 names a stale line (a declared signature that no longer exists) to delete when a signature changes. 0.1.0 is released: to change or remove a signature that is in it, add a `*REMOVED*` line for the old signature (plus the line for a new one) and, while `PublicAPI.Shipped.txt` is empty, keep the old line beside it. Deleting the old line instead builds without a diagnostic, so check for that in review. A signature that no release holds is edited or deleted. `dotnet format analyzers` applies nothing here. Do not edit `PublicAPI.Shipped.txt`.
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
- [ ] Failure behaviour changes get a test through `FaultInjector` (before any byte, part way, after the line, flush, close, open, delete). Keep the internal seam minimal. A new thread, task, timer or parallel call anywhere in the JSONL, memory or log mirror writer fails `TheWritersOutsideEf_NeverStartATaskThreadTimerOrParallelWork_InAnyMethodLambdaOrStateMachine`: do not add one without a measured requirement and the maintainer's decision.
- [ ] Rerun the file tests on the platforms you can, and say which you could not (Windows behaviour is documented, not tested).
- [ ] No performance claim without a measurement ([testing and measurement](testing-and-measurement.md#measurement)). The append and the rotation scenario were measured ([performance](../performance.md#the-jsonl-and-ef-core-writers)); rerun `JsonlWriterBenchmarks` and `jsonl-rotation` after a change to the write path, rotation or retention, and update the page.
- [ ] Update [concepts](../concepts.md) (the single source for receipt trust), [memory-writer](../memory-writer.md) (the single source for the retry rule), [durable-evidence](../durable-evidence.md), [implementing-a-writer](../implementing-a-writer.md) and [troubleshooting](../troubleshooting.md).
- [ ] The no-key flow tests are the reference for how a host uses the contract. Keep them passing and truthful.

## If you change the EF Core writer

- [ ] The `ef-*` invariants and `runtime-dependencies-are-the-three-approved-packages` in [architecture and invariants](architecture-and-invariants.md), and the tests that hold each. A change to when COMMITTED is returned (the `synchronous` levels, the journal modes, a file database, the three PostgreSQL settings, where they are read and the `StrictDurabilityCheck` option that turns the reading on), to the resolution rule or to the order of the checks is a contract change: tightening or loosening it needs the maintainer's explicit acceptance, and `TheSynchronousLevelsThePagesName_AreExactlyTheOnesThatGiveCommitted_AndTheOthersGiveAccepted`, `TheEfDurabilityTable_NamesExactlyTheJournalModesTheWriterTreatsAsCrashSafe` and `TheEfDurabilityTable_NamesExactlyTheSettingsTheWriterTreatsAsDurableOnPostgreSql` fail until the pages say the same.
- [ ] [The EF page](../ef-writer.md): its schema table, limits table, settings table and receipt table are checked against the code (`TheEfSchemaTable_...`, `TheLimitsTables_...`, `TheEfSettingsTable_...`, `TheEfReceiptTable_...`); prose is not. A column, a length, the key or an index is a change to every host's migration (and to the migration helper, the scripts and the test snapshots: [the migrations page](../migrations.md)): say so in [compatibility](../compatibility-and-versioning.md) and bump the schema version only if the canonical record changes. Update [errors and outcomes](../errors-and-outcomes.md), [troubleshooting](../troubleshooting.md), [privacy](../privacy-and-data-handling.md), [concepts](../concepts.md), [durable evidence](../durable-evidence.md) and the package README where they restate it.
- [ ] Failures are injected with an EF Core interceptor (`CommandScript`, `PragmaInterceptor`, `TestContextFactory.FailCreate` in `TestSupport/EfTestKit.cs`), never with a seam in the writer. Tests use real SQLite files through `SqliteFile`, which clears the connection pool and deletes the directory, `-wal` and `-shm` files included, even when the test fails. Anything that makes a call wait for a SQLite lock runs it on another thread: the provider executes async calls synchronously.
- [ ] No EF Core type outside the EF namespace (`NoTypeOutsideTheEfNamespace_...`), no provider package in the shipping project, no `Task.Run`, `EnsureCreated` or `Migrate`, and the trim and AOT annotations unchanged unless the decision changes (`EfBoundaryTests`). After a change to EF code, re-run the manual Native AOT publish in [compatibility](../compatibility-and-versioning.md#trimming-and-native-aot): the Roslyn analysers do not see what ILC sees.
- [ ] SQLite and PostgreSQL 18 are tested. Do not claim another provider or version without running it (roadmap R-15). A change to the writer runs the PostgreSQL tests too ([testing](testing-and-measurement.md#postgresql-tests)).
- [ ] The table, the helper or the scripts changed: update `Web3AuditRecordConfiguration`, `Web3AuditMigrationBuilderExtensions`, `EfMigrationSample.cs` and [the migrations page](../migrations.md) together, rewrite the scripts, snapshots and the tests' compiled model with `AUDITING_UPDATE_GENERATED=1`, review the difference, and run the SQLite and PostgreSQL migration tests (`migrations-create-the-models-table`). Version 0.1.0 shipped with the table, so the helper must keep creating that table for the hosts that applied it: add a step, do not edit `v1`.
- [ ] `WriterBackedFlowTests` is the reference for how a host gates an action on a COMMITTED receipt from this writer (a lost acknowledgement, an UNKNOWN receipt and its retry, an injected failure). Keep it passing and truthful.
- [ ] No performance claim without a measurement. A write on a SQLite file was measured ([performance](../performance.md#the-jsonl-and-ef-core-writers)); rerun `EfWriterBenchmarks` after a change to the write path, the durability check or the resolution read, and update the page. The benchmark's figure is for SQLite on one machine. On PostgreSQL the `write-profile` and `throughput` phases of `read-path` give a write's allocation and the writer's rate ([performance](../performance.md#reads-and-the-ef-write-on-postgresql)); no write latency is claimed there, and no other provider is claimed.

## If you change the EF reader

- [ ] The `ef-read*` invariants and `stored-record-parsed-only-if-canonical` in [architecture and invariants](architecture-and-invariants.md). Anything that loosens what a returned row is compared with is a guarantee change: the maintainer decides it.
- [ ] A query or a command text: the plan tests on both providers (`EfAuditReaderPlanTests`, the large one with `AUDITING_PG_HEAVY=1`), the command-text test, the isolation tests and an index for it (which changes the table: see above). Run the contract tests on both providers.
- [ ] [Reading the audit table](../reads.md): its limits, settings, status and query tables are checked against the code. A new limit or status is public API.
- [ ] The allocation tests (`EfAuditReaderAllocationTests`) after anything on the read path. The approved budgets are per call and per further row on PostgreSQL ([decision log](decision-log.md#proposed-budgets), and the [line raised since](decision-log.md#decided-by-the-maintainer-the-validated-point-lookup-and-the-unpooled-factory-budget)); no test holds them, so measure them after a change that can move them. `ProviderName`, and a named parameter or an unaliased column on PostgreSQL, each cost hundreds of bytes per call or more.
- [ ] Re-run the manual Native AOT publish of a reader consumer.

## Constants

Keep `Max*`, the writer defaults and `MinimumEventBytes` as `public const` until 1.0, then move them to `static readonly` if they are expected to change. Changing a `const` value is a recompile-required change for consumers: say so in the change.

## Documentation rules

- One source of truth per fact; link instead of repeating. Single sources: limits in the two limits tables; the retry rule in memory-writer; receipt trust in concepts; hash references in event-reference; durability levels in durable-evidence (a test pins that table); invariants in architecture-and-invariants.
- Every C# block is copied from `DocSamples.cs` and preceded by `<!-- sample: name -->`, except the migration samples of the migrations page, which come from `EfMigrationSample.cs` and are preceded by `<!-- migration-sample: name -->`. Edit the sample first.
- User pages do not refer to "v3" or to documents readers cannot see. State the rule in the page.

## Verify

For a pull request run the full [verification matrix](testing-and-measurement.md#verification-matrix): it states the steps, including the ten consecutive runs, the invariant-globalization run, the documentation tests from a path containing `scratchpad`, the dependency and pack inspections and when a benchmark rerun is needed. The short form:

- [ ] `dotnet build EccentricWare.Web3.Auditing.slnx -c Release --no-incremental` has no warnings.
- [ ] `dotnet test EccentricWare.Web3.Auditing.slnx -c Release` passes, including `DocumentationTests` and `BuildInputTests`.
- [ ] `dotnet list EccentricWare.Web3.Auditing.slnx package --include-transitive`: no new runtime dependency. The shipping project's direct packages are the three approved runtime packages, the private analyser and the implicit ILLink task; the Sqlite provider appears only under the test project.
- [ ] Nothing under `deps/`, `docs/specs/` or `scratchpad/` is a build input or is staged.
- [ ] If you touch `.github/workflows` or `scripts/check-package.sh`, run `WorkflowTests` and `CheckPackageScriptTests`, run each changed shell snippet locally, and parse the YAML (a workflow only runs on GitHub, so nothing here shows that a run succeeds). `WorkflowTests` holds the expected `run:` scripts, checkout inputs, conditions, triggers, shell, workflow `env` and publish-job keys, so a deliberate change to one of them changes its expected value there too.
- [ ] If the cost of an append may have changed, rerun the measurements.

## Release checklist (the maintainer's gate; agents never tag, publish or release)

An agent prepares nothing here without the maintainer's instruction. The steps, in order:

- [ ] Review [the roadmap](roadmap.md): is any item triggered or targeted at this release?
- [ ] Confirm the version in `Directory.Build.props` (0.1.0 is published, so a further release needs a new number). Version numbers are the maintainer's, and the tag must equal this version: see [Releasing](#releasing-through-releaseyml).
- [ ] Confirm the licence (`GPL-3.0-only`) and the copyright holder (`EccentricBlock`) in the project file and both README licence sections.
- [ ] Merge to `main`, then publish a GitHub release whose tag is `v<version>` on the merged commit. That is the trigger for `release.yml`; read [Releasing](#releasing-through-releaseyml) first (the `production` environment must be protected before this step). No agent creates the tag or the release.
- [ ] Switch the package README's absolute links from `blob/main` to `blob/v<version>`.
- [ ] Move the contents of `PublicAPI.Unshipped.txt` into `PublicAPI.Shipped.txt` (keep one `#nullable enable` header; apply `*REMOVED*` lines) and leave only the header in `PublicAPI.Unshipped.txt`.
- [ ] After the first publish, set `EnablePackageValidation` and `PackageValidationBaselineVersion` to 0.1.0 for the next release.
- [ ] Recommended: add a `CHANGELOG` and `SECURITY.md` (roadmap R-8, R-9). 0.1.0 was published without them.
- [ ] Move the entries under [After 0.1.0](../compatibility-and-versioning.md#after-010-not-in-the-published-package) to a section for the new version, and update the notes on the user pages that say a change is not in 0.1.0.
- [ ] The consumer-smoke and Native AOT smoke projects (R-11) are planned and not built. `ci.yml` and `release.yml` are on `main`. `ci.yml` has passed on GitHub ([continuous integration](testing-and-measurement.md#continuous-integration)). `release.yml` published 0.1.0 ([what that run showed](#releasing-through-releaseyml)). Read each run, do not assume it.
- [ ] Run the [verification matrix](testing-and-measurement.md#verification-matrix), including the pack to a scratch directory (nuspec version, licence expression, copyright, a dependency group of exactly `Microsoft.EntityFrameworkCore`, `Microsoft.EntityFrameworkCore.Relational` and `Microsoft.Extensions.Logging.Abstractions` as minimum versions, `LICENSE` identical), and delete the output.
- [ ] Update the [decision log](decision-log.md) and the [roadmap](roadmap.md).

## Releasing through release.yml

Tagging, publishing and releasing are the maintainer's gate, and no agent does them: an agent does not create a tag or a release, does not start a workflow on GitHub (the dry run included) and does not push a package. This section says what the maintainer has in place and what happens when a release is published. `.github/workflows/release.yml` was written and checked locally (its scripts run, the YAML parses, `actionlint` is clean, and `WorkflowTests` pins its security rules). It published 0.1.0 on 28 December 2026 (see "What the first release showed" below).

**What must be in place before a release**

- A nuget.org Trusted Publishing policy for `EccentricWare.Web3.Auditing` that names this repository, the workflow file `release.yml` and the environment `production`. The workflow assumes the environment name; check the policy for it (the open decision in the [decision log](decision-log.md#open-decisions-for-the-human)). 0.1.0 was published through this policy.
- A GitHub environment named `production` (repository settings, Environments) with its protection **in place before a release**. This is required, not optional. nuget.org's policy checks the repository, the workflow file name and the environment, not the ref. A `release` event runs `release.yml` from the tagged commit, and a manual run runs the file from the dispatched ref (once `release.yml` is on the default branch), so anyone who can push a branch or create a tag can run an edited `release.yml` that names `production`. The on-`main` guard lives in that same file and cannot stop them. The environment's rules are the only control on which ref can publish. Set all of these:
  - Deployment branches and tags: selected branches and tags only, with the tag rule `v*`. Add `[0-9]*` only if the unprefixed tag form is kept (see "Tag form" below).
  - Required reviewers, so a person approves each publish.
  - Consider a repository tag ruleset that restricts who can create, move or delete `v*` tags.

  What a read-only look at GitHub showed on 25 December 2026 (no setting was changed by an agent): the `production` environment exists with **no protection rules and no deployment branch policy**, the repository is public with no branch protection or ruleset on `main`, `NUGET_USER` exists as an environment secret, and the RPC sibling's `production` environment restricts deployments to the tag pattern `v*`. Until the rules above are set, the environment protects nothing.
- A secret named `NUGET_USER` holding the nuget.org username (profile name) of the person who created the Trusted Publishing policy, not an organisation that owns it. It is a user name, not an API key and not an email address. It is the only secret the workflows read. Keep it an environment secret of `production`: the gates job has no environment (`WorkflowTests` holds that), so the code it runs cannot read it.
- **Tag form.** The workflow accepts the tags `v0.1.0` and `0.1.0`, but a `v*` deployment rule blocks the unprefixed form. Choose one form. 0.1.0 used `v0.1.0`, and this guide recommends `v*` only ([open decision 15](decision-log.md#open-decisions-for-the-human)).
- The change merged to `main`, the version in `Directory.Build.props` final, and the rest of the [release checklist](#release-checklist-the-maintainers-gate-agents-never-tag-publish-or-release) done.

**A release**

1. Publish a GitHub release (not a draft) with the tag `v<version>`, created on the merged commit on `main`. The tag, apart from an optional leading `v`, must equal the `Version` in `Directory.Build.props` exactly. The workflow never derives the version from the tag.
2. `release.yml` runs the `gates` job (no secret, no OIDC permission, no environment). For a release event it fails if the checked-out commit is not the commit the event named (a tag deleted and created again between the event and the checkout), or if that commit is not reachable from `origin/main` (guards the maintainer did not ask for: delete the step "Check the release commit is on main" to drop them). These guard against mistakes, not against someone who can edit `release.yml` in the tagged commit: the `production` environment rules are the control for that. It also fails if the tag is not strict SemVer or does not equal the props version, or if any of these fails: restore, Release build with warnings as errors, the tests (a second run with `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`), the vulnerable-package check, `dotnet pack` with no version override, and `scripts/check-package.sh`. The script checks exactly one `.nupkg` and one `.snupkg` named for the version, the nuspec id and version of both, the nuspec dependency group (exactly the three approved runtime packages at 10.0.15), the licence expression `GPL-3.0-only`, no `packageTypes` element in the `.nupkg`, the package contents (only the library, its XML documentation, `LICENSE`, `README.md` and metadata) and that `LICENSE` and `README.md` are the repository files, byte for byte. The job then records the SHA-256 of both files and uploads them as the `packages` artefact, and passes the hash of that record on as a job output.
3. The `publish` job runs only for a `release` event whose gates produced a version. It waits for the `production` environment's approval (the environment must require reviewers), downloads the artefact, checks that the record is the one the gates made and that the files match it, and only then calls `NuGet/login` (so a failed check never mints a key). It never checks out, restores, builds, packs or runs package code. It pushes the `.nupkg` and then the `.snupkg` with `dotnet nuget push` and the key from the login step.
4. Check nuget.org for the package and its symbols, then do the checklist item that follows a publish (the validation baseline for the next release).

**Dry run.** `workflow_dispatch` on `release.yml` runs the gates job only, for the props version: the publish job's condition needs a `release` event, so a manual run cannot publish. The maintainer starts it (Actions, Release, Run workflow). GitHub runs a `workflow_dispatch` only if the workflow file exists on the default branch, and `release.yml` is on `main`, so the dry run is possible; do it before publishing the release. It skips the release-commit guard (release events only), so it can also run from a branch to test an edit to the workflow. It **never runs the publish job** (download, verify, login, push): only a release does.

**The vulnerable-package check reads a live advisory feed.** `dotnet list package --vulnerable --include-transitive` runs in `ci.yml` and in the release gates over the whole solution, test and benchmark dependencies included. A new advisory against any package can therefore fail pull requests and the release gates until the package is updated or the advisory is dealt with.

**What the first release showed, and what it did not.**

- Run 52329613515 (28 December 2026, release `v0.1.0`, commit `de2fc20`): the gates passed on each of three attempts; the publish job failed at the NuGet login step on the first two and succeeded on the third, pushing the `.nupkg` and then the `.snupkg`. The cause of the two failures is not recorded here.
- So the Trusted Publishing policy, `NUGET_USER`, both pushes to nuget.org and `dotnet` on the publish job's PATH without `setup-dotnet` have each worked once. Whether `--no-symbols` kept the first push from uploading the symbols too was not checked (a local fake NuGet v3 server confirmed the CLI behaviour).
- If a later runner image leaves `dotnet` off the publish job's PATH, adding `setup-dotnet` to that job is the one-step fix (the RPC publish job installs an SDK). `WorkflowTests` pins the publish job step by step, so the change also needs three edits there, made on purpose: the expected step texts (`PublishSteps`, which fixes the step count), the allow-list of actions in `PublishJobProblems`, and its forbidden-list entry for `actions/setup-dotnet`. Any change to a push line, a login or download input or a record check in that job needs its expected text in `PublishSteps` changed too.
- The PostgreSQL tests have run and passed on GitHub in `ci.yml`, its `postgres-heavy` job included, with the reader's million-row plan test and the soak run (commit `ba18098`); the release gates ran the suite without the large tier, in both globalization modes, for 0.1.0. Both workflows run the whole suite, so both need a Docker daemon and pull two images from Docker Hub without signing in (its anonymous pull limit applies).
- `ci.yml`'s first run was 51766212123 on pull request 2, 25 December 2026: every step passed on an ubuntu-24.04 runner, including the pinned SDK band, both test runs, the vulnerable-package check and the package check. That run also showed that the pinned actions resolve, that the 10.0.1xx band pin works on the runner image, that `unzip` and `bash` are there for `scripts/check-package.sh`, and that the whole suite passed on a shared hosted runner, as it has on later runs. None of this says anything about OIDC, the environment or nuget.org. `WorkflowTests` runs the version step and the release-commit guard of `release.yml` against a fake `dotnet` and a scratch git repository, which is not a run on GitHub.
- That a `release` event runs the workflow file from the tag's commit is observed on the sibling's runs, not documented by GitHub.
- On 25 December 2026 the `production` environment's protection was empty (see above). Setting it is the maintainer's.
- The tag-move race (the guard tested `GITHUB_SHA` while the checkout fetched the tag ref) was found by independent review and is fixed by requiring `HEAD` to equal `GITHUB_SHA`. The fix is tested on a scratch repository only.

**A duplicate or failed push.** There is no `--skip-duplicate`: nuget.org answers 409 Conflict for a version it already holds, and a re-release of an existing version fails loudly. If the `.nupkg` push succeeds and the `.snupkg` push fails, a re-run fails with 409 on the `.nupkg`. Download the `packages` artefact of the run and push the symbols by hand with an API key created on nuget.org: `dotnet nuget push EccentricWare.Web3.Auditing.<version>.snupkg --api-key <key> --source https://api.nuget.org/v3/index.json`. A version that nuget.org holds can be unlisted, not reused: a fix needs a new version, which is the maintainer's decision. If the gates fail on a tag, nothing was published: fix the cause, delete the release and the tag, and publish again.

**Platforms.** The workflows run on `ubuntu-24.04` only. The tests have been verified on Linux x64 alone, so Windows, macOS and arm64 jobs are not added: see [R-21](roadmap.md#other-items) and [R-35](roadmap.md#other-items).

**Pins.** Every action is pinned to a commit with a version comment. A pin is updated by hand, checked against the action's tag (`WorkflowTests` checks the form, not the tag) ([R-36](roadmap.md#other-items)).

**Switching to a tag trigger.** The sibling RPC package publishes when a `v*` tag is pushed. To do the same, replace the `release` trigger with `push: tags: ["v*"]` and make the publish job's `if` test `github.ref` instead of the event name; `WorkflowTests` pins the current form and changes with it.

## Definition of done

Build with 0 warnings; tests green; `PublicAPI.Unshipped.txt` in step; documentation and the [decision log](decision-log.md) updated; independent read-only review done and material findings resolved or explicitly accepted; the version and any release stay a human gate. The main thread alone commits and pushes, on the current feature branch, and never tags.
