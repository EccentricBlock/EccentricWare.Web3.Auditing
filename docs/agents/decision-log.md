# Decision log

Decisions that shaped the first increment, who made them and what is still open. Entry point: [agent-start-here.md](../../agent-start-here.md). Add an entry when you make or discover a decision; do not rewrite history, append a superseding entry.

"Maintainer" means the human who owns the repository. "Implementation" means choices the implementing agent made within the task and the rules. The maintainer can overrule them, and the status column says which are still awaiting confirmation.

## Decided by the maintainer

Only binding human decisions are listed here.

| Decision | Effect |
| --- | --- |
| Retention model: the memory writer retains the immutable `Web3AuditEvent` plus its canonical UTF-8 encoded size, computed once at write in a single non-allocating pass. No serialisation, no retained byte array. Duplicate and conflict detection use event content equality keyed by (scope, event ID). | Byte limits use the canonical size. `HashSet` with a key comparer, and `Web3AuditEvent.Equals` is content equality. Encoded size and managed memory are documented as different things. |
| Reason codes and gap codes are validated short ASCII strings (charset and length allowlist, bounded count), not enums. Unknown codes are never dropped silently. | 48 characters, 16 per list. Invalid lists are rejected whole. |
| Test and benchmark packages reuse the RPC package's pins: MSTest 4.0.1, BenchmarkDotNet 0.15.8, PublicApiAnalyzers 5.0.0 (private asset). Nothing else new without approval. | Central `Directory.Packages.props`. The shipping package has no runtime package dependency. |
| No version, `VersionPrefix`, tag-derived version, package validation baseline or release action. | All unset. The first version and any release are human decisions. |
| Git authority: work on a feature branch, with commits, pushes and opening or closing a pull request allowed. No merge and no release. | The main thread alone does git work. Nothing here tags, publishes or merges. |
| Two documentation sets in this increment: end-user documentation under `docs/` and agent documentation (`agent-start-here.md`, `docs/agents/`). | Both sets exist and are linked from the root README and `agent-start-here.md`. |

## Decided during implementation

Status "within brief" means the task brief instructed it and the maintainer has not been asked to ratify it as a standing rule. "Awaiting confirmation" means the maintainer has not seen or approved it.

| Decision | Reason | Status | Revisit when |
| --- | --- | --- | --- |
| Every C# sample in the user documentation is compiled and run as a test (`DocSamples.cs`, `DocumentationTests`). | Samples cannot drift from the code. | Within brief | |
| Layout mirrors the RPC package: `src/`, `test/`, `bench/`, `.slnx`, `Directory.Build.props`, `Directory.Packages.props`, `global.json` (SDK 10.0.100, `latestFeature`), target `net10.0`. | Convention. | Within brief | |
| No CI or release workflow. | A release trigger is a human decision. | Within brief | CI is wanted. It must not trigger on tags or publish. |
| `deps/` is git-ignored and excluded from builds, tests and package contents. | Cross-package references are forbidden. | Within brief | |
| The canonical record is compact JSON with a fixed member order, omitted optional members and unescaped values. | A later JSONL writer can match it. The allowlist guarantees no value needs escaping. | Awaiting confirmation | A JSONL writer is built, or any field changes. |
| Identifiers allow Unicode letters and digits plus `_ - . :`, up to 64 UTF-8 bytes. Codes are ASCII only. | The task requires exact UTF-8 byte boundaries including multibyte values, and codes were decided as ASCII. | Awaiting confirmation | A consumer needs identifiers the allowlist rejects. |
| The backstop rejects 40 or more consecutive hex digits and 15 credential markers. The markers also apply to codes, so `AUTHORIZATION_*` or `BEARER_*` codes are rejected. | Catches addresses, hashes, keys, signatures and obvious credentials without a classifier. | Awaiting confirmation | A consumer needs full hex digests as references, or the marker list rejects needed vocabulary. Scoping markers to identifiers only is a small change. |
| Content hashes are referenced as a truncated digest (under 40 hex digits), base32 or base64url with a prefix, or a scoped revision identifier. A full 64-digit hex digest is rejected. | Follows from the backstop. Documented in the [event reference](../event-reference.md#referencing-content-hashes) and tested. | Awaiting confirmation (with the backstop) | The backstop threshold changes. |
| There is no client RPC ID field. | Makes "never the audit key" structural. | Within brief | A consumer needs to echo it. Use a host-minted request reference. |
| `AuditReceipt` is a sealed class with a public validated constructor and an internal fast path. `AuditReceiptStatus.Unknown` is `0`. The constructor rejects incoherent status and reason pairs. | Durable writers in other packages must issue receipts. A zero status must never look like success. Incoherent pairs (for example `Committed` with `Cancelled`) are always a writer bug. | Awaiting confirmation | A struct receipt is justified by a measured saving. A durable writer needs more reasons. |
| `AuditReceiptReason` is a separate enum. | The four statuses stay as v3 defines them while cancellation, conflict and oversize stay explicit. | Awaiting confirmation | A durable writer needs more reasons. |
| Cancellation, conflict and oversize are `Failed` receipts, not exceptions. A null entry throws. `Failed` means "this append stored nothing", not "no copy exists". | The caller can tell that nothing was stored without catching. | Awaiting confirmation | A consumer prefers `OperationCanceledException`. |
| An identical retry is the same event object or equal content in every field, including `ObservedAt` to the millisecond. A rebuilt event with a new timestamp conflicts. | Content equality is the decided rule. Including `ObservedAt` in that equality is a consequence the maintainer has not yet seen. Documented and tested so callers keep the event across retries. | Awaiting confirmation | A different retry-identity rule is wanted. |
| `MemoryAuditWriterOptions.MinimumEventBytes` (128, the smallest valid event) is the smallest accepted `MaxEventBytes`. | A lower limit could never admit any event, so it is an impossible setting. A test pins the constant to the measured smallest event. | Awaiting confirmation | The event model changes. The constant and test move together. |
| Writer identity is a string (`WriterId`), generated per instance when unset. `IAuditWriter` stays a single method. | The receipt can be bound without changing the v3 interface. | Awaiting confirmation | The interface gains an identity or capability member (see follow-ups). |
| `ObservedAt` is normalised to UTC and truncated to whole milliseconds. | One canonical value, matching the encoded form. | Awaiting confirmation | Sub-millisecond ordering is needed. v3 says not to derive causal order from timestamps. |
| Kind rules (see the event reference): a verification may carry `NotRun`, a decision needs a disposition, an outcome needs a parent and an observed outcome and carries no decision inputs. `ParentEventId` is checked for form only. | Keeps verification, decision and outcome distinct, per v3 write-count guidance. | Awaiting confirmation | A real workflow needs a field the rules forbid, or parent existence must be checked by a writer. |
| `MemoryAuditWriterStatistics` is one immutable snapshot with accepted and evicted totals. | Lets tests and hosts check consistency from one read. | Awaiting confirmation | A host needs a live metrics feed. |
| The writer's queue starts at `min(MaxEvents, 256)` and grows by doubling. | A large limit costs nothing until used. | Awaiting confirmation | Growth shows up in a measurement. |
| Performance was measured with BenchmarkDotNet and a scenario program. | See [performance](../performance.md). | Awaiting confirmation | Contention or tail latency matters. |
| The package licence is declared as `Apache-2.0` and the repository URL is the Git remote. | From the repository's `LICENSE` and `origin`. | Awaiting confirmation | Before a release. |
| `IsAotCompatible` is on for the shipping project. The SDK then adds the implicit build-time package `Microsoft.NET.ILLink.Tasks` (10.0.16 here, restored from the SDK's `library-packs` source). It is not in the nuspec. | Mirrors the RPC package and turns on the trim and AOT analysers. | Awaiting confirmation | The maintainer prefers no implicit package. Drop `IsAotCompatible`. |
| The package README links to `docs/` by relative path. | Checked by `DocumentationTests`, resolves on GitHub. | Awaiting confirmation | Before a release: it does not resolve on nuget.org. |
| There is no repository `nuget.config` and no package source mapping. Restore uses nuget.org through the user-level configuration plus the SDK's implicit `library-packs` source. | The brief said not to add feeds. | Awaiting confirmation (see follow-ups) | A repository config with source mapping is wanted. |

## Open follow-ups

| Item | Owner | Notes |
| --- | --- | --- |
| First release version, tag and publication | Maintainer | Out of scope for the increment. Not approved. |
| CI | Maintainer | None exists. A workflow must not publish or trigger on tags unless the maintainer decides. |
| `PackageValidationBaselineVersion` | Maintainer | Set when preparing the next release after a first publish. |
| `IAuditWriter` exposes no writer identity or durability capability | Maintainer | v3 fixes the interface to one method, so a host cannot ask a writer whether it can return `Committed` or what its ID is. The host must keep its own allow-list and configured writer ID, and reject `MemoryAuditWriter` by type (see [durable evidence](../durable-evidence.md)). Option: a future capability member (a writer ID or a durability level), decided before the API is frozen. Do not change the interface without the maintainer. |
| Confirm the items marked "Awaiting confirmation" above | Maintainer | In particular Unicode identifiers, the 40-hex backstop (full digests rejected) and the credential-marker scope. |
| Repository `nuget.config` and package source mapping | Maintainer | None exists. Decide whether to pin sources to nuget.org with source mapping. This repository must not add feeds. |
| Package README links | Maintainer | Relative links to `docs/` resolve on GitHub and not on nuget.org. Decide whether to use absolute URLs at release. |
| Native AOT publish check | Later | The project enables the analysers. No AOT publish test exists. |
| Durable writers (EF Core, JSONL), `ILogger` adapter, checkpoints | Later increments | See [deferred features](../deferred-and-compatibility.md). A JSONL writer must match the encoded-size model. |
| Security projection and host integration | Other packages and Chaindall | This package has no dependency on them. |
| Contention, latency percentile and GC pause measurements | Later | Needs a host-level test. |
| Optional cheaper size pass | Later | About 120 ns of a roughly 300 ns append. Only with a measured reason, and without weakening the model. |
| `ValueTask` receipts | Later | Only if profiling shows a significant allocation saving, before the API is frozen. |
