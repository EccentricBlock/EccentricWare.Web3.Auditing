# Performance

These are measurements of this implementation on one machine. They are not a promise, a requirement or a comparison with anything else. Append cost is measured apart from event construction. The raw output is kept in [performance-data](performance-data/environment.txt) (`environment.txt`, `append-benchmarks-bdn.*`, `first-pass-benchmarks-bdn.*`, `retained-scenario.txt`, `contended-scenario.txt`).

## Environment

| Item | Value |
| --- | --- |
| Hardware | Intel Core Ultra 9 185H as a VMware virtual machine with 16 virtual CPUs (`lscpu`: 4 sockets of 4 cores, 1 thread per core, as the hypervisor presents them; BenchmarkDotNet reports "16 logical and 16 physical cores"), 51,104 MB of memory |
| Operating system | Ubuntu 26.04.1 LTS, Linux 7.0.0-56-generic, x64 |
| .NET | SDK 10.0.116, runtime 10.0.16, RyuJIT x86-64-v3, Release build |
| Garbage collector | Concurrent workstation (default, not tuned) |
| Load | Not idle. One-minute load average was 5.77 when the run started and 4.55 when it ended, on 16 virtual CPUs, from other processes outside this repository. The programs ran one after another with nothing else started by this work. |
| Tools | BenchmarkDotNet 0.15.8 with `MemoryDiagnoser`, plus two scenario programs in the same project |

## What was measured

Events are built once, before timing. Timed operations call `WriteAsync` and wait on the already-completed task. A pool of 1,024 distinct events cycles through a writer that holds 256 (or about 128 by bytes), so each timed append in the eviction cases evicts exactly one older event. The representative event is a decision with all decision inputs, two finding codes, one gap code and two evidence references: 562 canonical encoded bytes.

An event computes its canonical size and fingerprint once, on first use, and caches them. The pool events had their first pass during setup, so the "steady state" rows below do not include it. The first pass is measured separately, in isolation, and added up in "The cold path".

### Append cost and allocation (BenchmarkDotNet, class `AppendBenchmarks`)

One launch, 5 warm-up and 15 measured iterations per benchmark. `Error` is half of the 99.9 per cent confidence interval that BenchmarkDotNet prints.

| Operation | Mean | Error | Std dev | Allocated per operation |
| --- | ---: | ---: | ---: | ---: |
| Append, evict one by count (steady state) | 151.3 ns | 15.2 ns | 14.2 ns | 152 B |
| Append, evict by bytes (steady state) | 135.4 ns | 5.4 ns | 5.0 ns | 152 B |
| Duplicate retry, same instance (`ReferenceEquals` shortcut) | 73.1 ns | 5.8 ns | 5.4 ns | 152 B |
| Duplicate retry, equal but distinct instance (full content comparison) | 83.5 ns | 5.8 ns | 5.1 ns | 152 B |
| Cached size read | 0.27 ns | 0.10 ns | 0.08 ns | 0 B |
| Cached fingerprint read | 0.38 ns | 0.12 ns | 0.11 ns | 0 B |
| Construct one event (baseline for the ratio) | 1,575.6 ns | 91.4 ns | 71.4 ns | 448 B |
| Construct one event and run its first size and fingerprint pass | 2,310.7 ns | 166.5 ns | 147.6 ns | 448 B |
| Construct a new event and append it, evicting one (first pass included) | 2,314.9 ns | 140.2 ns | 124.2 ns | 600 B |

Reading the numbers:

- **The two steady-state append rows are bimodal** (BenchmarkDotNet warns about bimodal results). An earlier run of the same code on the same host read about 108 ns and 107 ns against 151.3 ns and 135.4 ns here; the raw output of that earlier run was not kept, so only this run is backed by data in this repository. On this busy virtual machine repeated runs of identical code differ by tens of per cent, so quote a range of roughly 105 to 150 ns, not a point.
- **The two cached-read rows are at or below the measurement resolution.** About 0.3 ns is one or two processor cycles, less than a call. Read them as "a field read, effectively free", not as precise figures.
- **Allocation is 152 bytes per append:** the `AuditReceipt` (80 B, it carries the event identity and fingerprint) and the completed `Task<AuditReceipt>` (72 B). Eviction, retention and duplicate detection allocate nothing at steady state.
- Duplicate paths are cheaper than a fresh append (no eviction). The full content comparison of an equal distinct instance costs about 10 ns more than the `ReferenceEquals` shortcut, within the noise.
- The construction rows include string interpolation (three identifiers) and fresh code-list arrays, so read them as "what building one representative event costs in a caller", not as the cost of the constructor alone.

### The cold path: the first pass moved to first use of an event (class `FirstPassBenchmarks`)

Before the cached size and fingerprint, the writer measured the size on every append (a size-only pass of about 120 ns, a development measurement whose raw output was not kept). Now an event computes its size and its FNV-1a fingerprint once, on first use, which is usually its first write. So **the cost moved from the writer's append to the first use of an event**, and it grew. To measure it directly and not as the difference of two noisy means, each iteration is preceded by an unmeasured setup that builds 4,096 fresh events and collects garbage, and the measured call touches each event once. 25 iterations, 3 warm-up.

| Operation | Mean | Error | Std dev | Allocated |
| --- | ---: | ---: | ---: | ---: |
| First size and fingerprint pass on a fresh 562-byte event | 574.8 ns | 20.3 ns | 24.9 ns | 0 B |
| First append of a fresh event, evicting one (first pass plus append, construction excluded) | 685.9 ns | 22.9 ns | 27.3 ns | 152 B |

- **The first pass takes about 0.57 µs in this run.** Other runs of the same benchmark and a hand-timed loop gave between about 0.5 and 0.9 µs; the raw output of those runs was not kept, so only the 0.57 µs run above is backed by data in this repository. (A run in which a garbage collection landed inside the measured region read far higher, which is why the setup now settles the heap.) Quote **0.5 to 0.9 µs**. That is **roughly 4 to 8 times the old size-only pass** of about 0.12 µs. These figures assume the tiered JIT has caught up and the data is cache-warm: a run with tiered compilation disabled (`DOTNET_TieredCompilation=0`) read about four times slower for reasons not isolated here, and a fresh process pays more for its first events. The FNV-1a fingerprint is a byte-by-byte dependency chain and accounts for most of it.
- BenchmarkDotNet warns that each iteration is short (2 to 3 ms) because the batch is 4,096 events. That is inherent in measuring a once-only cost, so the figures carry a wider error than the steady-state rows.
- **The cold-append total** for an event that is built and written once is construction (1,576 ns) plus the first pass (about 575 ns) plus the append (about 110 to 150 ns steady state): about 2.3 µs. The direct measurement of construct plus append is 2,314.9 ns, consistent with that sum. The writer's append is cheaper than before, but only for an event whose size is already computed (a retry, an eviction, a receipt, a second write). For an event written once, the added cost is the fingerprint, about 0.45 µs over the old size-only pass, paid at first use.
- No old-versus-new comparison of "append" is made here: it would compare a warm append with a cold one.

### Contention (scenario `contended`)

One shared writer (4 KiB, 256 events, 1 MiB), prebuilt events, 1 second warm-up and 3 seconds measured per cell, one run per cell. "Distinct, evicting" gives each thread its own slice of 1,024 events so every write evicts. "Same instance" has every thread write one retained event. "Equal instances" gives each thread its own equal copy.

| Mode | Threads | Total ops/s | Per-thread ops/s | Allocated B/op |
| --- | ---: | ---: | ---: | ---: |
| Distinct, evicting | 1 | 8,137,118 | 8,137,118 | 152.0 |
| Distinct, evicting | 8 | 4,135,974 | 516,997 | 152.0 |
| Distinct, evicting | 32 | 4,322,780 | 135,087 | 152.0 |
| Same instance, duplicate | 1 | 17,947,955 | 17,947,955 | 152.0 |
| Same instance, duplicate | 8 | 6,338,753 | 792,344 | 152.0 |
| Same instance, duplicate | 32 | 6,664,518 | 208,266 | 152.0 |
| Equal instances, duplicate | 1 | 11,579,537 | 11,579,537 | 152.0 |
| Equal instances, duplicate | 8 | 5,328,511 | 666,064 | 152.0 |
| Equal instances, duplicate | 32 | 5,837,376 | 182,418 | 152.0 |

Total throughput **falls** from one thread to eight and does not recover at 32: the single lock serialises writers and adds hand-off cost. Adding producer threads does not add throughput. That is acceptable for the memory writer's purpose (tests, inspection, best effort). It does not meet a high-concurrency requirement, and a lock-free or sharded design has not been tried because no requirement exists.

### Sustained eviction: retained capacity and heap (scenario `retained`)

One million appends per case with fixed limits, after 2,000,000 warm-up appends and a pause so the tiered JIT settles. One run.

| Case | Mean per append | Allocated per append | Retained after one million writes | Evicted |
| --- | ---: | ---: | --- | ---: |
| Default limits; the 256-event count binds | 140.6 ns | 152.0 B | 256 events, 143,872 encoded bytes | 999,744 |
| Byte-bound (100 events by bytes, count limit 100,000) | 112.3 ns | 152.0 B | 100 events, 56,200 encoded bytes | 999,900 |

The bounds held exactly and the counters balanced. Managed heap growth after forced collections, with each event built fresh so the writer is the only owner:

| Case | Heap growth | Per retained event | Encoded size per event |
| --- | ---: | ---: | ---: |
| Default limits | 127,888 B | 499 B | 562 B |
| Byte-bound | 53,296 B | 532 B | 562 B |

This shows the gap between the two measures, not a rule. These events share their scope, producer and reference literals, which are held once. Events whose strings are all distinct cost more. Do not derive a heap budget from the encoded limit ([encoded-size model](encoded-size-model.md#encoded-size-is-not-managed-memory)). Process working set read about 62 to 63 MiB and says nothing about the writer.

## Limits of these measurements

- **One machine, one virtual machine, a busy host.** Results will move on other hardware and under other load.
- **Two harnesses differ, and so do repeated runs.** For the same operation the scenario program reported 140.6 ns (count-bound) and 112.3 ns (byte-bound) against BenchmarkDotNet's 151.3 ns and 135.4 ns in this run: 7 per cent lower and 17 per cent lower, as a fraction of the BenchmarkDotNet figure. Against the earlier run of the same code (108.2 ns and 106.6 ns) the spread is larger. The scenarios run once per case. Quote a range.
- **One run per scenario cell, no repetition.** The contention figures are single 3-second samples. Latency percentiles, GC pause times, peak and settled resident memory were not measured. The design asks for them at host level, which does not exist yet.
- **A short BenchmarkDotNet job.** One launch, 15 iterations, no outlier tuning.
- **Steady state versus cold.** The append rows exclude the first pass. The first pass is measured in isolation, with a wider error because each iteration is short.
- **One event shape.** The size pass is linear in fields and bytes. Maximum-size events were not benchmarked.
- **No comparison.** No baseline, no other writer and no alternative implementation was measured.

## Repeating the measurements

```text
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- --filter '*' --artifacts artifacts/bdn
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- retained
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- contended 3
```

`--artifacts artifacts/bdn` keeps BenchmarkDotNet's output under the git-ignored `artifacts/` folder. Close other heavy work first and record the machine load. Make no contended performance claim from a virtual machine. See [Testing and measurement](agents/testing-and-measurement.md).
