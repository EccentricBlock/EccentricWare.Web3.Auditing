# Testing and measurement

How to run, extend and trust the tests, and how to repeat the measurements. Entry point: [agent-start-here.md](../../agent-start-here.md). The invariants the tests hold are named in [architecture and invariants](architecture-and-invariants.md).

## Run

```text
dotnet restore EccentricWare.Web3.Auditing.slnx
dotnet build EccentricWare.Web3.Auditing.slnx -c Release --no-incremental
dotnet test EccentricWare.Web3.Auditing.slnx -c Release
dotnet test EccentricWare.Web3.Auditing.slnx -c Release --filter "FullyQualifiedName~Web3AuditEventRaceTests"
```

Warnings are errors. Check the build error count before trusting a test count. The suite takes a few seconds. Concurrency tests use real threads, a barrier with a timeout and a `[Timeout]`, and spin their reader threads through `TestSupport/BackgroundReaders.cs`, which always stops and awaits the readers however the body ends (a failing producer cannot leave them burning CPU; `BackgroundReadersTests` proves it); the assembly is `DoNotParallelize`. To check for flakes run the full suite repeatedly (20 consecutive full-suite runs have been made and all passed; repeat them after changing a concurrency path).

A filter takes `FullyQualifiedName~Fragment` (contains), for example a class name, a method name or a namespace such as `Documentation`. Combine with `|`.

## Layout

| Folder | What it covers |
| --- | --- |
| `Events/` | The internal canonical encoder against the independent encoder, the size and the fingerprint (`AuditCanonicalEncoderTests`); valid events of each kind; every identifier and code rule; control characters; the sensitive-input backstop and its false-positive corpus; NFC; exact UTF-8 byte boundaries with one- to four-byte characters; kind rules; time; immutability; reflection-driven equality; the encoded-size model and fingerprint against the independent encoder; the check-then-copy race test. |
| `Writer/` | Receipts, binding and `IsCommittedFor` (`AuditReceiptTests`, including the status and reason matrix); the writer capability members and the invariant `only-durable-writers-commit` (`WriterCapabilityTests`); duplicates, conflicts, oversize; eviction by count and by bytes; exact boundaries; cancellation; counters; options validation; concurrent producers, retries, conflicts and mixed traffic; the randomised differential test against a naive model. |
| `Flows/` | The no-key flow with synthetic assessments. `SyntheticHost` is a test-local stand-in for the host gate, not a policy engine. |
| `Documentation/` | `DocSamples.cs` (the compiled source of every sample), `DocSampleTests` (run them) and `DocumentationTests` (what the page for docs lists). |
| `TestSupport/` | `AuditWriterRegistry` (one entry per writer the package ships, built by a factory; add yours here), `OutcomeBattery` (the reusable run of outcomes the invariant test applies to every non-durable writer), `ViaInterface` (reads default interface members), `EventSpec`, `TestEvents`, `ReferenceEncoder` (independent canonical encoder, literal schema version), `Fnv`, `TestEnv` (skips tests that need ICU normalisation under invariant globalization), `BackgroundReaders` (stops and awaits spinning reader threads), `RandomEvents`, `EventVariants` (the variant table the equality test walks), `MaximalEvents`. |
| `PublicSurfaceTests.cs`, `BuildInputTests.cs` | The exact public type set and references; one version input (0.1.0 in `Directory.Build.props`) and no other release input, the licence expression and copyright holder, the approved package pins, no reference outside the repository, no publishing workflow. |

## Writing a test that can fail

- Build the event through `EventSpec` and change one field. Assert the exception type and `ParamName`.
- For limits, test both sides of the boundary, in bytes with multibyte characters.
- Do not use runs of 40 or more hex digits as filler: the allowlist rejects them, and a single separator does not break the run. Use `z`.
- For a writer boundary, derive the limit from `GetCanonicalEncodedSize()`, then test the limit and the limit minus one. Per-event limits below 128 are rejected.
- For concurrency, assert invariants that hold for any interleaving, never a fixed order. Give every concurrent test a `[Timeout]` and a barrier timeout.
- A new public field of `Web3AuditEvent` fails `EveryPublicContentProperty_HasVariants...` until it has an entry in `EventVariants.Table()`.
- A defect fix starts with a regression test that you run on the unfixed code and see fail for the stated reason.

## Mutation checks

Spot-check that the tests catch real breakage after a material change: copy the source file aside, apply one edit, run the tests, restore the file. Do not quote failure counts; they change. The edits that were checked, each failing at least one test:

- remove the copy-first step of `AuditFieldRules.List`;
- drop the fingerprint comparison from `IsBoundTo`, or `Status == Committed` from `IsCommittedFor`;
- drop one field (a reference, `ObservedAt`) from `Equals`;
- stop a single separator keeping a hex run alive; apply the credential markers to codes; skip the NFC check;
- change a count or byte comparison in the writer (`>=` for `>`), treat every key match as a duplicate, return COMMITTED, ignore a cancelled token, skip removing an evicted event from the index, stop counting evicted bytes or duplicates;
- change the size model's punctuation, or count characters instead of bytes; stop the fingerprint folding in the `withheld` member;
- replace the writer lock with a throwaway lock;
- the canonical encoder: drop the `withheld` member, drop the `parentEventId` and `disposition` members, swap `policyRef` and `factsRef`, omit the list comma, write a number with `while` instead of `do while` (item 0 writes nothing), remove the destination length check, allocate per value, and mistype an enum name in the shared name table;
- the capability members: make the interface defaults non-null or `Volatile`, make `MemoryAuditWriter.Durability` return `Durable`, make the memory writer return COMMITTED, change the type of its `Durability` (the build fails on `RS0017` and then on a test compile error, so no test needs to run);
- the receipt matrix: drop `Saturated` from FAILED, allow `StorageUnavailable` with ACCEPTED, change an enum number (`Saturated`, `BestEffortPersistent`);
- the registry and samples: point the memory entry at another type, accept a non-durable level in `RequireDurableWriter`, drop its identity check, gate `MayDispatch` on `IsBoundTo`, and edit the durability and matrix tables in the docs.

After a mutation rebuild before reading a result: restoring a file leaves a stale mutated binary if the build is skipped (`--no-build` after a restored mutation ran the mutated assembly once during unit A).

One edit survives by design and is explained, not a gap: dropping the attempt (or operation, item or kind) comparison from `IsBoundTo`. The fingerprint already covers every field, so those comparisons only guard against a fingerprint collision, which a test cannot construct cheaply.

## Measurement

Three programs live in `bench/EccentricWare.Web3.Auditing.Benchmarks`:

```text
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- --filter '*' --artifacts artifacts/bdn
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- retained
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- contended 3
```

- **BenchmarkDotNet (`AppendBenchmarks` and `FirstPassBenchmarks`; the second isolates the once-per-event size and fingerprint pass with a per-iteration batch of fresh events)**: warm append cost and allocation (events prebuilt, a pool larger than the capacity forces one eviction per append), duplicate retries (same and equal-but-distinct instance), cached reads, and the cold costs of constructing an event, its first size and fingerprint pass, and a first append.
- **`retained [writes]`**: `writes` is the number of appends per case (default 1,000,000). A million appends per case with fixed limits, retained and evicted counts, and managed heap growth against encoded size. It warms up for two million appends and pauses so the tiered JIT settles; without that the first case reads about three times slower.
- **`contended [seconds]`**: `seconds` is the measured duration of each cell after a fixed 1 second warm-up (default 3; the command above passes 3). One shared writer at 1, 8 and 32 threads in three modes, total and per-thread throughput and allocation per operation.

Rules:

- Always pass `--artifacts artifacts/bdn` (or another path outside the repository or under a git-ignored folder). Without it BenchmarkDotNet writes `BenchmarkDotNet.Artifacts/` into the current directory. That folder is now git-ignored, but keep the habit.
- Close other heavy work, record machine load, hardware (`lscpu`), OS (`uname -a`) and runtime, and do not build or test while a benchmark runs.
- Make no contended performance claim from a virtual machine. State the limits as [performance](../performance.md) does.
- Update [performance](../performance.md) and the raw files under `docs/performance-data/` in the same change. Never quote a number you did not run.

## Package and dependency inspection

- `dotnet list EccentricWare.Web3.Auditing.slnx package --include-transitive` shows, for the shipping project, the private `Microsoft.CodeAnalysis.PublicApiAnalyzers` and the implicit auto-referenced `Microsoft.NET.ILLink.Tasks`. The second comes from `IsAotCompatible`, is restored from the SDK's `library-packs` source and is not in the nuspec. No other package should appear.
- Check `project.assets.json` for each project: `packageFolders` is the user NuGet cache and `sources` are nuget.org (through the user-level configuration) plus the SDK's implicit `library-packs` folder. There is no repository `nuget.config`. No `project` entry points under `deps/`.
- `dotnet msbuild <project> -getItem:Compile -getItem:None` for each project: no path under `deps/`, `docs/specs/` or `scratchpad/`.
- **Pack inspection.** Run `dotnet pack src/EccentricWare.Web3.Auditing -c Release -o <temp directory outside the repository>`, unzip the `.nupkg` and `.snupkg` to look, then delete the directory. The package is named 0.1.0 (the version in `Directory.Build.props`) and is **not** a release artefact: it must never be pushed. Check the nuspec for `<version>0.1.0</version>`, `<license type="expression">GPL-3.0-only</license>` and `<copyright>Copyright (C) 2026 EccentricBlock</copyright>`, that `LICENSE` is identical to the repository file, and that the dependency group is empty. Expect the library for `net10.0`, its XML documentation, the package README, `LICENSE`, the nuspec, and a symbol package with the pdb.
- **Trim and AOT.** A trimmed self-contained publish and a Native AOT publish of a small consumer were run by hand, and the Native AOT publish was repeated on the final source (linux-x64, SDK 10.0.116, warnings as errors, one run each, no trim or AOT warnings, the binary ran). It is not automated. An AOT smoke project and a consumer-smoke project (restoring the packed package) are planned in the [roadmap](roadmap.md) (R-11).
