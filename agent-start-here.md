# Agent start here

Entry document for a coding agent with no prior context on this repository. Read it first, then follow the read order. Facts here were checked against the repository when this document was last updated. Recount anything you quote, such as test totals.

## What this is

`EccentricWare.Web3.Auditing` is a .NET 10 library: the smallest shared audit contract that Chaindall and the Security library need. It contains:

- `Web3AuditEvent`: one immutable, validated record covering verification, decision and linked outcome events, with a cached canonical size and a content fingerprint;
- `AuditReceipt` (COMMITTED, ACCEPTED, FAILED, UNKNOWN), built from the event it is for;
- `IAuditWriter` with `ValueTask<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken)` and two default members, `WriterId` and `Durability` (`AuditWriterDurability`: `Unspecified`, `Volatile`, `BestEffortPersistent`, `Durable`), that describe a writer. Only a `Durable` writer returns COMMITTED (`only-durable-writers-commit`);
- `JsonlAuditWriter`, the default writer: a file writer (options, statistics): one canonical record per line in a directory it owns, rotation under a quota, expiry, an incomplete-tail check and a degraded flag (`BestEffortPersistent`; never COMMITTED);
- the EF Core writer, in the namespace `EccentricWare.Web3.Auditing.EntityFrameworkCore` of the same package: `Web3AuditRecord` (table `web3_audit_events`), `modelBuilder.AddWeb3Auditing()`, `db.StageWeb3Audit(entry)` (tracks a row, no receipt), `migrationBuilder.CreateWeb3AuditTable()` / `DropWeb3AuditTable()` with SQL scripts under `docs/sql/` ([migrations](docs/migrations.md)), and `EfAuditWriter<TContext>` with `EfAuditWriterOptions` (`Durable`: the one writer that returns COMMITTED, and only when durability is verified or, where the writer makes no check, asserted by the host). SQLite and PostgreSQL 18 are tested, and durability is verified on SQLite, and on PostgreSQL only with the opt-in `StrictDurabilityCheck`; without that option, and on any other provider, COMMITTED rests on `AssertDurableCommit`;
- the EF reader in the same namespace: `EfAuditReader<TContext>` with `EfAuditReaderOptions`, returning `AuditRowPage` (rows without the record, in pooled memory, to be disposed) or `AuditEventPage` (validated events) with an `AuditReadStatus` ([reads](docs/reads.md));
- `MemoryAuditWriter`, one bounded in-memory writer with options and loss counters (`Volatile`);
- `LogMirrorAuditWriter`, which copies each event to `ILogger` at one of three content levels (`Volatile`; never COMMITTED; its ACCEPTED means only that the logger call returned) ([logging](docs/logging.md));
- the canonical encoded-size model its byte limits use;
- optional `ILogger` warnings from the JSONL writer, the EF Core writer and the reader (a `Logger` option; rate limited; nothing of an event or a message) ([logging](docs/logging.md#warnings-from-the-writers-and-the-reader)).

It has exactly three runtime package dependencies, `Microsoft.EntityFrameworkCore`, `Microsoft.EntityFrameworkCore.Relational` and `Microsoft.Extensions.Logging.Abstractions` (minimum 10.0.15, no upper bound; EF Core by maintainer decision, the third under the maintainer's pre-approval of packages with the choice awaiting confirmation), which every consumer receives, including one that only uses the memory or JSONL writer. The version is **0.2.0**, set once in `Directory.Build.props`. **0.1.0 is published** on nuget.org (GitHub release `v0.1.0`, 28 December 2026); nuget.org lists what else is. What 0.2.0 [changes from 0.1.0](docs/compatibility-and-versioning.md#in-020) is in the [changelog](CHANGELOG.md), and version numbers are the maintainer's. Tagging, publishing, releasing and merging into a release-triggering branch are the maintainer's gate. It is licensed GPL-3.0-only, copyright EccentricBlock. Chaindall is the host application and Security is a separate package. Neither is in this repository. Terms are in [docs/glossary-and-context.md](docs/glossary-and-context.md).

## Scope and what is out of scope

The design source is the "Chaindall | Verification and auditing v3" architecture decision review, a local-only file (see "Local inputs"). This repository implements its **Shared audit contract**, the **memory destination** of "Bound retained memory before tuning the decoder", a JSONL destination and the **EF Core integration**, proved by the **Evidence and performance gates**. The EF Core section is built for SQLite; its writer, reader and migrations are also tested on PostgreSQL 18, with an opt-in durability check of its own there ([R-15](docs/agents/roadmap.md#other-items)).

Deliberately **not** here. Each is later v3 work ("Delivery order and compatibility", and the component table in "What to build"):

| Out of scope | Where it belongs |
| --- | --- |
| EF writer and reader statistics, other queries over the table or a read API for the JSONL files, a `DbContext`, applying migrations, a durability check for other providers or for a standby, Native AOT with a compiled model, retry and context pooling | Deferred or the host's: [roadmap](docs/agents/roadmap.md) R-15 to R-20, [deferred features](docs/deferred-and-compatibility.md) |
| Splitting the EF code into its own package | [Roadmap R-16](docs/agents/roadmap.md#other-items); one package was decided, kept cheap by a test |
| Integrity checkpoints, signing | Later, needs independent retention |
| Security engine and its projection | `EccentricWare.Web3.Security` |
| RPC rewrite, RPC event-sink adapter | The RPC package stays unchanged; the host adapts its sink |
| Live traffic, submission, host integration | Chaindall, shadow mode first |

Do not add any of these without the maintainer's instruction. Do not add a dependency on DataTypes or RPC, and do not add any package beyond the three approved runtime pins and the test and benchmark pins without the maintainer's approval.

## Read order

1. [AGENTS.md](AGENTS.md): the binding rules for every task here. This document distils it and it wins on any conflict. It is the maintainer's file: do not edit it unless the maintainer says so.
2. This file.
3. [docs/agents/architecture-and-invariants.md](docs/agents/architecture-and-invariants.md): the design and the one list of invariants. Refer to invariants by their names.
4. [docs/agents/roadmap.md](docs/agents/roadmap.md): planned work, each item with its trigger, owner and definition of done. Check it before starting work and when preparing a release.
5. [docs/agents/change-checklist.md](docs/agents/change-checklist.md): how to change behaviour safely, which documents to update, and the maintainer's release checklist.
6. [docs/agents/testing-and-measurement.md](docs/agents/testing-and-measurement.md): tests, mutation checks, measurement.
7. [docs/agents/decision-log.md](docs/agents/decision-log.md): the decisions taken and, at its end, the decisions the maintainer still has to make.
8. [docs/README.md](docs/README.md): the user documentation index. The user pages own consumer behaviour. Link to them and do not repeat them.

## Repository map

| Path | Contents |
| --- | --- |
| `src/EccentricWare.Web3.Auditing` | The library, the only packed project. `README.md` there is the package page. `PublicAPI.Shipped.txt` (the API of 0.1.0) and `PublicAPI.Unshipped.txt` (the changes since) are the public API snapshot. |
| `test/EccentricWare.Web3.Auditing.Tests` | MSTest suite. `Events/`, `Writer/` (the memory writer and the JSONL writer), `Ef/` (the EF Core writer, reader and migrations on real SQLite files and on PostgreSQL in a container, and the soak run), `Diagnostics/` (the warnings), `Flows/` (the synthetic no-key host over the memory writer, and `WriterBackedFlowTests` over the EF Core writer on a SQLite file and over the JSONL writer), `Documentation/` (samples and doc checks), `TestSupport/` (helpers, the independent reference encoder, `AuditWriterRegistry` and `OutcomeBattery` for the writer invariant, for file tests `TempDirectory`, `JsonlHarness`, `FaultInjector` and `UnixModes`, and for the EF tests `EfTestKit.cs` (a host context, the factory, the failure-injecting interceptors, `SqliteFile`), `EfSchemaKit.cs` (the migration test hosts, the script generator and the catalogue readers), `PostgresServer.cs` with `PostgresFixtures.cs` and `ReferenceScanner`). Also `PublicSurfaceTests.cs`, `BuildInputTests.cs`, `LoggingContractTests.cs`, and `WorkflowTests` with `CheckPackageScriptTests`. |
| `.github/workflows`, `scripts/` | `ci.yml` (build, test and pack, and the large PostgreSQL tests in a second job, on `ubuntu-24.04`) and `release.yml` (NuGet Trusted Publishing when the maintainer publishes a GitHub release), and `scripts/check-package.sh`, the package assertions both workflows make. `ci.yml` has passed on GitHub (first on 25 December 2026); `release.yml` published 0.1.0 (28 December 2026). See [Releasing](docs/agents/change-checklist.md#releasing-through-releaseyml). |
| `bench/EccentricWare.Web3.Auditing.Benchmarks` | BenchmarkDotNet suite (the memory writer, the JSONL writer and the EF Core writer on a SQLite file), the `retained`, `contended` and `jsonl-rotation` scenarios, and the `read-path` measurements on PostgreSQL. |
| `docs/` | User documentation (tracked). `docs/agents/` is agent documentation. `docs/sql/` holds the SQL scripts, written from the migration helper and checked byte for byte. `docs/performance-data/` holds raw measurement output. `docs/specs/` is local-only and git-ignored. |
| `deps/` | Local, git-ignored checkouts of sibling packages, for reading only. Never referenced by a project. |
| `scratchpad/`, `artifacts/`, `BenchmarkDotNet.Artifacts/` | Git-ignored scratch and output areas. |
| Root files | `EccentricWare.Web3.Auditing.slnx`, `Directory.Build.props`, `Directory.Packages.props`, `global.json`, `.editorconfig`, `.gitattributes`, `AGENTS.md`, `README.md`, this file. |

Library files (`src/EccentricWare.Web3.Auditing`): `Web3AuditEvent.cs` (constructor, kind rules, equality, cached size and fingerprint), `AuditFieldRules.cs` (the allowlist and the backstop), `AuditEncodedSize.cs` (the one-pass size and fingerprint), `AuditCanonicalEncoder.cs` (the internal byte encoder for the canonical record), `AuditCanonicalParser.cs` (its internal strict read-side counterpart), `AuditReceipt.cs` with its two enums, `LogSignal.cs` (the diagnostics' rate limit), `LoggedException.cs` and `JsonlWriterLog.cs` (with `EntityFrameworkCore/EfWriterLog.cs` and `EfReaderLog.cs`), `AuditWriterDurability.cs`, `IAuditWriter.cs`, `MemoryAuditWriter.cs` with options and statistics, `JsonlAuditWriter.cs` with options and statistics, `LogMirrorAuditWriter.cs` with options and `LogMirrorContent.cs`, the five vocabulary enums, and `EntityFrameworkCore/` (`Web3AuditRecord.cs`, `Web3AuditRecordConfiguration.cs`, `Web3AuditModelBuilderExtensions.cs`, `Web3AuditDbContextExtensions.cs`, `Web3AuditMigrationBuilderExtensions.cs`, `EfAuditWriter.cs`, `EfAuditWriterOptions.cs`, and for reads `EfAuditReader.cs`, `EfAuditReaderOptions.cs`, `AuditReadStatus.cs`, `AuditRowPage.cs`, `AuditEventPage.cs`, `AuditReadPlan.cs` (the command texts), `AuditReadCursor.cs` and `AuditCompiledQueries.cs`).

## Commands

Run from the repository root. `global.json` asks for SDK 10.0.100 with `rollForward: latestFeature`; the work was verified on 10.0.116. Restore uses nuget.org through the user-level NuGet configuration plus the SDK's implicit `library-packs` source. There is no repository `nuget.config`, no package source mapping and no feed of ours.

| Task | Command |
| --- | --- |
| Restore | `dotnet restore EccentricWare.Web3.Auditing.slnx` |
| Build (warnings are errors) | `dotnet build EccentricWare.Web3.Auditing.slnx -c Release --no-incremental` |
| Test (the PostgreSQL tests need a Docker daemon; without one they are inconclusive, and fail on GitHub Actions) | `dotnet test EccentricWare.Web3.Auditing.slnx -c Release` |
| The large PostgreSQL tests (needs a Docker daemon) | `AUDITING_PG_HEAVY=1 dotnet test EccentricWare.Web3.Auditing.slnx -c Release --filter "TestCategory=PostgresHeavy"` |
| One exploratory read or PostgreSQL measurement (most need Docker) | `AUDITING_BENCH_DIRECTORY=<directory on a real disk> dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- spike <name> <output directory>`; the names are in `Spikes/SpikeProgram.cs` |
| Before a pull request | The numbered [verification matrix](docs/agents/testing-and-measurement.md#verification-matrix): restore, a Release build with 0 warnings, ten consecutive full runs, an invariant-globalization run, the documentation tests from a path containing `scratchpad`, the package and pack inspections, and when a benchmark rerun is needed |
| One test or a set | `dotnet test EccentricWare.Web3.Auditing.slnx -c Release --filter "FullyQualifiedName~Name"` (a class, a method or a namespace fragment; combine with `\|`) |
| Memory writer append, allocation and first-pass benchmarks | `dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- --filter '*AppendBenchmarks*' '*FirstPassBenchmarks*' --artifacts artifacts/bdn` |
| Sustained eviction scenario | `dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- retained` |
| Contention scenario | `dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- contended 3` |
| JSONL and EF Core writer benchmarks (set `AUDITING_BENCH_DIRECTORY` to a directory on a real disk first) | `dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- --filter '*JsonlWriterBenchmarks*' '*EfWriterBenchmarks*' --artifacts artifacts/bdn` |
| Read path and EF write path against their budgets (needs Docker; the same variable) | `dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- read-path <output directory>`; the phases are on the [testing page](docs/agents/testing-and-measurement.md#measurement) |
| JSONL rotation scenario (the same variable) | `dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- jsonl-rotation 200000` |
| Resolved dependencies | `dotnet list EccentricWare.Web3.Auditing.slnx package --include-transitive` (expect, for the shipping project, the three approved runtime packages and their transitive ones, the private analyser and the implicit `Microsoft.NET.ILLink.Tasks`; the Sqlite provider only under the test project). Add `--vulnerable` to check for advisories. The dated graph is in the [decision log](docs/agents/decision-log.md#resolved-dependency-graph-26-december-2026) |
| Confirm `deps/` is not a build input | `dotnet msbuild <project> -getItem:Compile` for each project; nothing resolves under `deps/` |
| Check a packed package | `bash scripts/check-package.sh <directory with the .nupkg and .snupkg> <version>` (needs `unzip`): the file names, the nuspec id and version, the three runtime dependencies, the licence expression, the contents, and `LICENSE` and `README.md` as the repository's files. The workflows run it. |
| Inspect package contents | `dotnet pack src/EccentricWare.Web3.Auditing -c Release -o <temp directory outside the repository>`, unzip to look (the nuspec dependency group must be exactly the three approved runtime packages), delete it. It produces files numbered for the source version, which are **not** a release artefact and must never be pushed. It also compares the public API with the 0.1.0 package on nuget.org. |
| Native AOT and trim check | By hand, in a scratch tree outside the repository, after any change to the EF code: see [testing and measurement](docs/agents/testing-and-measurement.md#package-and-dependency-inspection). The Roslyn analysers do not see what ILC sees. |

Set `MSBUILDDISABLENODEREUSE=1` for builds beside other work. Check the build error count before trusting a test count. Do not build or test while a benchmark runs.

## Working rules

Distilled from [AGENTS.md](AGENTS.md); read it for the full text.

- Language: British English, no emojis. No AI attribution, signatures or generated-by text in files, commits or pull requests.
- Tests first. A defect starts with a regression test that you run on the unfixed code and see fail for the stated reason. Every code change adds coverage of normal behaviour, boundaries, invalid and adversarial input and failure paths.
- Evidence over assertion: never claim a check you did not run, and state failures, skipped checks and limits.
- Shortcuts are marked `shortcut: <the limit>, <when to upgrade>` and reported.
- Git: only the main thread manages branches, staging, commits and pushes. Use the current branch (if it is the default or a protected branch, create a feature branch first), preserve unrelated work, never rewrite history or force-push.
- Review: obtain an independent read-only review before commit, and resolve material findings or get explicit acceptance. At most three concurrent sub-agents.
- Discovery: use `codebase-memory-mcp` first when it is available, otherwise filesystem search. Verify consequential findings against current source. Use the `stop-slop` skill for reasoning and output where it is available.
- Documentation is updated with each change, with one owner per source (see the map below). Create documentation only to fill a gap.
- No tag, publish or release action, ever, without the human, and no version change without the human. Dependency changes go to the dependency's own repository.
- Clean up temporary resources you create (builds, scratch, benchmark output) and never remove shared or pre-existing ones.

## Definition of done

Build with 0 warnings; tests green (the whole suite, including `DocumentationTests` and `BuildInputTests`); `PublicAPI.Unshipped.txt` in step; documentation and the [decision log](docs/agents/decision-log.md) updated; independent review done and findings resolved or accepted; the version and any release stay a human gate.

## Invariants

The invariants that must never break are listed once, with reasons and what holds each, in [docs/agents/architecture-and-invariants.md](docs/agents/architecture-and-invariants.md). Their names: `only-durable-writers-commit`, `memory-writer-never-claims-committed`, `bounds-before-eviction`, `no-borrowed-memory`, `client-rpc-id-never-the-key`, `runtime-dependencies-are-the-three-approved-packages`, `ef-types-stay-in-their-namespace`, `ef-commits-only-with-verified-durability`, `ef-uncertain-save-resolves-once`, `ef-admission-before-the-database`, `ef-independent-of-the-callers-transaction`, `ef-row-is-the-canonical-record`, `migrations-create-the-models-table`, `stored-record-parsed-only-if-canonical`, `ef-trim-and-aot-position`, `ef-reads-return-only-the-requested-scope`, `ef-read-sql-is-model-names-and-parameters`, `ef-read-pages-own-their-pooled-buffer`, `ef-reads-are-bounded`, `log-mirror-emits-only-its-level`, `diagnostics-carry-no-content-and-change-no-result`, `allowlist-before-retention`, `unknown-codes-never-dropped`, `receipts-bind-to-the-exact-event`, `eviction-counted-and-ends-dedup`, `cancellation-is-a-receipt`, `size-and-fingerprint-are-one-cached-pass`, `jsonl-line-is-the-canonical-record`, `jsonl-one-owner-and-append-only`, `jsonl-ambiguity-is-unknown`, `jsonl-admission-before-work`, `jsonl-retention-is-counted-and-bounded`, `jsonl-dedup-is-bounded`, `deps-is-not-a-build-input` and `no-release-inputs`. Most are held by automated tests. Where a hold is a check or a review, that page says so.

## Changing behaviour safely

The full checklist is [docs/agents/change-checklist.md](docs/agents/change-checklist.md). In short:

- **Public API.** The Roslyn analyser fails the build until the two `PublicAPI` files list every public member, a new one in `PublicAPI.Unshipped.txt`. Copy the line the RS0016 diagnostic prints for a new member, and delete the stale line the RS0017 diagnostic names when a signature changes (`dotnet format analyzers` applies nothing). 0.1.0 is released and `PublicAPI.Shipped.txt` holds its API, so a change or removal of a signature in it adds a `*REMOVED*` line for the old one to `PublicAPI.Unshipped.txt`. Deleting the released line instead passes the build; `dotnet pack` then fails against the 0.1.0 baseline. A changed constant or default value passes both, so only that line and review protect it. A signature that no release holds is just edited or deleted. Never touch `PublicAPI.Shipped.txt`: it is edited only when preparing a release.
- **A constructor change** affects every caller and compiled consumers. Parameter order and defaults are public API. The constructor block in [event-reference](docs/event-reference.md) is compared with the reflected constructor by a test.
- XML documentation is mandatory on every public member (CS1591 is an error).
- **The canonical record is a contract.** A field, key, name, order or encoding change alters sizes, fingerprints, retained totals and any file a JSONL writer produces. Change `AuditEncodedSize`, `AuditCanonicalEncoder`, `ReferenceEncoder`, the model page and the schema version together.
- **A new writer** reports a non-null `WriterId` and the weakest true `Durability` (type-exact members), never returns COMMITTED unless it is `Durable`, and gets one entry in `AuditWriterRegistry` (`test/.../TestSupport/`): the reflection test fails until it has one. A writer that owns files or connections builds them per test in its registry factory and deletes them when the `WriterFixture` is disposed, even when the test fails.
- **The JSONL writer** is a second design: one lock, synchronous I/O under it, no queue, no timer, no `Task.Run`. A change to its file format, names, lock, rotation, retention or counters is a contract change: update [the JSONL page](docs/jsonl-writer.md) (four of its tables and its sizing example are machine-checked), the `jsonl-*` invariants and the change checklist. Its tests inject write failures through an internal seam (`FaultInjector`); keep that seam minimal.
- **The log mirror** has no state between writes beyond a failure counter. A new field of an event must be placed in a content level (or in none) on purpose: `TheCanaryEvent_FillsEveryTextFieldTheEventHas_SoNoneEscapesTheSentinelTests` fails until the sentinel event carries it. Event IDs and names are never reused or renamed (`LoggingContractTests`).
- **The EF Core writer** keeps no state between writes beyond an admission counter and a semaphore, uses a fresh context from the host's factory for every write, and never calls `Task.Run`, `EnsureCreated` or `Migrate`. A change to when COMMITTED is returned, to the one resolution rule, to the order of the checks or to the schema (a column, a length, the key, an index) is a contract change: update [the EF page](docs/ef-writer.md) (its schema, limits, settings and receipt tables are machine-checked), the migration helper, the scripts and the model snapshots of the tests, [the migrations page](docs/migrations.md), the `ef-*` invariants and the change checklist, and re-run the manual Native AOT publish. No EF Core type may appear outside the EF namespace. Tests inject failures with EF Core interceptors, not seams; anything that waits for a SQLite lock runs on another thread.
- Keep the memory writer simple: one lock, no background queue, no `Task.Run`, no LINQ on the append path, no pooling. A change needs a measured bottleneck first.

## Documentation map

| If you change | Update |
| --- | --- |
| Event fields, limits, kind rules, allowlist | [event-reference](docs/event-reference.md) (limits table, constructor block), [privacy](docs/privacy-and-data-handling.md), [errors](docs/errors-and-outcomes.md), [troubleshooting](docs/troubleshooting.md), the package README, `DocSamples.cs` |
| Canonical record, size, fingerprint | [encoded-size-model](docs/encoded-size-model.md) (including the `json-size` blocks), the reference encoder, the pinned test figures |
| The reader (a query, a limit, a status, a cursor, an index it uses) | [reads](docs/reads.md) (limits, settings, status and query tables are machine-checked), `DocSamples.cs`, the plan and allocation tests, the `ef-read*` invariants, and re-run the manual Native AOT publish |
| The table, the migration helper or the scripts | [ef-writer](docs/ef-writer.md) (schema table and indexes), [migrations](docs/migrations.md), `EfMigrationSample.cs`, then rewrite the scripts, snapshots and the tests' compiled model with `AUDITING_UPDATE_GENERATED=1` and review the difference |
| Writer behaviour, options, counters | [memory-writer](docs/memory-writer.md) (limits table, retry rule), [jsonl-writer](docs/jsonl-writer.md) (limits, settings, receipt and statistics tables), [ef-writer](docs/ef-writer.md) (schema, limits, settings and receipt tables), [concepts](docs/concepts.md), [errors](docs/errors-and-outcomes.md), [troubleshooting](docs/troubleshooting.md), the package README |
| The log mirror (a receipt, a content level, a field, an event ID or name) | [logging](docs/logging.md) (the event, settings and receipt tables are machine-checked), `DocSamples.cs`, the sentinel tests and `log-mirror-emits-only-its-level` |
| A warning (a signal, a field, an event ID or name) | [logging](docs/logging.md#warnings-from-the-writers-and-the-reader) (the table is machine-checked), the `Diagnostics/` tests and `diagnostics-carry-no-content-and-change-no-result` |
| Receipt semantics, writer capability members, receipt reasons | [concepts](docs/concepts.md), [durable-evidence](docs/durable-evidence.md), [implementing-a-writer](docs/implementing-a-writer.md), [errors](docs/errors-and-outcomes.md) (the coherence matrix), [compatibility](docs/compatibility-and-versioning.md) |
| Measured cost | [performance](docs/performance.md) and `docs/performance-data/`: rerun the measurements that your change can affect (the memory writer's three, and the JSONL, EF Core and rotation ones) |
| Out-of-scope features | [deferred features](docs/deferred-and-compatibility.md), [compatibility](docs/compatibility-and-versioning.md) |
| A change a user can see, and how to report a vulnerability | [changelog](CHANGELOG.md), [security policy](SECURITY.md) |
| A decision | [decision-log](docs/agents/decision-log.md) |
| Planned work (start, finish or change an item) | [roadmap](docs/agents/roadmap.md) |
| Build, layout, commands | this file, [testing-and-measurement](docs/agents/testing-and-measurement.md) |

`DocumentationTests`, `DocSampleTests` and `WriterSwitchingTests` check exactly what [docs/README.md](docs/README.md) lists. Edit the sample first, then the documents.

## Git and release rules

- **The release is a human gate.** Do not tag, create a release, publish, push a package, start a workflow on GitHub or merge into a release-triggering branch. `release.yml` publishes when the maintainer publishes a GitHub release whose tag equals the `Version` in `Directory.Build.props`; no agent creates that release. `WorkflowTests` reads both workflows as text and fails on an unpinned action, `id-token: write` anywhere but the publish job, any permissions, environment or `id-token` text in the gates job, a publish job without the `production` environment, without exactly the condition `github.event_name == 'release' && needs.gates.outputs.version != ''` (so a manual run cannot reach it), or with any line of its six steps (the pushes' `--source`, `--no-symbols` and `--api-key`, the login and download inputs, the record checks) other than the expected text, or with another action or concurrency group, a gates job or `ci.yml` that no longer runs restore, build, both test runs, the vulnerable-package check, pack and the package check in order (or that has `continue-on-error`, `|| true` or `set +e` anywhere in a workflow), an expression inside a `run:` script, a push before the login or without the exact record-hash checks, the API key anywhere but the two push steps, a record or upload that drops a package, any secret but `NUGET_USER`, or a runner other than `ubuntu-24.04`. It also runs the version step and the release-commit guard of `release.yml` with `bash` (fake `dotnet`, scratch git repository). It does not run the workflows on GitHub, so a review of any workflow change is still needed.
- **The version is 0.2.0 and is set in one place**, `Directory.Build.props`. Do not add another version input (`BuildInputTests` fails). Package validation is on with the baseline 0.1.0, set once in the shipping project (`BuildInputTests` holds both, without a condition, with the parameter-name rule on and nothing that switches validation off or suppresses its findings); do not add a suppression without the maintainer. Do not change the version, tag or publish: that is the maintainer's gate. The package is licensed GPL-3.0-only with the copyright holder EccentricBlock; `LICENSE` is the canonical GPL-3 text and is not edited. The repository URL comes from the Git remote.
- **Packages.** Pins are central, in `Directory.Packages.props`. Runtime (shipping project): `Microsoft.EntityFrameworkCore` 10.0.15, `Microsoft.EntityFrameworkCore.Relational` 10.0.15 and `Microsoft.Extensions.Logging.Abstractions` 10.0.15, minimum versions with no upper bound (the maintainer approved the EF Core pins for the second increment; the logging abstractions come under the third increment's pre-approval of packages, and that choice awaits confirmation; the RPC package pins EF Core 10.0.15 too). Test and benchmark projects only: `Microsoft.EntityFrameworkCore.Design` 10.0.15 (tests only: it writes the model snapshots; approved by the maintainer; `TheEfCoreDesignPackage_IsATestDependencyOnly`), `Microsoft.EntityFrameworkCore.Sqlite` 10.0.15 (the tests and the EF benchmark use it; `TheSqliteProviderIsATestAndBenchmarkDependencyOnly` keeps it out of every other project), `Npgsql.EntityFrameworkCore.PostgreSQL` 10.0.4 and `Testcontainers.PostgreSql` 4.17.0 (PostgreSQL in a throwaway container, for the PostgreSQL tests and exploratory measurements; `ThePostgresProviderAndTestcontainers_AreTestAndBenchmarkDependenciesOnly`), MSTest 4.0.1 and BenchmarkDotNet 0.15.8 (the last two reuse the RPC package's pins). Private to the shipping project: `Microsoft.CodeAnalysis.PublicApiAnalyzers` 5.6.0 (the maintainer approved moving up from the RPC package's 5.0.0). A newer version needs a maintainer decision. Any new package needs approval first, and the shipping project never references a database provider.
- **A fix needed in `deps/`** (RPC or DataTypes) is a separate change in that package's own repository, in its own worktree from its `origin/main`, following its `AGENTS.md`, with its own regression test and review. Never edit `deps/` from here and never mix histories. This repository consumes other packages only through `PackageReference` from the approved NuGet repository, and none is needed today.

## Local inputs

Two kinds of local material are git-ignored and are **not** in a clone.

**`docs/specs/`** holds local files that the maintainer keeps, the design and the task specifications among them:

- `Chaindall-Verification-Architecture-v3.md`, the design ("v3");
- `Chaindall-Auditing-Implementation-Prompt.md`, the task specification for the first increment;
- `Chaindall-Auditing-Writers-Implementation-Prompt.md`, the task specification for the second increment (the JSONL and EF Core writers).

You cannot fetch them. The summary below covers the first increment only: for the later ones, read the decision log and the roadmap, which record their decisions. It is sufficient for the work in this repository. If a decision needs the original text, stop and ask the human a focused question. What you need from them:

- v3 section names: "What to build", "What v2 missed", "The request path", "Bound retained memory before tuning the decoder", "Semantics that must survive optimisation", "Shared audit contract", "EF Core integration", "Evidence and performance gates", "Delivery order and compatibility".
- Trial limits (not measured requirements, per process): 4 KiB per encoded event, 256 events, 1 MiB total encoded payload in the memory destination. Evict oldest under both limits and expose counts. Reject an invalid required event. Encoded bytes do not predict managed heap size or RSS.
- Event identity: schema version, trusted scope, producer, event ID, operation ID, item ordinal, attempt ID, kind, observation time, parent reference. Decision inputs by immutable revision or scoped reference. Finding and gap codes, disposition, independently observed outcome. Never a client RPC ID as the key.
- Write count: one append for a standalone verification or a withheld decision. A planned dispatch is a committed decision with distinct workflow and concrete request references, then a linked outcome. Never merge decision and outcome across a side effect.
- Receipts: bound to writer, scope and event ID. COMMITTED only for the exact immutable event from the authoritative writer. ACCEPTED is volatile or best effort. FAILED is a known failure before commit. UNKNOWN is ambiguous. A content conflict on a reused key is an error. A mirror's receipt, or one for another item or attempt, cannot satisfy a check.
- Omission: optional detail may be omitted only with an explicit omission flag. This package rejects instead (see the decision log).
- Check states: TRIGGERED, CLEAR, UNKNOWN, NOT_APPLICABLE. This package records findings and gaps only (see the decision log).
- Routes: required pre-action evidence initially qualifies only independently committed EF persistence. A denied or incomplete decision stays withheld even if audit fails.
- Data handling: allowlist stable fields. No credentials, secrets, raw signed bytes, signatures, unrestricted bodies, URLs, untrusted error text or arbitrary dictionaries.
- Performance: measure the writer separately from event construction. Keep the simple implementation unless a change measurably improves a bottleneck. No speculative pooling, custom allocator, background pipeline or per-request enrichment.
- `Task` is the baseline, not `ValueTask`, until profiling shows a significant allocation saving. The maintainer has since preferred `ValueTask`, and `IAuditWriter.WriteAsync` returns `ValueTask<AuditReceipt>` ([decision log](docs/agents/decision-log.md#decided-by-the-maintainer-valuetask-on-iauditwriter)).

**`deps/`** holds **separate** checkouts of two sibling repositories, git-ignored and read-only for this work: `EccentricWare.Web3.RPC` (read at revision `ae69f18`, `v0.1.0-4`; <https://github.com/EccentricBlock/EccentricWare.Web3.RPC>) and `EccentricWare.Web3.DataTypes` (read at `0674af4`, `v2.1.0`; <https://github.com/EccentricBlock/EccentricWare.Web3.DataTypes>). Clone them into `deps/` if you need them. They were used only for conventions (layout, central package management, the analyser pin, the event-sink and buffer-ownership guides, house style). This package relies on no public interface from either. If `deps/` is absent, nothing breaks: the package builds and tests without it.

## Known limitations

The authoritative list, with owners, is in [decision-log](docs/agents/decision-log.md). Headlines:

- The JSONL writer (the default) keeps evidence in files but never `fsync`s, never returns COMMITTED, deletes old evidence by age and quota (counted), can hold the same event twice, and owns its directory through an advisory lock. The EF Core writer is the one `Durable` writer, tested against SQLite and PostgreSQL 18, and it verifies durability on SQLite always and on PostgreSQL when asked: on SQLite it returns COMMITTED only for `synchronous` FULL or EXTRA with a journal mode of `delete`, `truncate`, `persist` or `wal` on a file database that holds the audit table as its main database, and with `delete` only for EXTRA (the condition that refuses `memory` and `off` awaits the maintainer's explicit acceptance), and it blocks its calling thread while the database is busy; on PostgreSQL with `StrictDurabilityCheck` (opt-in, off by default) only for `synchronous_commit` other than `off` with `fsync` and `full_page_writes` on, read in the saving transaction (a claim about that server, no replica), and without it only on the host's `AssertDurableCommit`. The JSONL writer was tested on Linux only (Windows behaviour is documented, not tested) and the cross-process lock by hand. Its append, the EF Core writer's write on a SQLite file and the JSONL writer under rotation were measured (five short BenchmarkDotNet runs and six scenario runs, on 24 December 2026), on one shared virtual machine that was never quiet and with noisy results; the two EF journal modes differed in every paired run, by an unstable factor whose cause was not measured ([performance](docs/performance.md#the-jsonl-and-ef-core-writers)). The memory writer is volatile and loses evidence on eviction, by design and with counters.
- The sensitive-input checks are a typo guard, not a security control.
- Throughput does not scale with threads (one lock), and measurements come from one busy virtual machine ([performance](docs/performance.md)).
- CI (`ci.yml`) runs on Linux x64 only and has passed on GitHub ([continuous integration](docs/agents/testing-and-measurement.md#continuous-integration)); `release.yml` has run once, for 0.1.0; Windows, macOS and arm64 are untested (roadmap R-21 and R-35). Package validation compares signatures with 0.1.0, not constant values, default values or behaviour, and there is no automated AOT publish test. The Native AOT and trim position is from manual publishes ([compatibility](docs/compatibility-and-versioning.md#trimming-and-native-aot)): JSONL and memory are clean, the EF types are annotated as unsafe, and an EF consumer fails at run time without a compiled model.
- The read path was measured against its approved budgets on 27 December 2026 ([performance](docs/performance.md#reads-and-the-ef-write-on-postgresql)): allocation and index write cost are within them, an unpooled factory's addition by about 1 KiB at the median. Timings come from a busy virtual machine: some latency lines are met; no CPU budget and not the read-throughput budget could be judged; the writer kept at least half its rate beside 8 readers, which managed under half the budgeted read rate. No test holds the figures. Under Native AOT the writer's resolution read fails for want of EF Core's precompiled queries.
- The package README uses absolute GitHub links to the tag of the project version (a test holds it), so they resolve once that tag exists. Run `dotnet pack` with a clean `NUGET_PACKAGES` folder if a package numbered 0.1.0 was ever built locally, or it is taken for the baseline.

## Pitfalls

- `docs/` is tracked and public. Never put secrets, private hostnames, absolute home paths or private repository names in it or in this file.
- `docs/specs/`, `deps/`, `scratchpad/` and `artifacts/` are git-ignored. Do not link to them from a tracked document (the link check fails) and do not force-add them.
- Long hex-looking test filler is rejected by the allowlist, and a single separator does not break the run. Use `z` or another non-hex letter.
- Identifier limits count UTF-8 bytes. A 64-character string can be 256 bytes. Test with two-, three- and four-byte characters.
- Under invariant globalization mode non-ASCII identifiers are rejected (NFC cannot be checked). Run tests in the normal mode.
- Some editors turn a single-backslash `\uXXXX` in test sources into the literal character. Check the bytes of surrogate and control-character tests.
- Concurrency tests assert bounds under contention. Do not parallelise them with other tests (`DoNotParallelize` is set for the assembly).
- A test that needs a directory uses `TempDirectory` (under the system temporary directory, never the checkout path), in a `using`; an assembly cleanup removes any a timed-out test left. A test that blocks a write holds it open with `FaultInjector.WriteGate` and always releases the gate and awaits its threads in a `finally`. `GetStatistics` and `Dispose` take the writer's lock, so they wait for a held write: read statistics after releasing it. Permission tests skip on Windows and as a privileged user (`UnixModes`).
- EF tests create their database with `SqliteFile` (a temporary directory under the system temporary directory), which clears the connection pool and deletes the directory with its `-wal` and `-shm` files even when the test fails. `Microsoft.Data.Sqlite` runs async calls synchronously: a test that holds a lock on its own thread and then calls the writer on the same thread waits for the whole command timeout, so run the write on another thread. A `for` loop variable captured by a lambda is shared: copy it, or two "different" events become one.
