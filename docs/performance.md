# Performance

These are measurements of this implementation on one machine. They are not a promise, a requirement or a comparison with anything else. Append cost is measured apart from event construction. The raw output is kept in [performance-data](performance-data/environment.txt): `environment.txt`, `append-benchmarks-bdn.*`, `first-pass-benchmarks-bdn.*`, `retained-scenario.txt` and `contended-scenario.txt` for the memory writer (23 December 2026), and `writers-environment.txt`, `writers-bdn-run1.txt` to `writers-bdn-run4.txt` (with matching `jsonl-writer-bdn-run*.csv` and `ef-writer-bdn-run*.csv`) and `jsonl-rotation-scenario-run1.txt` and `jsonl-rotation-scenario-run2.txt` for the JSONL and EF Core writers (24 December 2026).

The sections up to [the JSONL and EF Core writers](#the-jsonl-and-ef-core-writers) measure the **memory writer**, on 23 December 2026. That section covers the other two writers, on 24 December 2026, under its own environment.

## Environment (memory writer, 23 December 2026)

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

## The JSONL and EF Core writers

Measured on 24 December 2026, after the writers were built. Everything below states what the raw files show for this machine on those days. Nothing is compared with the memory writer's figures above (different day, different load, different work per call), and nothing is extrapolated to another disk, another database or Windows.

### Environment and method

| Item | Value |
| --- | --- |
| Hardware and software | The same virtual machine as above: Intel Core Ultra 9 185H as a VMware guest with 16 virtual CPUs, 51,104 MB of memory, Ubuntu 26.04.1 LTS, Linux 7.0.0-56-generic, SDK 10.0.116, runtime 10.0.16, RyuJIT x86-64-v3, Release build, concurrent workstation garbage collector. BenchmarkDotNet 0.15.8 with `MemoryDiagnoser`. |
| Storage under the file benchmarks | A directory on an ext4 file system on an LVM volume of the virtual machine (`writers-environment.txt`). The system temporary directory is a RAM file system here, where `fsync` costs nothing, so it was **not** used. The benchmarks read the directory from `AUDITING_BENCH_DIRECTORY`. Whether the virtual disk's write cache honours `fsync` was not checked. |
| SQLite | `Microsoft.EntityFrameworkCore.Sqlite` 10.0.15 with its bundled native library (SQLitePCLRaw 2.1.13). The SQLite library version was not recorded. A file database, connection pooling on (the default), `PRAGMA synchronous=FULL` set on every connection, and either SQLite's default rollback journal or `PRAGMA journal_mode=WAL`. |
| Load | **Not quiet.** The machine is shared. One-minute load average was 3.25 before run 1. `vmstat` samples (all 16 virtual CPUs) show about 73 to 74 per cent idle during runs 1, 2 and 4, and **about 40 per cent idle with about 20 per cent I/O wait during run 3**, with heavy disk reads (the cause was not captured: no process was recorded, and no test or build of this work was running). No test or build of this work ran at the same time, apart from BenchmarkDotNet's own build step before each class. The full samples are in `writers-environment.txt`. |
| What is outside the measured call | Event construction and the first size and fingerprint pass. Events are built, and their size and fingerprint computed, in setup (once for the JSONL pool of 1,024 events, and before every iteration for the EF writer, whose every stored event needs a new key). The 562-byte representative decision from above is the event. |
| What is inside the measured call | Everything the writer does for one `WriteAsync` and waiting for its completed task: admission, the lock, the writer's own byte encoding of the record, and the I/O. For the EF writer also a context from the factory, the connection, the two PRAGMA reads that verify durability, the insert and its commit. One thread, no contention. |
| Jobs | JSONL: one launch, 5 warm-up and 15 measured iterations, throughput strategy, BenchmarkDotNet chooses the invocation count. EF: one launch, 3 warm-up and 15 measured iterations of exactly 128 invocations each, throughput strategy. Both with BenchmarkDotNet's default outlier handling, which removes upper outliers before it computes the mean. |

### JSONL writer: warmed append (class `JsonlWriterBenchmarks`)

Default options (4 KiB events, 16 MiB files, 256 MiB quota, 30 days, 256 recent keys), one writer, a pool of 1,024 distinct events that cycles (larger than the 256-key window, so every call writes a new line and none is a duplicate retry; a tally line in the raw output confirms 0 duplicates). Every measured receipt was ACCEPTED / `Retained`. The default quota means a rotation, with deletions, about once per 30,000 appends (203 files created over 6.0 million appends in runs 1, 2 and 4; in run 3 BenchmarkDotNet chose a larger invocation count, so the tally there is 12.1 million appends and 405 files): that cost is **inside** the mean. `Error` is half of the 99.9 per cent confidence interval that BenchmarkDotNet prints.

| Run | Machine | Mean | Error | Std dev | Mean of all 15 iterations | Fastest to slowest iteration | Allocated per operation |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | about 73 % idle | 2.030 µs | 0.176 µs | 0.147 µs | 2.1 µs | 1.8 to 2.8 µs | 153 B |
| 2 | about 73 % idle | 1.992 µs | 0.149 µs | 0.139 µs | 2.0 µs | 1.8 to 2.3 µs | 153 B |
| 3 | about 40 % idle, I/O wait | 1.829 µs | 0.127 µs | 0.119 µs | 1.8 µs | 1.7 to 2.0 µs | 153 B |
| 4 | about 74 % idle | 2.064 µs | 0.401 µs | 0.355 µs | 2.1 µs | 1.7 to 3.3 µs | 153 B |

- **About 1.8 to 2.1 µs per append in four runs**, and 153 bytes allocated per append (the memory writer's figure above, 152 B, is a receipt and a completed task; the JSONL figure was not broken down). Run 4 has the widest error (about 19 per cent of its mean). The four means span 1.83 to 2.06 µs, so quote a range, not a point.
- The write is a system call to a file in the operating system's page cache. **No `fsync` happens**, so these figures say nothing about what making the line durable would cost. They are for `BestEffortPersistent` evidence only.
- Only the 562-byte event was measured, so nothing is said about other event sizes.

### JSONL writer: retained behaviour under rotation (scenario `jsonl-rotation`)

A small file size and quota make the writer rotate and delete constantly: 64 KiB files, a 256 KiB quota, 30-day expiry unchanged, 200,000 appends of the same pool of 4,096 distinct events (a 563-byte line each, 112,600,000 bytes in all). The timed pass has nothing else in its loop, after a 100,000-append warm-up on another writer. A second pass, not timed, lists the directory after **every** write and compares the bytes on disk with the quota. Two runs, one after the other:

| Measure | Run 1 | Run 2 |
| --- | ---: | ---: |
| Mean time per append, rotation and deletion included | 2,582.4 ns | 2,128.5 ns |
| Allocated per append | 223.7 B | 223.9 B |
| Garbage collections during the 200,000 appends | gen0 3, gen1 0, gen2 0 | gen0 3, gen1 0, gen2 0 |
| Files created, rotations | 1,725 and 1,724 | 1,725 and 1,724 |
| Quota deletions | 1,721 files, 112,395,068 bytes | 1,721 files, 112,395,068 bytes |
| Age expiries, deletion failures, degraded | 0, 0, no | 0, 0, no |
| On disk at the end | 4 files, 204,932 bytes (the writer's own figure agrees) | 4 files, 204,932 bytes (the writer's own figure agrees) |
| Bytes appended against deleted plus on disk | 112,600,000 = 112,395,068 + 204,932 | 112,600,000 = 112,395,068 + 204,932 |
| Largest total of audit files seen after any write (second pass) | 261,232 bytes, in at most 4 files | 261,232 bytes, in at most 4 files |
| Writes after which the quota (262,144 bytes) was exceeded | 0 | 0 |

- **Retained bytes stayed within the quota** after every one of 200,000 writes in each run, and the counters balanced exactly. The largest total seen, 261,232 bytes (four files of 65,308 bytes, 116 lines each), is 912 bytes under the quota, because the writer reserves room for the file it is filling.
- **A rotation, with its deletion, happens about every 116 appends here.** The scenario's mean (2.1 to 2.6 µs per append) is 0.1 to 0.6 µs above the plain-append mean of about 2.0 µs in the table above. That gap is no larger than the spread between the two scenario runs (454 ns), and the two figures come from different harnesses (a timed loop and BenchmarkDotNet) and different machine states, so it is **not** a measured cost of rotation. The scenario allocates about 71 bytes per append more than the plain run (224 against 153); that difference was not attributed.
- The scenario writes one event shape from one thread. It says nothing about contention, about a slower disk or about a quota much larger than the file size.

### EF Core writer: one write to a SQLite file with `synchronous=FULL` (class `EfWriterBenchmarks`)

The verified-durable path: the writer reads `PRAGMA synchronous` and `PRAGMA database_list` on its own connection, saves one row and answers COMMITTED. The benchmark fails at cleanup if any measured receipt is not COMMITTED / `Retained`, and it did not (a tally line in each raw file counts 2,448 writes per journal mode, none other than COMMITTED / `Retained`). One thread, no contention, an empty-to-small table (about 2,400 rows at the end).

| Run | Machine | Journal mode | Mean | Error | Std dev | Mean of all 15 iterations | Fastest to slowest iteration |
| --- | --- | --- | ---: | ---: | ---: | ---: | ---: |
| 1 | about 73 % idle | rollback journal | 1.312 ms | 0.179 ms | 0.159 ms | 1.364 ms | 1.08 to 2.09 ms |
| 1 | about 73 % idle | WAL | 1.465 ms | 0.340 ms | 0.318 ms | 1.465 ms | 0.98 to 2.03 ms |
| 2 | about 73 % idle | rollback journal | 1.566 ms | 0.199 ms | 0.186 ms | 1.566 ms | 1.18 to 1.85 ms |
| 2 | about 73 % idle | WAL | 1.123 ms | 0.208 ms | 0.184 ms | 1.164 ms | 0.84 to 1.73 ms |
| 3 | about 40 % idle, I/O wait | rollback journal | 3.268 ms | 0.856 ms | 0.801 ms | 3.268 ms | 2.42 to 4.86 ms |
| 3 | about 40 % idle, I/O wait | WAL | 1.984 ms | 0.712 ms | 0.666 ms | 1.984 ms | 1.11 to 3.40 ms |
| 4 | about 74 % idle | rollback journal | 1.365 ms | 0.262 ms | 0.245 ms | 1.365 ms | 0.95 to 1.92 ms |
| 4 | about 74 % idle | WAL | 1.380 ms | 0.299 ms | 0.279 ms | 1.380 ms | 1.08 to 1.90 ms |

- **About 1.1 to 1.6 ms per COMMITTED write in the six measurements (three runs, two journal modes) taken on a machine that was about 73 to 74 per cent idle.** **These figures are noisy.** The error is 13 to 36 per cent of the mean in every row (13 to 23 per cent in the six quieter ones), the slowest iteration within a row is 1.6 to 3.1 times the fastest, and the same benchmark gave 1.31, 1.57 and 1.37 ms (rollback journal) and 1.47, 1.12 and 1.38 ms (WAL) in three runs on similar machine states. The two journal modes cannot be told apart: each is faster in some run. No ordering of the two is claimed.
- **Run 3 shows how sensitive the figure is.** With heavy disk reads on the machine (the cause was not identified), the rollback-journal mean was 3.27 ms and the WAL mean 1.98 ms, with errors of 0.86 and 0.71 ms. It is kept, not trimmed.
- **Allocation is about 68 KB per write** (68.06 to 68.1 KB in every row, BenchmarkDotNet's kilobyte of 1,024 bytes), against the JSONL writer's 153 bytes. Where the allocation goes was not profiled.
- **The SQLite figure reflects this machine's file system and its `synchronous=FULL` fsync behaviour**: an ext4 volume on a virtual disk, whose host may cache writes. It does not say what the same write costs on another disk, with another SQLite library or journal setting, on Windows, or on any other database. **PostgreSQL was not measured.**
- Per-write latency percentiles were not measured: one BenchmarkDotNet iteration is the mean of 128 writes, so its range is a range of means, not of single writes. Concurrent writers (the writer admits one at a time by default) and a table that has grown large were not measured.

## Limits of these measurements

- **One machine, one virtual machine, a busy host.** Results will move on other hardware and under other load.
- **Two harnesses differ, and so do repeated runs.** For the same operation the scenario program reported 140.6 ns (count-bound) and 112.3 ns (byte-bound) against BenchmarkDotNet's 151.3 ns and 135.4 ns in this run: 7 per cent lower and 17 per cent lower, as a fraction of the BenchmarkDotNet figure. Against the earlier run of the same code (108.2 ns and 106.6 ns) the spread is larger. The scenarios run once per case. Quote a range.
- **One run per scenario cell, no repetition.** The contention figures are single 3-second samples. Latency percentiles, GC pause times, peak and settled resident memory were not measured. The design asks for them at host level, which does not exist yet.
- **A short BenchmarkDotNet job.** One launch, 15 iterations, no outlier tuning.
- **Steady state versus cold.** The append rows exclude the first pass. The first pass is measured in isolation, with a wider error because each iteration is short.
- **One event shape.** The size pass is linear in fields and bytes. Maximum-size events were not benchmarked.
- **No comparison between writers.** The memory writer was measured on 23 December and the JSONL and EF Core writers on 24 December, under different machine states and doing different work per call. No writer is called faster than another, and no alternative implementation was measured.
- **JSONL and EF Core.** One event shape, one thread, one virtual disk, one SQLite library, four short BenchmarkDotNet runs on a shared machine that was not idle, no per-write percentiles, no durability cost for the JSONL writer (it never calls `fsync`), no Windows, no PostgreSQL and no other file system.

## Repeating the measurements

```text
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- --filter '*AppendBenchmarks*' '*FirstPassBenchmarks*' --artifacts artifacts/bdn
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- retained
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- contended 3
AUDITING_BENCH_DIRECTORY=<a directory on a real disk> dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- --filter '*JsonlWriterBenchmarks*' '*EfWriterBenchmarks*' --artifacts artifacts/bdn
AUDITING_BENCH_DIRECTORY=<a directory on a real disk> dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- jsonl-rotation 200000
```

`--artifacts artifacts/bdn` keeps BenchmarkDotNet's output under the git-ignored `artifacts/` folder. The first three commands are the memory writer's measurements; the last two are the JSONL and EF Core ones, and they need a scratch directory on a real disk (they use the system temporary directory when the variable is not set, which is often a RAM file system; the rotation scenario prints whether the variable was set). Close other heavy work first and record the machine load, and run them one at a time: never beside a build or the tests. Make no contended performance claim from a virtual machine. See [Testing and measurement](agents/testing-and-measurement.md).
