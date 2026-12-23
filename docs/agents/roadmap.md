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
| R-2 | EF Core durable writer (`EccentricWare.Web3.Auditing.EntityFrameworkCore`) | A route needs required pre-action evidence | Maintainer | Next release after 0.1.0 | Not started |
| R-3 | JSONL file writer matching the canonical record and fingerprint | A host needs file evidence for best-effort or local routes | Maintainer | After R-2 | Not started |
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
| R-14 | Measurement beyond the first increment | A host exists, or a requirement is measured | Maintainer | When triggered | Not started |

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

## Other items

Each has a trigger and a one-line definition of done.

- **R-2 EF Core durable writer.** Trigger: a route needs required pre-action evidence, the only route that initially qualifies. Done when: a companion package builds a writer that can return COMMITTED, is idempotent by (scope, event ID), rejects conflicting content, reads stored content back before COMMITTED on a retry, returns UNKNOWN on an ambiguous commit, and passes the [writer checklist](../implementing-a-writer.md#what-to-test) against SQLite and PostgreSQL. R-1 lands with or before it.
- **R-3 JSONL writer.** Trigger: file evidence is wanted. Done when: it writes one bounded canonical record per line (matching the [canonical record](../encoded-size-model.md) byte for byte, tested against the library), with one serialising owner per file, rotation under a quota and detection of an incomplete tail.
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
- **R-14 Measurement.** Trigger: a host exists, or a requirement is measured. Done when: latency percentiles, GC pauses and host-level figures are recorded in [performance](../performance.md). A lock-free or sharded writer is built only against a measured requirement.
