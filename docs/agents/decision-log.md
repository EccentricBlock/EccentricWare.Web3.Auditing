# Decision log

Decisions that shaped the package, who made them and why. Planned work is in the [roadmap](roadmap.md). Entry point: [agent-start-here.md](../../agent-start-here.md). Add an entry when you make or discover a decision. Do not rewrite history: append a superseding entry.

"Maintainer" means the human who owns the repository. "Implementation" means choices the implementing agent made within the task and the rules. The maintainer can overrule them. There are no open decisions at this time (see "Open decisions for the human" below).

## Decided by the maintainer

Only binding human decisions are listed here, one row each.

Provenance: the rows from the analyser upgrade down to the `IAuditWriter` row record the maintainer's own answers in the working session of 23 December 2026: the open decisions were answered by number (the version, the licence, the retained rules, the policy and the analyser upgrade), and the copyright holder and the `IAuditWriter` plan were agreed in follow-up messages.

| Decision | Effect |
| --- | --- |
| Retention model: the memory writer retains the immutable `Web3AuditEvent` plus its canonical UTF-8 encoded size, computed once in a single non-allocating pass. No serialisation, no retained byte array. Duplicate and conflict detection use event content equality keyed by (scope, event ID). | Byte limits use the canonical size. `HashSet` with a key comparer. `Web3AuditEvent.Equals` is content equality. Encoded size and managed memory are documented as different things. |
| Reason codes and gap codes are validated short ASCII strings (charset and length allowlist, bounded count), not enums. Unknown codes are never dropped silently. | 48 characters, 16 per list. Invalid lists are rejected whole. |
| Test and benchmark packages reuse the RPC package's pins: MSTest 4.0.1 and BenchmarkDotNet 0.15.8. Nothing else new without approval. | Central `Directory.Packages.props`. The shipping package has no runtime package dependency. |
| `Microsoft.CodeAnalysis.PublicApiAnalyzers` moves to 5.6.0 (private asset), a later decision that replaced the earlier reuse of the RPC package's 5.0.0. | The pin in `Directory.Packages.props`. 5.6.0 restored from nuget.org, built with 0 warnings and kept enforcing RS0016 and RS0017. A newer version needs a maintainer decision. |
| The version is 0.1.0 (the maintainer said "v0.1"; 0.1.0 is the SemVer form, and a release tag would be `v0.1.0`, following the RPC package's `v*` convention). It is set in one place, `Directory.Build.props`. | The package is versioned but unpublished. Tagging, publishing, releasing and merging into a release-triggering branch stay the maintainer's gate. `EnablePackageValidation` is off and no `PackageValidationBaselineVersion` is set: the baseline is a release-checklist step. `PublicAPI.Unshipped.txt` stays as it is. |
| The package is licensed GPL-3.0-only (the narrow grant: the holder can widen it later, and a "later versions" grant cannot be withdrawn). | `<PackageLicenseExpression>GPL-3.0-only</PackageLicenseExpression>`. The `LICENSE` file (the canonical GPL-3 text, byte-identical to the sibling packages') is still packed at the package root. A package cannot declare both an expression and a licence file. |
| The copyright holder is EccentricBlock. | `<Copyright>Copyright (C) 2026 EccentricBlock</Copyright>` in the project file, and the same statement in both README licence sections. The `LICENSE` file is not edited. No per-file headers (optional later, see the roadmap). |
| Identifiers keep the current rule: letters (L*) and decimal digits (Nd) in Normalization Form C, no combining marks. | No code change. Scripts that need combining marks cannot be written. |
| Fail closed under invariant globalization: non-ASCII identifiers are rejected when the runtime cannot normalise. | No code change. |
| Keep the 40-hex backstop and keep the credential markers off codes. | No code change. It stays a typo guard, not a security control. |
| Keep FNV-1a for the fingerprint. | No code change. The first-pass cost is measured in [performance](../performance.md). |
| Keep content equality, including `ObservedAt`, for retry identity. | No code change. A rebuild with a new timestamp is a conflict. |
| No `DetailOmitted` flag now. Add one only when a host shows it needs to keep an event whose detail does not fit; it would be an additive schema change. | The event rejects instead of omitting. |
| Decision completeness is left to the host and the Security projection. | No code change. The type validates form and kind shape only. |
| A repository `nuget.config` with nuget.org only and source mapping is added when packages beyond the approved pins are expected, not now. | See roadmap R-7. Verified on a scratch copy with an empty package cache: a source mapping that does not name `Microsoft.NET.ILLink.Tasks` (the implicit package `IsAotCompatible` adds) fails restore with NU1100, because the SDK's `library-packs` source is "not considered" once mapping is on. With that package mapped to nuget.org, or a `*` pattern, restore succeeds. Test a cold restore after adding the file. |
| Adopt the constructor-evolution, schema-bump and `const` policy in [compatibility and versioning](../compatibility-and-versioning.md#policy). | Policy. CHANGELOG, `SECURITY.md` and CI stay maintainer-owned follow-ups. |
| Pin the package README's absolute `blob/main` links to the release tag at release, as part of the release change. | A step in the release checklist, not done now. |
| Keep `IAuditWriter` as one method in 0.1.0. Add a writer identity and a durability level later as default interface members, when the first durable (EF Core) writer is built. | Planned as [roadmap R-1](roadmap.md#r-1-iauditwriter-capability-members-writer-identity-and-durability-level). Default interface members are non-breaking for existing implementers (scratch experiment below). The durable-evidence guidance (an allow-list, a configured writer ID and a type check rejecting `MemoryAuditWriter`) is the interim approach until the members exist. |
| Git authority: work on a feature branch, with commits, pushes and a pull request allowed. No merge and no release. | The main thread alone does git work. Nothing here tags, publishes or merges. |
| Two documentation sets: end-user documentation under `docs/` and agent documentation (`agent-start-here.md`, `docs/agents/`). | The user set under `docs/`, the agent set in `docs/agents/` and `agent-start-here.md`. |

### Scratch experiment for the `IAuditWriter` decision

On SDK 10.0.116 (net10.0), in a scratch directory that was deleted afterwards: two classes compiled against a one-method interface (one implicit, one explicit implementation) kept running unchanged when the interface assembly was replaced, without recompiling, by one with two default members. Code compiled against the new interface got the defaults (`null`, `Unspecified`) through an interface reference on those old implementers, and a new implementer overrode them. Caveats: default members are reachable only through an interface-typed reference; an implementer with a same-named member of a different type silently falls back to the default (observed with a `Durability` of another enum type); explicit implementation must name the interface. A member that already exists on the implementer is non-virtual, so even a same-named, same-typed one is not picked up until the implementer is recompiled against the new interface. Native AOT and mocking frameworks were not tested. Details are in the roadmap entry.

## Decided during implementation (first increment)

"Within brief" means the task brief instructed it. "Implementation choice" means the implementing agent chose it within the task; the maintainer reviewed the work and can overrule it, but did not ratify each item separately.

| Decision | Reason | Status |
| --- | --- | --- |
| Every code sample in the documentation compiles and runs: samples are copied from `DocSamples.cs` and checked by `DocumentationTests`. | A checked sample cannot rot silently. | Implementation choice |
| Layout mirrors the RPC package (`src/`, `test/`, `bench/`, `.slnx`, props, `global.json` with SDK 10.0.100 and `latestFeature`); target `net10.0`. | Convention. | Within brief |
| No CI or release workflow. | A release trigger is a human decision. | Within brief |
| `deps/` is git-ignored and excluded from builds, tests and package contents. | Cross-package references are forbidden. | Within brief |
| The canonical record is compact JSON with a fixed member order, omitted optional members and unescaped values. | A later JSONL writer can match it. The allowlist guarantees no value needs escaping. | Implementation choice |
| There is no client RPC ID field. | Makes "never the audit key" structural. | Within brief |
| `AuditReceiptReason` is a separate enum, and `AuditReceiptStatus.Unknown` is `0`. | The four statuses stay as the design defines them while cancellation, conflict and oversize stay explicit. A zero status must never look like success. | Implementation choice |
| Cancellation, conflict and oversize are FAILED receipts, not exceptions. A null entry throws. FAILED means "this append stored nothing", not "no copy exists". | The caller can tell that nothing was stored without catching. | Implementation choice |
| `MemoryAuditWriterOptions.MinimumEventBytes` (128, the smallest valid event) is the smallest accepted `MaxEventBytes`. A test pins it to the measured smallest event. | A lower limit could never admit any event. | Implementation choice |
| Writer identity is a string (`WriterId`), generated per instance when unset. `IAuditWriter` stays a single method. | The receipt can be bound without changing the interface. The later capability members are decided above. | Implementation choice |
| `ObservedAt` is normalised to UTC and truncated to whole milliseconds. | One canonical value, matching the encoded form. | Implementation choice |
| Kind rules: a verification may carry `NotRun`, a decision needs a disposition, an outcome needs a parent and an observed outcome and carries no decision inputs. `ParentEventId` is checked for form only. | Keeps verification, decision and outcome distinct. | Implementation choice |
| `MemoryAuditWriterStatistics` is one immutable snapshot. | Lets tests and hosts check consistency from one read. | Implementation choice |
| The writer's queue starts at `min(MaxEvents, 256)` and grows by doubling. | A large limit costs nothing until used. | Implementation choice |
| Content hashes are referenced as a truncated digest, base32 or base64url with a prefix, or a scoped revision identifier; a full 64-digit hex digest is rejected. | Follows from the long-hex backstop. | Implementation choice |
| The repository URL is the Git remote. | From `origin`. | Implementation choice |
| `IsAotCompatible` is on for the shipping project; the SDK then adds the implicit build-time `Microsoft.NET.ILLink.Tasks` (not in the nuspec). | Mirrors the RPC package and turns on the trim and AOT analysers. | Implementation choice |
| There is no repository `nuget.config` and no package source mapping yet. Restore uses nuget.org through the user-level configuration plus the SDK's `library-packs` source. | The brief said not to add feeds. Adding them later is decided above (roadmap R-7). | Implementation choice |

## Decided during implementation (improvement pass after independent critique)

All implementation choices unless a decision above covers them.

| Finding | Decision |
| --- | --- |
| C1 | **The constructor copies the caller's code lists first and validates and exposes only the private copy.** A check-then-copy over the caller's span let another thread put an unvalidated string into an event (reproduced: a flipping thread got a bad string into about a fifth to two fifths of events). A regression test failed on the old code for that reason and passes now. It is a defect fix, not a decision. |
| C2 | The receipt is event-derived and content-bound. The only public constructor is `AuditReceipt(status, reason, writerId, entry)`; the old string-taking constructor was removed before any release. A receipt copies scope, event ID, kind, operation, item ordinal, attempt and `ContentFingerprint`. `IsBoundTo` compares all of them and ignores the status; `IsCommittedFor` adds `Status == Committed` and is what a gate uses. Limits stay documented: a receipt can be forged in-process, two writers sharing a `WriterId` bind each other's receipts, and the fingerprint is not tamper evidence. |
| C3 | The event caches its canonical size and a `ContentFingerprint` (FNV-1a 64 over the canonical bytes, computed in the same single pass). **The cost moved from the writer's append to the first use of an event, and it grew.** Measured in isolation (see [performance](../performance.md)): the first pass for a fresh 562-byte event is about 0.5 to 0.9 µs, roughly 4 to 8 times the old size-only pass of about 0.12 µs. A cold append (build, first pass, write) is about 2.3 µs; an append of an event whose size is already computed is about 105 to 150 ns. No old-versus-new comparison of append is claimed without the full cold path. The maintainer decided to keep FNV-1a. |
| C4 | Identifiers keep Unicode letters (L*) and decimal digits (Nd) plus `_ - . :` but must be in Normalization Form C. Combining marks (Mn, Mc) stay rejected, so scripts that need them (Devanagari, Thai) cannot be written; lookalikes across scripts are not detected. Under invariant globalization mode `string.IsNormalized` reports everything as normalised, so the library fails closed there and rejects every non-ASCII identifier. The maintainer kept both rules. |
| C5 | Credential markers apply to identifiers and references only, not to codes. The long-hex run is unchanged at 40 digits but a single separator (`- : . _`) between hex digits no longer breaks it. Documented as a typo guard and backstop, not a security control. A git SHA-1 and a 40-digit decimal run are rejected. |
| C6 | The cumulative counters are `AppendedEvents` and `AppendedEncodedBytes` (newly retained since creation; a `DuplicateRetry` is not counted). `DuplicateRetries` is unchanged. |
| C7 | Tests: reflection-driven equality, a randomised differential test of the writer against a naive model (20,000 sequences), `[Timeout]` and barrier timeouts on concurrent tests, a build-input scan test, the documentation checks. |
| C8 | Benchmarks add `contended` (1, 8 and 32 threads) and cold/warm cases. Raw results are kept in `docs/performance-data/`. |
| C9 | The package gets symbol packages, source-link properties and a CI-conditional deterministic build. A `.gitattributes` enforces LF. `BenchmarkDotNet.Artifacts/` is git-ignored. The package README uses absolute `https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/main/...` links, which the release checklist pins to the release tag. A temporary pack guard (a bare `dotnet pack` failed without a version) existed while no version was set and was removed when 0.1.0 was set. |
| D2 omission | The verification design says optional detail may be omitted only with an explicit omission flag. The event never omits: it rejects. The largest valid event is below the default limit, so required identity and reasons always fit; a smaller configured limit rejects as `EventTooLarge`. Consequence: 17 codes or a duplicate code throws and the event is lost, so hosts cap and de-duplicate first. The maintainer decided not to add a `DetailOmitted` flag now. |
| D2 check states | The event has finding and gap codes only. Recommended convention for the Security projection: a check ID in `FindingCodes` is TRIGGERED, in `GapCodes` is UNKNOWN, CLEAR and NOT_APPLICABLE only as explicit codes (`TX-01:CLEAR`, `TX-01:NA`), and an empty list is not CLEAR. The projection owns the mapping. |
| D2 looseness | The type validates form and kind shape, not decision completeness. Accepted by design and documented: a bare `Allow` with no references, an `Allow` with a `Mismatch`, a `Deny` with `ActionWithheld` false, `None` versus `NotRun` encoding differently, and `OperationId` and `RequestReference` not checked for distinctness. A `Verification` may carry a `PolicyReference`. The maintainer decided to leave completeness to the host and the Security projection. |
| D2 retry identity | Content equality stands. Including `ObservedAt` makes the common "rebuild after a timeout" pattern a Conflict. The maintainer decided to keep this rule. |
| D2 other | No built-in `System.Text.Json` encoder reproduces the canonical size for non-ASCII values, so a JSONL writer must write the form by hand. `==` is reference equality and `Equals` is content equality; no operators are added. `GetRetainedEvents` is a copy and there is no lookup by key. `public const` members are compiled into consumers. |
| D3 | New user pages: glossary and context, implementing a writer, troubleshooting, compatibility and versioning. Single sources for the limits (two tested tables), the retry rule, receipt trust and hash references. |
| D4 | Agent entry document gains working rules and a definition of done. `docs/agents/architecture-and-invariants.md` holds the one invariant list, by name. |

## Licence note

The package is licensed GPL-3.0-only with the copyright holder EccentricBlock (see the decisions above). `LICENSE` is the canonical GPL-3 text, byte-identical to `deps/EccentricWare.Web3.RPC/LICENSE` and `deps/EccentricWare.Web3.DataTypes/LICENSE`, so the three packages carry the same licence text. The RPC project file declares the licence by file and notes that its LICENSE does not say "only" or "or later"; this package chose "only" and declares it as an SPDX expression (a package cannot declare both). The first commit of this repository carried an Apache-2.0 `LICENSE`, and the package briefly declared that expression, until the GPL-3 decision replaced both.

## Open decisions for the human

There are no open decisions at this time. Planned work, including the `IAuditWriter` capability members that are decided but not yet built, is in the [roadmap](roadmap.md).

## Open follow-ups (what is left to build)

The list lives once, in the [roadmap](roadmap.md).
