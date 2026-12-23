# Compatibility and versioning

Facts first. Items marked **Proposal** await the maintainer and are not decided.

## Facts

- **Release state.** Pre-release. No version, version prefix, tag or package validation baseline is set anywhere in the repository. The first release version is a human decision. A bare `dotnet pack` fails on purpose: it needs an explicit `-p:Version=...` (`-p:PackageVersion=...` alone is refused), or `-p:AllowDefaultPackVersion=true` for inspecting package contents only (the artefact then carries the SDK default version, is not a release artefact and must never be pushed).
- **Target.** `net10.0`.
- **Dependencies.** None at runtime beyond the base class library. The nuspec has an empty dependency group. The build uses two packages that do not flow to consumers: the private `Microsoft.CodeAnalysis.PublicApiAnalyzers` 5.0.0 and the implicit `Microsoft.NET.ILLink.Tasks` that `IsAotCompatible` adds (restored from the SDK's `library-packs` source).
- **Public API tracking.** `PublicAPI.Unshipped.txt` lists every public member and the analyzer enforces it. `PublicAPI.Shipped.txt` holds only the `#nullable enable` header because nothing has shipped.
- **Schema.** `SchemaVersion` is 1. The canonical record and the fingerprint depend on it ([encoded-size model](encoded-size-model.md)).
- **Public constants.** `Max*`, the writer defaults and `MinimumEventBytes` are `public const`. The compiler copies them into consumers, so changing one needs a recompile.
- **Thread safety.** `MemoryAuditWriter` is safe for concurrent use. Events, receipts and statistics are immutable.
- **Trim and AOT.** Manual checks, not automated, on linux-x64 with SDK 10.0.116 and warnings as errors, one run each: a trimmed self-contained publish and a Native AOT publish of a small consumer. Neither produced a trim or AOT warning, and the Native AOT binary ran (it wrote, fingerprinted and bound one event). The project sets `IsAotCompatible`, which enables the analyzers in every build.

## Compatibility with the other packages

The event is the contract. This package has no dependency on Chaindall, Security, RPC, DataTypes or EF Core, and none of them is needed to use it. The adapters live on the other side: the RPC sink adapter belongs in the host, and the projection from a Security result to a `Web3AuditEvent` belongs in the Security package or the host. A change to the event or the canonical record is a change to that shared contract and needs coordinated releases. See [Deferred features](deferred-and-compatibility.md) and the [glossary](glossary-and-context.md).

## Proposals awaiting the maintainer

- **Constructor evolution.** The `Web3AuditEvent` constructor has many optional parameters. Proposal: add new optional parameters only at the end; record each change in `PublicAPI.Unshipped.txt` as `*REMOVED*` for the old signature plus a line for the new one; never reorder or retype a parameter. Adding or removing a parameter is a binary-breaking change for compiled callers, so consider static factories before 1.0.
- **Schema bump.** Proposal: any change to a member name, order, encoding or presence rule bumps `CurrentSchemaVersion`. A bump changes the canonical size and the fingerprint of existing events, so durable writers that store fingerprints need a migration note. The writer limits and the largest-event figure must be re-derived.
- **Public constants.** Proposal: keep them `const` until 1.0, then move to `static readonly` if they are expected to change.
- **Release and validation.** Version, tag, `PackageValidationBaselineVersion`, a CI workflow that does not publish, a `CHANGELOG` and `SECURITY.md` are maintainer decisions ([decision log](agents/decision-log.md)).
