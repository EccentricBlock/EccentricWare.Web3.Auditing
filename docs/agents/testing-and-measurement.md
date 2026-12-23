# Testing and measurement

How to run, extend and trust the tests, and how to repeat the measurements. Entry point: [agent-start-here.md](../../agent-start-here.md).

## Run

```text
dotnet restore EccentricWare.Web3.Auditing.slnx
dotnet build EccentricWare.Web3.Auditing.slnx -c Release
dotnet test EccentricWare.Web3.Auditing.slnx -c Release
```

Warnings are errors. Check the build error count before trusting a test count. The suite takes a few seconds. Concurrency tests use real threads and a barrier; the assembly is `DoNotParallelize`.

## Layout

| Folder | What it covers |
| --- | --- |
| `Events/` | Valid verification, decision and outcome events; every identifier and code rule; control characters; sensitive-looking input; exact UTF-8 byte boundaries with one-, two-, three- and four-byte characters; kind rules; time handling; immutability and equality; the encoded-size model against the independent encoder. |
| `Writer/` | Receipts and binding; duplicates, conflicts, oversize; eviction by count and by bytes independently and together; exact boundaries; cancellation; loss counters; sustained eviction; options validation; concurrent producers and readers, identical retries, conflicting content and mixed traffic. |
| `Flows/` | The no-key flow with synthetic assessments: a matching approval, a finite mismatch, a withheld action when durable evidence is required and only memory is available, a mirror's receipt, and repeated client RPC IDs. `SyntheticHost` is a test-local stand-in for the host gate, not a policy engine. |
| `Documentation/` | `DocSamples.cs` (the compiled source of every documentation sample), `DocSampleTests` (run them), `DocumentationTests` (samples match, links resolve, no absolute home paths). |
| `TestSupport/` | `EventSpec` (a record to change one field with `with`), `TestEvents`, `ReferenceEncoder`. |
| `PublicSurfaceTests.cs` | The exact set of public types, base-class-library-only references, the one-method writer interface. |

## Writing a test that can fail

- Build the event through `EventSpec` and change one field. Assert the exception type and `ParamName`.
- For limits, test both sides of the boundary, and test in bytes with multibyte characters, so a character-count mistake fails.
- Do not use runs of 40 or more hex digits (`a`-`f`, `0`-`9`) as filler, because the allowlist rejects them. Use `z`.
- For a writer boundary, derive the limit from `GetCanonicalEncodedSize()`, not from a literal, then test the limit and the limit minus one.
- For concurrency, assert invariants that hold for any interleaving (bounds, `accepted - evicted == retained`, conservation of outcomes), never a fixed order.

## Mutation checks

The first increment spot-checked that the tests catch real breakage. Repeat after a material change: copy the source file aside, apply one edit, run the tests, restore the file. Each of these must fail at least one test:

| Mutation | Caught by |
| --- | --- |
| `>=` to `>` on the count limit | exact count boundary, eviction tests (7 failures) |
| `>` to `>=` on the total byte check | exact byte boundary tests (6) |
| `>` to `>=` on the per-event limit | exact per-event boundary tests (9) |
| Treat every key match as a duplicate | conflict tests (5) |
| Return `Committed` instead of `Accepted` | never-committed, no-key flow tests (8) |
| Ignore a cancelled token | cancellation tests (6) |
| Do not remove an evicted event from the index | deduplication and eviction tests (2) |
| Forget the evicted bytes | counter tests (7) |
| Do not count duplicates | counter tests (4) |
| Change the per-member punctuation or count characters instead of bytes in the size model | size, multibyte and writer boundary tests (4 to 6) |
| Count identifier characters instead of UTF-8 bytes | multibyte boundary tests (5) |
| Remove the hex-run check | sensitive input test (1) |
| Accept any non-control character in an identifier, or non-ASCII letters in a code | allowlist and code tests (3 to 4) |
| Remove the duplicate-code check, the parent requirement or the pre-epoch time check | one test each |
| Replace the writer lock with a throwaway lock | all three concurrency tests (3) |

(The counts are from the first increment. Recount; do not quote them.)

## Measurement

There are two parts, both in `bench/EccentricWare.Web3.Auditing.Benchmarks`.

```text
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- --filter '*' --artifacts artifacts/bdn
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- retained
```

- **BenchmarkDotNet (`AppendBenchmarks`)**: warmed append cost and allocated bytes per operation, with event construction measured separately. Events are prebuilt; a pool larger than the writer's capacity forces one eviction per append. Job: one launch, 5 warm-up and 15 measured iterations.
- **Scenario (`retained`)**: a million appends per case with fixed limits. It reports mean time and allocation per append, retained and evicted counts, and managed heap growth after forced collections with freshly built events, so encoded size and managed memory can be compared. It warms up for two million appends and pauses so tiered JIT settles. Without that, the first case reads about three times slower.

Rules:

- Always pass `--artifacts artifacts/bdn` (or another path outside the repository or under a git-ignored folder). Without it BenchmarkDotNet writes `BenchmarkDotNet.Artifacts/` into the current directory, which is not git-ignored.
- Close other heavy work, record machine load, hardware (`lscpu`), OS (`uname -a`) and runtime, and do not build or test while a benchmark runs.
- Make no contended performance claim from a virtual machine. State the limits, as [performance](../performance.md) does.
- Update [performance](../performance.md) in the same change. Never quote a number you did not run.

## Package and dependency inspection

- `dotnet list EccentricWare.Web3.Auditing.slnx package --include-transitive` shows, for the shipping project, the private `Microsoft.CodeAnalysis.PublicApiAnalyzers` (a build asset that does not flow to consumers) and the implicit auto-referenced `Microsoft.NET.ILLink.Tasks`. The second comes from `IsAotCompatible`, is restored from the SDK's `library-packs` source and is not in the nuspec. No other package should appear.
- Check `project.assets.json` for each project: `packageFolders` is the user NuGet cache and `sources` are nuget.org (through the user-level configuration) plus the SDK's implicit `library-packs` folder. There is no repository `nuget.config`. No `project` entry points under `deps/`.
- `dotnet msbuild <project> -getItem:Compile -getItem:None` for each project: no path under `deps/`, `docs/specs/` or `scratchpad/`.
- `dotnet pack` into a temporary directory outside the repository to inspect contents. The package should hold the library for `net10.0`, its XML documentation, the package README and the nuspec, with an empty dependency group for `net10.0`. Delete the temporary directory afterwards. The inspection package carries the SDK default version. It is not a release artefact.
