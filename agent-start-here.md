# Agent start here

Entry document for a coding agent with no prior context on this repository. Read it first, then follow the read order. Facts here were checked against the repository at its first increment. Recount anything you quote, such as test totals.

## What this is

`EccentricWare.Web3.Auditing` is a .NET 10 library: the smallest shared audit contract that Chaindall and the Security library need. It contains:

- `Web3AuditEvent`: one immutable, validated record covering verification, decision and linked outcome events;
- `AuditReceipt` (statuses `COMMITTED`, `ACCEPTED`, `FAILED`, `UNKNOWN`), bound to writer, scope and event ID;
- `IAuditWriter` with `Task<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken)`;
- `MemoryAuditWriter`, one bounded in-memory writer, with options and loss counters;
- the canonical encoded-size model that its byte limits use.

It has no runtime package dependencies. There is **no version yet**: `Version`, `VersionPrefix`, tags and `PackageValidationBaselineVersion` are all unset on purpose. Setting the first version is a human decision.

Chaindall is the host application and Security is a separate package. Neither is in this repository.

## Scope and what is out of scope

The design source is the "Chaindall | Verification and auditing v3" architecture decision review, a local-only file (see "Local inputs" below). This repository implements its **Shared audit contract** and the **memory destination** of "Bound retained memory before tuning the decoder", proved by the **Evidence and performance gates**. It reads the EF Core section for compatibility only.

Deliberately **not** here. Each is later v3 work ("Delivery order and compatibility", the component table in "What to build"):

| Out of scope | Where it belongs |
| --- | --- |
| EF Core mapping, staging and independent writer | `EccentricWare.Web3.Auditing.EntityFrameworkCore`, a separate package (v3, "EF Core integration") |
| JSONL file writer | Later destination in this package ("Memory and JSONL" in the shared audit contract) |
| `ILogger` adapter | Later destination or host |
| Integrity checkpoints, signing | Later, needs independent retention |
| Security engine, projection from Security | `EccentricWare.Web3.Security` |
| RPC rewrite, RPC event-sink adapter | The RPC package stays unchanged; the host adapts its sink |
| Live traffic, submission, host integration | Chaindall, shadow mode first |

Do not add any of these here without the maintainer's instruction, and do not add a dependency on DataTypes, RPC or EF Core.

## Read order

1. [AGENTS.md](AGENTS.md): the binding rules for every task in this repository. This document distils it. It wins on any conflict. (It is the maintainer's file: do not edit it unless the maintainer says so.)
2. This file.
3. [docs/agents/architecture-and-invariants.md](docs/agents/architecture-and-invariants.md): the design, the invariants and why each exists.
4. [docs/agents/change-checklist.md](docs/agents/change-checklist.md): how to change behaviour safely and which documents to update.
5. [docs/agents/testing-and-measurement.md](docs/agents/testing-and-measurement.md): tests, mutation checks, measurement.
6. [docs/agents/decision-log.md](docs/agents/decision-log.md): decisions taken and open follow-ups.
7. [docs/README.md](docs/README.md): the user documentation index. The user pages are authoritative for consumer behaviour. This file and the agent pages link to them and do not repeat them.

## Repository map

| Path | Contents |
| --- | --- |
| `src/EccentricWare.Web3.Auditing` | The library, the only packed project. `README.md` there is the package page and consumer contract. `PublicAPI.Unshipped.txt` is the public API snapshot. |
| `test/EccentricWare.Web3.Auditing.Tests` | MSTest suite. Folders: `Events/` (event validation, immutability, size model), `Writer/` (memory writer, receipts, concurrency), `Flows/` (synthetic no-key flow), `Documentation/` (doc samples, doc checks), `TestSupport/` (helpers, the independent reference encoder). |
| `bench/EccentricWare.Web3.Auditing.Benchmarks` | BenchmarkDotNet suite and the sustained-eviction scenario (`-- retained`). |
| `docs/` | User documentation (tracked). `docs/agents/` is agent documentation. `docs/specs/` is local-only and git-ignored. |
| `deps/` | Local, git-ignored checkouts of sibling packages, for reading only. Never referenced by a project. |
| `scratchpad/` | Git-ignored scratch area. |
| Root files | `EccentricWare.Web3.Auditing.slnx`, `Directory.Build.props`, `Directory.Packages.props`, `global.json`, `.editorconfig`, `AGENTS.md`, `README.md`, this file. |

Library files (`src/EccentricWare.Web3.Auditing`):

| File | Role |
| --- | --- |
| `Web3AuditEvent.cs` | The event: constructor validation, kind rules, equality. |
| `AuditFieldRules.cs` | Internal allowlist for identifiers and codes, including the sensitive-looking checks. |
| `AuditEncodedSize.cs` | Internal canonical encoded-size calculation. |
| `AuditReceipt.cs`, `AuditReceiptStatus.cs`, `AuditReceiptReason.cs` | Receipt and its enums. |
| `IAuditWriter.cs` | The writer contract. |
| `MemoryAuditWriter.cs`, `MemoryAuditWriterOptions.cs`, `MemoryAuditWriterStatistics.cs` | The memory writer. |
| `Web3AuditEventKind.cs`, `AuditDisposition.cs`, `AuditComparison.cs`, `AuditObservedOutcome.cs`, `AuditExpectationLink.cs` | Event vocabulary. |

## Commands

Run from the repository root. SDK: `global.json` asks for 10.0.100 with `rollForward: latestFeature`; the work was verified on 10.0.116. Restore uses nuget.org through the user-level NuGet configuration, plus the SDK's own implicit `library-packs` source. There is no repository `nuget.config`, no package source mapping and no local feed of ours (adding source mapping is a follow-up for the maintainer, see the decision log).

| Task | Command |
| --- | --- |
| Restore | `dotnet restore EccentricWare.Web3.Auditing.slnx` |
| Build (warnings are errors) | `dotnet build EccentricWare.Web3.Auditing.slnx -c Release` |
| Test | `dotnet test EccentricWare.Web3.Auditing.slnx -c Release` |
| Append and allocation benchmarks | `dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- --filter '*' --artifacts artifacts/bdn` |
| Sustained eviction scenario | `dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- retained` |
| Resolved dependencies | `dotnet list EccentricWare.Web3.Auditing.slnx package --include-transitive` (expect the private analyser and the implicit `Microsoft.NET.ILLink.Tasks` for the shipping project) |
| Confirm `deps/` is not a build input | `dotnet msbuild src/EccentricWare.Web3.Auditing/EccentricWare.Web3.Auditing.csproj -getItem:Compile` (and for the other two projects), and check nothing resolves under `deps/` |
| Inspect package contents | `dotnet pack src/EccentricWare.Web3.Auditing -c Release -o <temp dir outside the repository>`, unzip the `.nupkg` to look, then delete the temp directory. This is for inspection only: the package gets a default version, it is not a release artefact and it must never be pushed. |

Set `MSBUILDDISABLENODEREUSE=1` for builds beside other work. Check the build error count before trusting a test count. Do not build or test while a benchmark runs; it disturbs the measurement.

## Invariants that must never break

Each has tests. The reasons are in [architecture-and-invariants](docs/agents/architecture-and-invariants.md).

1. **`MemoryAuditWriter` returns `ACCEPTED` or `FAILED`, never `COMMITTED` and never `UNKNOWN`.** Memory is volatile.
2. **Bounds are enforced before any eviction, and an oversized event never evicts anything.** The count and byte limits hold at every instant, under concurrency.
3. **No borrowed memory is retained.** No `Span`, `Memory`, `ReadOnlySequence` or caller array reaches an event, a receipt or a writer.
4. **A client RPC ID is never the audit key.** The key is scope plus the host-minted event ID. The event has no client RPC ID field.
5. **No runtime package dependencies.** Only the .NET base class library.
6. **Everything validated before retention, with an allowlist.** No payload bags, free text, URLs, secrets, signatures, raw requests or exception text. Rejection messages never echo the value.
7. **Unknown codes are never dropped silently.** Invalid lists are rejected whole.
8. **Receipts bind to writer, scope and event ID.** The memory writer's receipts never satisfy a durable-evidence gate. The public receipt constructor rejects incoherent status and reason pairs. Anyone can create a receipt, so hosts take receipts only from the writer they hold.
9. **Eviction is counted, and it ends local deduplication.** The counters balance: accepted minus evicted equals retained, for events and for bytes.
10. **`deps/` is local only.** No project, props or script references it. It stays out of builds, tests and package contents.
11. **No version and no release actions.** Do not set a version, create a tag, publish, push a package or add a workflow that does.
12. **A dependency change goes to the dependency's own repository.** See "Git and release rules".

## Changing behaviour safely

The full checklist is [docs/agents/change-checklist.md](docs/agents/change-checklist.md). In short:

- Write or update the failing test first. Tests must fail when the behaviour breaks. Prove that with a mutation (see [testing and measurement](docs/agents/testing-and-measurement.md)).
- Public API: the Roslyn analyser fails the build until `PublicAPI.Unshipped.txt` lists every new, changed or removed member (a removal is a `*REMOVED*` line). Do not touch `PublicAPI.Shipped.txt`: it is only edited when preparing a release, which is a human step.
- XML documentation is mandatory on every public member (CS1591 is an error).
- **The encoded-size model is a contract.** Changing a field, a key, a name, the order or an encoding changes event sizes, retained totals and any JSONL file a later writer produces. Update `AuditEncodedSize`, the independent encoder in `test/.../TestSupport/ReferenceEncoder.cs`, [the model page](docs/encoded-size-model.md), the worked examples and the schema version together.
- Changing a limit or an allowlist rule changes what is accepted: update the event reference, the privacy page, the package README and the tests.
- Keep the memory writer simple: one lock, no background queue, no `Task.Run`, no LINQ on the append path, no pooling. A change needs a measured bottleneck first.

## Documentation map

| If you change | Update |
| --- | --- |
| Event fields, limits, kind rules, allowlist | [event-reference](docs/event-reference.md), [privacy](docs/privacy-and-data-handling.md), [errors](docs/errors-and-outcomes.md), the package README, `DocSamples.cs` if a sample changes |
| Encoded-size model | [encoded-size-model](docs/encoded-size-model.md), the worked examples and the numbers they quote, the package README (smallest and largest size), the reference encoder |
| Writer behaviour, options, counters | [memory-writer](docs/memory-writer.md), [concepts](docs/concepts.md), [errors](docs/errors-and-outcomes.md), the package README |
| Receipt semantics | [concepts](docs/concepts.md), [durable-evidence](docs/durable-evidence.md), the package README |
| Measured cost | [performance](docs/performance.md) (rerun both measurements; record environment and limits) |
| Out-of-scope or planned features | [deferred-and-compatibility](docs/deferred-and-compatibility.md), the package README |
| A decision, or a new open question | [decision-log](docs/agents/decision-log.md) |
| Build, layout, commands | this file, [testing-and-measurement](docs/agents/testing-and-measurement.md) |

Every C# block in a tracked document is copied from a region in `test/.../Documentation/DocSamples.cs` (first line `// sample: <name>`). `DocumentationTests` fails when a block drifts, when a relative link does not resolve, or when a document contains an absolute home path. Edit the sample first, then the documents.

## Git and release rules

- Follow [AGENTS.md](AGENTS.md). Only the main thread manages branches, staging, commits and pushes; a sub-agent never does. Work on the current feature branch. Preserve unrelated work. Never rewrite history or force-push.
- **The release is a human gate.** Do not tag, create a release, publish, push a package or merge into a release-triggering branch. There is no CI or release workflow in this repository yet. If one is added, it must not trigger on tags or publish, and a human decides about any release trigger.
- **The version is unset, and so are its inputs.** Never invent a temporary version. A `dotnet pack` for inspection uses the SDK default version, produces an artefact that is not a release, and is deleted afterwards. The package licence expression (`Apache-2.0`) and repository URL in the project file come from the repository's `LICENSE` and Git remote. The maintainer should confirm them before a release.
- **Test and benchmark packages** reuse the sibling RPC package's pins, centrally in `Directory.Packages.props`: MSTest 4.0.1, BenchmarkDotNet 0.15.8 and (private asset, shipping project only) `Microsoft.CodeAnalysis.PublicApiAnalyzers` 5.0.0. Keep the analyser at 5.0.0: 5.3 and later need a newer compiler than SDK 10.0.1xx. Any new package needs the maintainer's approval first.
- **A fix needed in `deps/`** (RPC or DataTypes) is a separate change in that package's own repository, in its own worktree from its `origin/main`, following its `AGENTS.md`, with its own regression test and review. Never edit `deps/` from here and never mix histories. This repository consumes other packages only through `PackageReference` from the approved NuGet repository (nuget.org), and none is needed today.

## Local inputs

Two kinds of local material are git-ignored and are **not** in a clone.

**`docs/specs/`** holds two files supplied by the maintainer, one copy of each:

- `Chaindall-Verification-Architecture-v3.md`, the design ("v3");
- `Chaindall-Auditing-Implementation-Prompt.md`, the task specification for the first increment.

If you need them, ask the maintainer. This file is written to be sufficient without them. What you need from them:

- v3 section names: "What to build", "What v2 missed", "The request path", "Bound retained memory before tuning the decoder", "Semantics that must survive optimisation", "Shared audit contract", "EF Core integration", "Evidence and performance gates", "Delivery order and compatibility".
- Trial limits (not measured requirements, per process): 4 KiB per encoded event, 256 events, 1 MiB total encoded payload in the memory destination. Evict oldest under both limits and expose counts. Reject an invalid required event. Encoded bytes do not predict managed heap size or RSS.
- Event identity: schema version, trusted scope, producer, event ID, operation ID, item ordinal, attempt ID, kind, observation time, parent reference. Decision inputs by immutable revision or scoped reference. Finding and gap codes, disposition, independently observed outcome. Never a client RPC ID as the key.
- Write count: one append for a standalone verification or a withheld decision. A planned dispatch is a committed decision, then a linked outcome. Never merge decision and outcome across a side effect.
- Receipts: bound to writer, scope and event ID. `COMMITTED` only for the exact immutable event from the authoritative writer. `ACCEPTED` is volatile or best effort. `FAILED` is known failure before commit. `UNKNOWN` is ambiguous. A content conflict on a reused key is an error. A mirror's receipt, or one for another item or attempt, cannot satisfy a check.
- Routes: required pre-action evidence initially qualifies only independently committed EF persistence. A denied or incomplete decision stays withheld even if audit fails.
- Data handling: allowlist stable fields. No credentials, secrets, raw signed bytes, signatures, unrestricted bodies, URLs, untrusted error text or arbitrary dictionaries.
- Performance: measure the writer separately from event construction. Keep the simple implementation unless a change measurably improves a bottleneck. No speculative pooling, custom allocator, background pipeline or per-request enrichment.
- Task baseline: `Task`, not `ValueTask`, until profiling shows a significant allocation saving.

**`deps/`** holds read-only checkouts of the sibling repositories, both under the same GitHub organisation (`EccentricBlock`): `EccentricWare.Web3.RPC` (read at `ae69f18`, `v0.1.0-4`) and `EccentricWare.Web3.DataTypes` (read at `0674af4`, `v2.1.0`). Clone them beside this repository if you need them. They were used only for conventions: layout, central package management, the public API analyser, the event-sink and buffer-ownership guides, house style. This package relies on **no** public interface from either.

## Known limitations and open follow-ups

The authoritative list, with owners, is in [decision-log](docs/agents/decision-log.md). Headlines:

- The memory writer is volatile and loses evidence on eviction, by design and with counters. Durable writers are not built.
- Identifier checks reject some harmless values and cannot spot every secret (see [privacy](docs/privacy-and-data-handling.md)).
- Performance was measured on one busy virtual machine, single-threaded. No contention, latency percentile or GC pause figures exist ([performance](docs/performance.md)).
- No CI, no package validation baseline and no native AOT publish test exist yet.
- The package README links to `docs/` by relative path, which resolves on GitHub and not on nuget.org. Decide before a release.

## Pitfalls

- `docs/` is tracked and public. Never put secrets, private hostnames, absolute home paths or private repository names in it or in this file.
- `docs/specs/`, `deps/` and `scratchpad/` are git-ignored. Do not link to them from a tracked document (the link check would fail) and do not force-add them.
- Hex-looking test filler is rejected by the allowlist. A run of 40 or more `a` to `f` digits is treated as a key, so use `z` or another non-hex letter when you build long test strings.
- Identifier limits count UTF-8 bytes. A string of 64 characters can be 256 bytes. Test with two-, three- and four-byte characters.
- Some editors turn a single-backslash `\uXXXX` in test sources into the literal character. Check the bytes of surrogate and control-character tests.
- Concurrency tests assert bounds under contention. They must not be parallelised with other tests (`DoNotParallelize` is set for the assembly).
