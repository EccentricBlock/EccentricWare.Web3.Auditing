# Compatibility and versioning

Facts first, then the policy, then planned changes.

## Facts

- **Release state.** The version is **0.1.0**, set in one place (`Directory.Build.props`). The package is versioned but **unpublished**: tagging (a release tag would be `v0.1.0`), publishing, releasing and merging into a release-triggering branch are the maintainer's gate. No version prefix or suffix is set, package validation is off and no baseline is set (nothing is published; the baseline is a release-checklist step). To inspect the package contents run `dotnet pack src/EccentricWare.Web3.Auditing -c Release -o <directory outside the repository>`. It produces 0.1.0 files that must never be pushed.
- **Licence.** GPL-3.0-only, with the holder EccentricBlock. The package declares it as an SPDX expression and packs the `LICENSE` file at the package root.
- **Target.** `net10.0`.
- **Dependencies.** None at runtime beyond the base class library. The nuspec has an empty dependency group. The build uses two packages that do not flow to consumers: the private `Microsoft.CodeAnalysis.PublicApiAnalyzers` 5.6.0 and the implicit `Microsoft.NET.ILLink.Tasks` that `IsAotCompatible` adds (restored from the SDK's `library-packs` source).
- **Public API tracking.** `PublicAPI.Unshipped.txt` lists every public member and the analyzer enforces it. `PublicAPI.Shipped.txt` holds only the `#nullable enable` header because nothing has shipped.
- **Schema.** `SchemaVersion` is 1. The canonical record and the fingerprint depend on it ([encoded-size model](encoded-size-model.md)).
- **Public constants.** `Max*`, the writer defaults and `MinimumEventBytes` are `public const`. The compiler copies them into consumers, so changing one needs a recompile.
- **Thread safety.** `MemoryAuditWriter` is safe for concurrent use. Events, receipts and statistics are immutable.
- **Writer capability members.** `IAuditWriter` has one required method, `WriteAsync`, and two default interface members, `string? WriterId` and `AuditWriterDurability Durability` (see [Planned and recent changes](#planned-and-recent-changes) for the compatibility caveats). `MemoryAuditWriter` implements both with matching types and reports `Volatile`.
- **Receipt reasons.** `AuditReceiptReason` has eight values; `Saturated` (6) and `StorageUnavailable` (7) are new and are allowed only with FAILED (the matrix is in [errors and outcomes](errors-and-outcomes.md#which-reasons-each-status-allows)). The memory writer never returns them. The numbers are part of the contract.
- **Internals.** The canonical encoder is internal. The shipping assembly exposes its internals to the test project only (`InternalsVisibleTo`).
- **Trim and AOT.** Manual checks, not automated, on linux-x64 with SDK 10.0.116 and warnings as errors, one run each: a trimmed self-contained publish and a Native AOT publish of a small consumer. Neither produced a trim or AOT warning, and the Native AOT binary ran (it wrote, fingerprinted and bound one event). The project sets `IsAotCompatible`, which enables the analyzers in every build.

## Compatibility with the other packages

The event is the contract. This package has no dependency on Chaindall, Security, RPC, DataTypes or EF Core, and none of them is needed to use it. The adapters live on the other side: the RPC sink adapter belongs in the host, and the projection from a Security result to a `Web3AuditEvent` belongs in the Security package or the host. A change to the event or the canonical record is a change to that shared contract and needs coordinated releases. See [Deferred features](deferred-and-compatibility.md) and the [glossary](glossary-and-context.md).

## Policy

The maintainer adopted these rules. They apply to every change to the public API, the schema and the constants.

- **Constructor evolution.** The `Web3AuditEvent` constructor has many optional parameters. Add new optional parameters only at the end. Record each change in `PublicAPI.Unshipped.txt` as a `*REMOVED*` line for the old signature plus a line for the new one (once a signature has shipped; while nothing has shipped, the line is simply edited). Never reorder or retype a parameter. Adding or removing a parameter is a binary-breaking change for compiled callers, so consider static factories before 1.0.
- **Schema bump.** Any change to a member name, order, encoding or presence rule bumps `CurrentSchemaVersion`. A bump changes the canonical size and the fingerprint of existing events, so it needs a migration note for durable writers that store fingerprints, and the writer limits and the largest-event figure must be re-derived.
- **Public constants.** Keep them `const` until 1.0, then move them to `static readonly` if they are expected to change.
- **Release.** Tagging, publishing, the validation baseline, the CHANGELOG, `SECURITY.md` and a CI workflow are the maintainer's, tracked in the [roadmap](agents/roadmap.md) and the release checklist in the [change checklist](agents/change-checklist.md#release-checklist-the-maintainers-gate-agents-never-tag-publish-or-release).

## Planned and recent changes

**Writer capability members (roadmap [R-1](agents/roadmap.md#r-1-iauditwriter-capability-members-writer-identity-and-durability-level), implemented, unreleased).** `IAuditWriter` gained `WriterId` and `Durability` as **default interface members**, and `AuditReceiptReason` gained `Saturated` and `StorageUnavailable`. All of it is additive public API, so it needs a minor version increment under this policy (the maintainer chooses the number). What stays compatible and what to watch:

- An existing implementer that has only `WriteAsync` keeps compiling and, without being recompiled, keeps running when the interface assembly is replaced by one with the new members. Through an `IAuditWriter` reference it reports `null` and `Unspecified`. This was verified by a scratch experiment on SDK 10.0.116 ([decision log](agents/decision-log.md#scratch-experiment-for-the-iauditwriter-decision)) and is pinned by a test of an old-style implementer.
- The members are reachable only through an `IAuditWriter` reference, not through an implementing class type that does not declare them.
- An implementer with a same-named member of a **different type** does not implement the new member: the default silently stays in force. A pre-existing same-named member is not picked up until the implementer is recompiled against the new interface, and then only when its name and type match exactly. An explicit implementation must name the interface. A writer that should be durable must be recompiled and tested to report `Durable` through an interface reference ([implementing a writer](implementing-a-writer.md#describing-the-writer)).
- Native AOT and mocking frameworks were not tested. A mock of `IAuditWriter` reports the defaults unless it sets the members up.
- Adding enum values is additive, but a `switch` over `AuditReceiptReason` or `AuditWriterDurability` with no default arm will not cover the new values. Write a default arm.
- An older writer that returns COMMITTED reports `Unspecified`, so a host that rejects every level other than `Durable` ([durable evidence](durable-evidence.md#choosing-and-checking-the-authoritative-writer)) rejects it until it is updated to report `Durable`. That is intended.
