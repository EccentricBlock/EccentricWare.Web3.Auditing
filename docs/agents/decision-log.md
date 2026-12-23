# Decision log

Decisions that shaped the increment, who made them and what is still open. Entry point: [agent-start-here.md](../../agent-start-here.md). Add an entry when you make or discover a decision. Do not rewrite history: append a superseding entry.

"Maintainer" means the human who owns the repository. "Implementation" means choices the implementing agent made within the task and the rules. The maintainer can overrule them. The status column says which are still awaiting confirmation.

## Decided by the maintainer

Only binding human decisions are listed here.

| Decision | Effect |
| --- | --- |
| Retention model: the memory writer retains the immutable `Web3AuditEvent` plus its canonical UTF-8 encoded size, computed once in a single non-allocating pass. No serialisation, no retained byte array. Duplicate and conflict detection use event content equality keyed by (scope, event ID). | Byte limits use the canonical size. `HashSet` with a key comparer. `Web3AuditEvent.Equals` is content equality. Encoded size and managed memory are documented as different things. |
| Reason codes and gap codes are validated short ASCII strings (charset and length allowlist, bounded count), not enums. Unknown codes are never dropped silently. | 48 characters, 16 per list. Invalid lists are rejected whole. |
| Test and benchmark packages reuse the RPC package's pins: MSTest 4.0.1, BenchmarkDotNet 0.15.8, PublicApiAnalyzers 5.0.0 (private asset). Nothing else new without approval. | Central `Directory.Packages.props`. The shipping package has no runtime package dependency. A newer analyser version needs a maintainer decision: it is **not** held back because it fails (version 5.3.0 was reported to restore, build and enforce RS0016 on SDK 10.0.116). |
| No version, `VersionPrefix`, tag-derived version, package validation baseline or release action. | All unset. The first version and any release are human decisions. |
| Git authority: work on a feature branch, with commits, pushes and a pull request allowed. No merge and no release. | The main thread alone does git work. Nothing here tags, publishes or merges. |
| The package is licensed under the GNU General Public License, version 3. | `LICENSE` is the canonical GPL-3 text, byte-identical to the sibling packages'. The package declares it by file (`PackageLicenseFile`), with no SPDX expression, as the RPC package does. |
| Two documentation sets in this increment: end-user documentation under `docs/` and agent documentation (`agent-start-here.md`, `docs/agents/`). | The user set under `docs/`, the agent set in `docs/agents/` and `agent-start-here.md`. |

## Decided during implementation (first increment)

"Within brief" means the task brief instructed it and the maintainer has not been asked to ratify it as a standing rule. "Awaiting confirmation" means the maintainer has not seen or approved it.

| Decision | Reason | Status |
| --- | --- | --- |
| Every code sample in the documentation compiles and runs: samples are copied from `DocSamples.cs` and checked by `DocumentationTests`. | A checked sample cannot rot silently. | Awaiting confirmation |
| Layout mirrors the RPC package (`src/`, `test/`, `bench/`, `.slnx`, props, `global.json` with SDK 10.0.100 and `latestFeature`); target `net10.0`. | Convention. | Within brief |
| No CI or release workflow. | A release trigger is a human decision. | Within brief |
| `deps/` is git-ignored and excluded from builds, tests and package contents. | Cross-package references are forbidden. | Within brief |
| The canonical record is compact JSON with a fixed member order, omitted optional members and unescaped values. | A later JSONL writer can match it. The allowlist guarantees no value needs escaping. | Awaiting confirmation |
| There is no client RPC ID field. | Makes "never the audit key" structural. | Within brief |
| `AuditReceiptReason` is a separate enum, and `AuditReceiptStatus.Unknown` is `0`. | The four statuses stay as the design defines them while cancellation, conflict and oversize stay explicit. A zero status must never look like success. | Awaiting confirmation |
| Cancellation, conflict and oversize are FAILED receipts, not exceptions. A null entry throws. FAILED means "this append stored nothing", not "no copy exists". | The caller can tell that nothing was stored without catching. | Awaiting confirmation |
| `MemoryAuditWriterOptions.MinimumEventBytes` (128, the smallest valid event) is the smallest accepted `MaxEventBytes`. A test pins it to the measured smallest event. | A lower limit could never admit any event. | Awaiting confirmation |
| Writer identity is a string (`WriterId`), generated per instance when unset. `IAuditWriter` stays a single method. | The receipt can be bound without changing the interface. | Awaiting confirmation |
| `ObservedAt` is normalised to UTC and truncated to whole milliseconds. | One canonical value, matching the encoded form. | Awaiting confirmation |
| Kind rules: a verification may carry `NotRun`, a decision needs a disposition, an outcome needs a parent and an observed outcome and carries no decision inputs. `ParentEventId` is checked for form only. | Keeps verification, decision and outcome distinct. | Awaiting confirmation |
| `MemoryAuditWriterStatistics` is one immutable snapshot. | Lets tests and hosts check consistency from one read. | Awaiting confirmation |
| The writer's queue starts at `min(MaxEvents, 256)` and grows by doubling. | A large limit costs nothing until used. | Awaiting confirmation |
| Content hashes are referenced as a truncated digest, base32 or base64url with a prefix, or a scoped revision identifier; a full 64-digit hex digest is rejected. | Follows from the long-hex backstop. | Awaiting confirmation |
| The repository URL is the Git remote, and the licence is declared by file, not by an SPDX expression. | From `origin`. The `LICENSE` file does not say "only" or "or later", so no expression is invented (the RPC package does the same). See the licence note below. | Awaiting confirmation (SPDX expression) |
| `IsAotCompatible` is on for the shipping project; the SDK then adds the implicit build-time `Microsoft.NET.ILLink.Tasks` (not in the nuspec). | Mirrors the RPC package and turns on the trim and AOT analysers. | Awaiting confirmation |
| There is no repository `nuget.config` and no package source mapping. Restore uses nuget.org through the user-level configuration plus the SDK's `library-packs` source. | The brief said not to add feeds. | Awaiting confirmation |

## Decided during implementation (improvement pass after independent critique)

All awaiting confirmation unless noted.

| Finding | Decision |
| --- | --- |
| C1 | **The constructor copies the caller's code lists first and validates and exposes only the private copy.** A check-then-copy over the caller's span let another thread put an unvalidated string into an event (reproduced: a flipping thread got a bad string into about a fifth to two fifths of events). A regression test failed on the old code for that reason and passes now. Not a decision to ratify: it is a defect fix. |
| C2 | The receipt is event-derived and content-bound. The only public constructor is `AuditReceipt(status, reason, writerId, entry)`; the old string-taking constructor was removed before any release. A receipt copies scope, event ID, kind, operation, item ordinal, attempt and `ContentFingerprint`. `IsBoundTo` compares all of them and ignores the status; `IsCommittedFor` adds `Status == Committed` and is what a gate uses. Limits stay documented: a receipt can be forged in-process, two writers sharing a `WriterId` bind each other's receipts, and the fingerprint is not tamper evidence. |
| C3 | The event caches its canonical size and a `ContentFingerprint` (FNV-1a 64 over the canonical bytes, computed in the same single pass). **The cost moved from the writer's append to the first use of an event, and it grew.** Measured in isolation (see [performance](../performance.md)): the first pass for a fresh 562-byte event is about 0.5 to 0.9 µs, roughly 4 to 8 times the old size-only pass of about 0.12 µs. A cold append (build, first pass, write) is about 2.3 µs; an append of an event whose size is already computed is about 105 to 150 ns. No old-versus-new comparison of append is claimed without the full cold path. **Open for the human:** keep FNV-1a or choose a faster hash (open decision 6). |
| C4 | Identifiers keep Unicode letters (L*) and decimal digits (Nd) plus `_ - . :` but must be in Normalization Form C. Combining marks (Mn, Mc) stay rejected, so scripts that need them (Devanagari, Thai) cannot be written; lookalikes across scripts are not detected. **Open for the human:** (1) ASCII-only identifiers; (2) admit Mn/Mc after a base letter. New finding: under invariant globalization mode `string.IsNormalized` reports everything as normalised, so the library fails closed there and rejects every non-ASCII identifier. **Open for the human:** whether to fail closed (current) or accept non-ASCII without NFC in that mode. |
| C5 | Credential markers apply to identifiers and references only, not to codes. The long-hex run is unchanged at 40 digits but a single separator (`- : . _`) between hex digits no longer breaks it. Documented as a typo guard and backstop, not a security control. A git SHA-1 and a 40-digit decimal run are rejected. |
| C6 | The cumulative counters are `AppendedEvents` and `AppendedEncodedBytes` (newly retained since creation; a `DuplicateRetry` is not counted). `DuplicateRetries` is unchanged. |
| C7 | Tests: reflection-driven equality, a randomised differential test of the writer against a naive model (20,000 sequences), `[Timeout]` and barrier timeouts on concurrent tests, a build-input scan test, the documentation checks. |
| C8 | Benchmarks add `contended` (1, 8 and 32 threads) and cold/warm cases. Raw results are kept in `docs/performance-data/`. |
| C9 | The package gets symbol packages, source-link properties and a CI-conditional deterministic build. `dotnet pack` fails unless a version is supplied or `-p:AllowDefaultPackVersion=true` is passed (inspection only). A `.gitattributes` enforces LF. `BenchmarkDotNet.Artifacts/` is git-ignored. The package README uses absolute `https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/main/...` links: **they must be pinned to a tag at release.** The analyser pin is documented as the reused RPC pin, not as a compiler limit. |
| D2 omission | v3 says optional detail may be omitted only with an explicit omission flag. The event never omits: it rejects. The largest valid event is below the default limit, so required identity and reasons always fit; a smaller configured limit rejects as `EventTooLarge`. Consequence: 17 codes or a duplicate code throws and the event is lost, so hosts cap and de-duplicate first. **Open for the human:** a future `DetailOmitted` flag (an additive schema change). |
| D2 check states | The event has finding and gap codes only. Recommended convention for the Security projection: a check ID in `FindingCodes` is TRIGGERED, in `GapCodes` is UNKNOWN, CLEAR and NOT_APPLICABLE only as explicit codes (`TX-01:CLEAR`, `TX-01:NA`), and an empty list is not CLEAR. The projection owns the mapping. |
| D2 looseness | The type validates form and kind shape, not decision completeness. Accepted by design and documented: a bare `Allow` with no references, an `Allow` with a `Mismatch`, a `Deny` with `ActionWithheld` false, `None` versus `NotRun` encoding differently, and `OperationId` and `RequestReference` not checked for distinctness. A `Verification` may carry a `PolicyReference`. **Open for the human:** whether any of these should be validated here. |
| D2 retry identity | The human-approved content-equality rule stands. Including `ObservedAt` makes the common "rebuild after a timeout" pattern a Conflict. **Alternative for the human to weigh:** exclude `ObservedAt` from event identity for retry detection. |
| D2 other | No built-in `System.Text.Json` encoder reproduces the canonical size for non-ASCII values, so a JSONL writer must write the form by hand. `==` is reference equality and `Equals` is content equality; no operators are added. `GetRetainedEvents` is a copy and there is no lookup by key. `public const` members are compiled into consumers. |
| D3 | New user pages: glossary and context, implementing a writer, troubleshooting, compatibility and versioning. Single sources for the limits (two tested tables), the retry rule, receipt trust and hash references. |
| D4 | Agent entry document gains working rules and a definition of done. `docs/agents/architecture-and-invariants.md` holds the one invariant list, by name. |

## Licence note

The package is licensed under the GNU General Public License, version 3, by the maintainer's decision. `LICENSE` is the canonical GPL-3 text, byte-identical to `deps/EccentricWare.Web3.RPC/LICENSE` and `deps/EccentricWare.Web3.DataTypes/LICENSE`, so the three packages now carry the same licence. Neither those files nor this one says "only" or "or later". The RPC project file declares the licence by file with no SPDX expression for that reason, and this package does the same. Choosing an expression and the copyright holder is open decision 2. The first commit of this repository carried an Apache-2.0 `LICENSE`, and the package briefly declared that expression, until this decision replaced both.

## Open decisions for the human

Each has a recommendation and its trade-off. Nothing here is decided, except where an item says otherwise.

1. **Release version, tag and publication.** Recommendation: choose the first version when the maintainer is ready to publish, then set it in one place. Trade-off: until then no package validation baseline exists and consumers cannot depend on a published version.
2. **Copyright holder and SPDX expression.** The licence is decided (GPL-3). The `LICENSE` file does not say "only" or "or later", and no `Copyright` is set. Recommendation: choose `GPL-3.0-or-later` or `GPL-3.0-only` together with the holder, then declare the expression in the project file before the first publish. Trade-off: "only" keeps the grant narrow and can be widened later, while "or later" widens it for good.
3. **ASCII-only identifiers, or admit combining marks (Mn, Mc) after a base letter.** Recommendation: keep ASCII plus NFC letters as now while consumers are host-minted. Trade-off: ASCII-only removes homograph and normalisation risk entirely but excludes non-Latin names; admitting marks lets Devanagari and Thai be written but widens the lookalike surface.
4. **Fail closed or accept non-NFC under invariant globalization.** Recommendation: keep failing closed. Trade-off: a container image that sets invariant globalization cannot use non-ASCII identifiers at all; accepting would let non-NFC forms through unnoticed.
5. **Keep the 40-hex backstop (full digests rejected) and markers off codes.** Recommendation: keep. Trade-off: raw 64-hex digests need a truncated or encoded form; the backstop stays a typo guard, not a control.
6. **Fingerprint hash: FNV-1a or a faster one.** Recommendation: keep FNV-1a unless the first-pass cost (see [performance](../performance.md)) matters in a measured host. Trade-off: a faster hash saves part of about 0.5 to 0.9 µs per fresh event but changes an interoperability constant for every other writer.
7. **Exclude `ObservedAt` from retry identity.** Recommendation: keep content equality as approved. Trade-off: excluding it makes a rebuild-after-timeout idempotent but lets two events that differ in time be treated as one.
8. **A `DetailOmitted` flag for oversized optional detail.** Recommendation: add only when a host shows it needs to keep an event whose detail does not fit. Trade-off: an additive schema change and a new way to lose detail silently.
9. **Validate decision completeness here, or leave it to the host and Security.** Recommendation: leave it to them, where the route rules live. Trade-off: this type then cannot stop a bare `Allow` with no references.
10. **A capability member on `IAuditWriter`** (writer ID or durability level). Recommendation: decide before the API is frozen; today the host keeps an allow-list and a configured writer ID and rejects `MemoryAuditWriter` by type ([durable evidence](../durable-evidence.md)). Trade-off: a member lets a host ask the writer but changes a one-method interface.
11. **Source mapping, lock files and a repository `nuget.config`.** None exist. Recommendation: add a `nuget.config` with nuget.org only and source mapping once packages beyond the approved pins are expected. Trade-off: protection against an unexpected feed against one more file to maintain.
12. **Constructor evolution, schema bump policy, `const` versus `static readonly` limits** ([compatibility and versioning](../compatibility-and-versioning.md)). Recommendation: adopt the proposals there before 1.0. Trade-off: stability for consumers against flexibility to change the event.
13. **A newer PublicApiAnalyzers version.** Recommendation: move when the RPC package does. Trade-off: newer rules against a pin the maintainer approved reusing.
14. **Pin the package README links to a tag at release.** Recommendation: do it as part of the release change. Trade-off: links stay valid for that release; `main` links drift.

## Open follow-ups (what is left to build)

- **Writers and adapters:** durable EF Core writer (companion package), JSONL writer matching the canonical record and fingerprint, `ILogger` adapter, integrity checkpoints.
- **Other packages:** Security projection and the RPC sink adapter in the host.
- **Build and packaging:** an AOT smoke project and a consumer-smoke project (restoring the packed package), both without new package pins unless approved; CI without release or tag triggers; `SECURITY.md` and `CHANGELOG`; `PackageValidationBaselineVersion` after a first publish.
- **Measurement:** latency percentiles, GC pauses and host-level tests; a lock-free or sharded writer only against a requirement.
