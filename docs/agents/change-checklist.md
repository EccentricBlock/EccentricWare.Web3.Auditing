# Change checklist

Use this for any change to behaviour or public API. Entry point: [agent-start-here.md](../../agent-start-here.md). The binding rules are in [AGENTS.md](../../AGENTS.md).

## Before you edit

- [ ] Read the affected code, its callers, its tests, the documentation page that describes it and the invariants in [architecture-and-invariants](architecture-and-invariants.md).
- [ ] Check repository state: branch, protection, unrelated staged or unstaged work. Preserve it. Only the main thread stages, commits or pushes.
- [ ] State the observable acceptance criteria. Decide whether the change touches a contract: the receipt semantics, a limit, the allowlist, the encoded-size model, the schema version, or the public API.
- [ ] If the change adds a package, stop and ask the maintainer. If it needs a change in `deps/` (RPC or DataTypes), prepare a separate change in that repository. Do not edit `deps/` here.

## Test first

- [ ] Add or update an automated test that fails for the reason you are fixing or adding. For a fix, confirm the test fails on the old code before you change it.
- [ ] Cover normal behaviour, both sides of every boundary, invalid and adversarial input and failure paths. For limits, test in UTF-8 bytes with multibyte characters.
- [ ] For writer changes, assert invariants under contention (bounds, `accepted - evicted == retained`).
- [ ] After the change, mutate the new logic once and confirm a test fails ([testing and measurement](testing-and-measurement.md)).

## Implement

- [ ] Keep the simplest readable solution. No background queue, no `Task.Run`, no LINQ on the append path, no pooling, no custom allocator unless a measurement justifies it.
- [ ] XML-document every public member.
- [ ] Update `PublicAPI.Unshipped.txt` for every new, changed or removed public member (`*REMOVED*` for a removal). Do not edit `PublicAPI.Shipped.txt`.
- [ ] Keep `PublicSurfaceTests` honest: a new public type is a deliberate decision. Update its list and the package README's type list.
- [ ] Do not add a version or any release input.

## If you change the encoded-size model

- [ ] Change `AuditEncodedSize` and the independent `ReferenceEncoder` together. Recompute the pinned figures in `EncodedSizeTests` (smallest event 128 bytes, the documented decision example, the multibyte examples and the largest valid decision, 3,332 bytes).
- [ ] Check the largest valid event still fits `MemoryAuditWriterOptions.DefaultMaxEventBytes` (4,096). If it no longer does, that is a design decision for the maintainer: a valid event could then be rejected by default limits.
- [ ] Raise `Web3AuditEvent.CurrentSchemaVersion` if records an earlier version produced would change.
- [ ] Update [the model page](../encoded-size-model.md), the package README and [performance](../performance.md) if sizes quoted there change. Rerun the measurements if the cost of the size pass changed.
- [ ] Say in the change description that retained totals and any matching JSONL file change.

## If you change a limit, allowlist rule, kind rule or field

- [ ] Update [event-reference](../event-reference.md), [privacy](../privacy-and-data-handling.md), [errors](../errors-and-outcomes.md), the package README limits table and any sample in `DocSamples.cs`.
- [ ] A new field must be an owned, bounded, allowlisted value. No free text, no dictionary, no URL, no borrowed memory. Add it to the canonical record in the same change.
- [ ] Re-check that validation still rejects secrets and control characters at the new surface.

## If you change receipt or writer semantics

- [ ] Re-prove the invariants: never `COMMITTED`, bounds before eviction, binding, counters balance, eviction ends deduplication.
- [ ] Update [concepts](../concepts.md), [memory-writer](../memory-writer.md), [durable-evidence](../durable-evidence.md) and the package README.
- [ ] The no-key flow tests are the reference for how a host uses the contract. Keep them passing and truthful.

## Verify

- [ ] `dotnet build EccentricWare.Web3.Auditing.slnx -c Release` has no warnings.
- [ ] `dotnet test EccentricWare.Web3.Auditing.slnx -c Release` passes. `DocumentationTests` confirms samples, links and absolute paths.
- [ ] `dotnet list EccentricWare.Web3.Auditing.slnx package --include-transitive`: no new runtime dependency.
- [ ] Nothing under `deps/`, `docs/specs/` or `scratchpad/` is a build input or is staged.
- [ ] If the cost of an append may have changed, rerun both measurements and update [performance](../performance.md).

## Review and finish

- [ ] Get an independent read-only review before any commit: give the reviewer the original requirements, the real artefacts and the checks, not your conclusions.
- [ ] Resolve material findings or record explicit acceptance. Revalidate and re-review substantive corrections.
- [ ] Update documentation and the [decision log](decision-log.md) for any decision or new open question, in the same change.
- [ ] Commit related documentation with the change. The main thread commits and pushes, on the current feature branch, never to a release-triggering branch, and never tags.
- [ ] Report honestly: what changed, what ran and the results, what was skipped, what is unresolved.
