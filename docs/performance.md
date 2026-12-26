# Performance

These are measurements of this implementation on one machine. They are not a promise, a requirement or a comparison with anything else. Append cost is measured apart from event construction. The raw output is kept in [performance-data](performance-data/environment.txt): `environment.txt`, `append-benchmarks-bdn.*`, `first-pass-benchmarks-bdn.*`, `retained-scenario.txt` and `contended-scenario.txt` for the memory writer (23 December 2026); `writers-rerun-environment.txt`, `writers-rerun-bdn-run*.txt` (with matching `jsonl-writer-rerun-bdn-run*.csv` and `ef-writer-rerun-bdn-run*.csv`), `jsonl-rotation-rerun-run*.txt` and `writers-rerun-controls.txt` for the JSONL and EF Core writers (24 December 2026, the current figures); `aot-*.txt` for the Native AOT and trimming checks (24 December 2026, see [Native AOT and trimming evidence](#native-aot-and-trimming-evidence)); and the superseded first 24 December files, `writers-environment.txt`, `writers-bdn-run*.txt`, `jsonl-writer-bdn-run*.csv`, `ef-writer-bdn-run*.csv` and `jsonl-rotation-scenario-run*.txt` ([why](#superseded-measurements)).

The sections up to [the JSONL and EF Core writers](#the-jsonl-and-ef-core-writers) measure the **memory writer**, on 23 December 2026. That section covers the other two writers, on 24 December 2026, under its own environment.

**Which raw files hold iteration lines.** The files for the JSONL and EF Core writers (`writers-rerun-bdn-run*.txt`) keep every `WorkloadActual` iteration line, BenchmarkDotNet's warnings and its outlier hints, as [Testing and measurement](agents/testing-and-measurement.md) asks. The two memory-writer BenchmarkDotNet files, `append-benchmarks-bdn.txt` and `first-pass-benchmarks-bdn.txt`, hold only the summary table: they have **no** iteration lines, no warning text and no outlier hints, because the console log of those runs was not kept. The scenario files (`retained-scenario.txt`, `contended-scenario.txt` and the rotation files) are the scenario programs' own output and have no iteration lines by nature. A statement below about what BenchmarkDotNet printed for the memory writer therefore cannot be checked against the kept files.

## Allocation since `ValueTask`

`IAuditWriter.WriteAsync` now returns `ValueTask<AuditReceipt>`, so a writer that answers synchronously allocates no task. Allocation was measured again on 25 December 2026. **These are the current allocation figures.** The allocation columns further down that say "before `ValueTask`" are superseded and kept as recorded.

**Only allocation is updated.** The new runs were single runs on a shared machine, so their timings are not quoted: every timing on this page is from the earlier runs, taken with writers that returned a `Task`.

| Measurement | Before `ValueTask` | Now | Raw file |
| --- | ---: | ---: | --- |
| Memory writer: steady-state append (by count or by bytes) and duplicate retry | 152 B | 80 B | `memory-benchmarks-valuetask-bdn.txt` |
| Memory writer: first append of a fresh event, construction excluded | 152 B | 80 B | the same |
| Memory writer: construct a new event and append it | 600 B | 528 B | the same |
| Memory writer: `retained` scenario, both cases | 152.0 B | 80.0 B | `retained-scenario-valuetask.txt` |
| Memory writer: `contended` scenario, all nine cells | 152.0 B | 80.0 B | `contended-scenario-valuetask.txt` |
| JSONL writer: warmed append | 153 B | 81 B | `writers-valuetask-bdn-run1.txt` |
| JSONL writer: `jsonl-rotation` scenario | 252.5 to 253.2 B | 182.0 B | `jsonl-rotation-valuetask-run1.txt`, `jsonl-rotation-valuetask-run2.txt` |
| EF Core writer: one write to a SQLite file, both journal modes | 67.83 to 67.88 KB | 67.77 to 67.78 KB (one run) | `writers-valuetask-bdn-run1.txt` |

The 80 B is the `AuditReceipt`. The load and method of these runs are in `valuetask-environment.txt`, and the BenchmarkDotNet exports are `append-benchmarks-valuetask-bdn.csv`, `first-pass-benchmarks-valuetask-bdn.csv`, `jsonl-writer-valuetask-bdn-run1.csv` and `ef-writer-valuetask-bdn-run1.csv`.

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

Events are built once, before timing. Timed operations call `WriteAsync` and wait on the already-completed result (a `Task` in the runs of 23 and 24 December, a `ValueTask` since). A pool of 1,024 distinct events cycles through a writer that holds 256 (or about 128 by bytes), so each timed append in the eviction cases evicts exactly one older event. The representative event is a decision with all decision inputs, two finding codes, one gap code and two evidence references: 562 canonical encoded bytes.

An event computes its canonical size and fingerprint once, on first use, and caches them. The pool events had their first pass during setup, so the "steady state" rows below do not include it. The first pass is measured separately, in isolation, and added up in "The cold path".

### Append cost and allocation (BenchmarkDotNet, class `AppendBenchmarks`)

One launch, 5 warm-up and 15 measured iterations per benchmark. `Error` is half of the 99.9 per cent confidence interval that BenchmarkDotNet prints.

| Operation | Mean | Error | Std dev | Allocated per operation (before `ValueTask`) |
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

- **The two steady-state append rows carry wide errors** (the error is 10 per cent of the mean in the first row and 4 per cent in the second). An earlier version of this page called them bimodal and said BenchmarkDotNet warned about it; the console log was not kept, so that cannot be checked here and is withdrawn. An earlier run of the same code on the same host read about 108 ns and 107 ns against 151.3 ns and 135.4 ns here; the raw output of that earlier run was not kept either, so only this run is backed by data in this repository. On this busy virtual machine repeated runs of identical code differ by tens of per cent, so quote a range of roughly 105 to 150 ns, not a point; the lower end rests on the unkept run.
- **The two cached-read rows are at or below the measurement resolution.** About 0.3 ns is one or two processor cycles, less than a call. Read them as "a field read, effectively free", not as precise figures.
- **Allocation was 152 bytes per append in these runs:** the `AuditReceipt` (80 B, it carries the event identity and fingerprint) and the completed `Task<AuditReceipt>` (72 B). [Since `ValueTask`](#allocation-since-valuetask) it is the receipt alone. Eviction, retention and duplicate detection allocate nothing at steady state.
- Duplicate paths are cheaper than a fresh append (no eviction). The full content comparison of an equal distinct instance costs about 10 ns more than the `ReferenceEquals` shortcut, within the noise.
- The construction rows include string interpolation (three identifiers) and fresh code-list arrays, so read them as "what building one representative event costs in a caller", not as the cost of the constructor alone.

### The cold path: the first pass moved to first use of an event (class `FirstPassBenchmarks`)

Before the cached size and fingerprint, the writer measured the size on every append (a size-only pass of about 120 ns, a development measurement whose raw output was not kept). Now an event computes its size and its FNV-1a fingerprint once, on first use, which is usually its first write. So **the cost moved from the writer's append to the first use of an event**, and it grew. To measure it directly and not as the difference of two noisy means, each iteration is preceded by an unmeasured setup that builds 4,096 fresh events and collects garbage, and the measured call touches each event once. 25 iterations, 3 warm-up.

| Operation | Mean | Error | Std dev | Allocated (before `ValueTask`) |
| --- | ---: | ---: | ---: | ---: |
| First size and fingerprint pass on a fresh 562-byte event | 574.8 ns | 20.3 ns | 24.9 ns | 0 B |
| First append of a fresh event, evicting one (first pass plus append, construction excluded) | 685.9 ns | 22.9 ns | 27.3 ns | 152 B |

- **The first pass takes about 0.57 µs in this run.** Other runs of the same benchmark and a hand-timed loop gave between about 0.5 and 0.9 µs; the raw output of those runs was not kept, so only the 0.57 µs run above is backed by data in this repository. (A run in which a garbage collection landed inside the measured region read far higher, which is why the setup now settles the heap.) Quote **0.5 to 0.9 µs**. That is **roughly 4 to 8 times the old size-only pass** of about 0.12 µs. These figures assume the tiered JIT has caught up and the data is cache-warm: a run with tiered compilation disabled (`DOTNET_TieredCompilation=0`) read about four times slower for reasons not isolated here, and a fresh process pays more for its first events. The FNV-1a fingerprint is a byte-by-byte dependency chain and accounts for most of it.
- Each iteration is short: a batch of 4,096 events at about 0.57 µs each is about 2.4 ms (arithmetic from the table, not a BenchmarkDotNet figure). An earlier version of this page said BenchmarkDotNet warned about it; that came from a console log that was not kept, and is withdrawn. A short iteration is inherent in measuring a once-only cost, so the figures carry a wider error than the steady-state rows (the error is 3.3 to 3.5 per cent of the mean here).
- **The cold-append total** for an event that is built and written once is construction (1,576 ns) plus the first pass (about 575 ns) plus the append (about 110 to 150 ns steady state): about 2.3 µs. The direct measurement of construct plus append is 2,314.9 ns, consistent with that sum. The writer's append is cheaper than before, but only for an event whose size is already computed (a retry, an eviction, a receipt, a second write). For an event written once, the added cost is the fingerprint, about 0.45 µs over the old size-only pass, paid at first use.
- No old-versus-new comparison of "append" is made here: it would compare a warm append with a cold one.

### Contention (scenario `contended`)

One shared writer (4 KiB, 256 events, 1 MiB), prebuilt events, 1 second warm-up and 3 seconds measured per cell, one run per cell. "Distinct, evicting" gives each thread its own slice of 1,024 events so every write evicts. "Same instance" has every thread write one retained event. "Equal instances" gives each thread its own equal copy.

| Mode | Threads | Total ops/s | Per-thread ops/s | Allocated B/op (before `ValueTask`) |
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

| Case | Mean per append | Allocated per append (before `ValueTask`) | Retained after one million writes | Evicted |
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

Re-measured on 24 December 2026 (14:24 to 14:49 UTC), after the writer fixes and with the corrected EF benchmark. Everything below states what the raw files show for this machine in that window. Nothing is compared with the memory writer's figures above (different day, different load, different work per call), and nothing is extrapolated to another disk, another database or Windows. The first 24 December runs are superseded: see [Superseded measurements](#superseded-measurements).

### Environment and method

| Item | Value |
| --- | --- |
| Hardware and software | The same virtual machine as above: Intel Core Ultra 9 185H as a VMware guest with 16 virtual CPUs, 51,104 MB of memory, Ubuntu 26.04.1 LTS, Linux 7.0.0-56-generic, SDK 10.0.116, runtime 10.0.16, RyuJIT x86-64-v3, Release build, concurrent workstation garbage collector. BenchmarkDotNet 0.15.8 with `MemoryDiagnoser`. |
| Storage under the file benchmarks | A directory created for the runs on an ext4 file system on an LVM volume of the virtual machine (`writers-rerun-environment.txt`), deleted afterwards. The system temporary directory is a RAM file system here, where `fsync` costs nothing, so it was **not** used for the benchmarked files. The benchmarks read the directory from `AUDITING_BENCH_DIRECTORY`. Whether the virtual disk's write cache honours `fsync` was not checked. |
| SQLite | `Microsoft.EntityFrameworkCore.Sqlite` 10.0.15 with its bundled native library (SQLitePCLRaw 2.1.13). The SQLite library version was not recorded. A file database, connection pooling on (the default), `synchronous` FULL (the default) and a journal mode set explicitly to `delete` (SQLite's rollback journal) or `wal`. Setup reads `journal_mode` and `synchronous` back on a connection from the measured factory and fails the run if they are not what the parameter names; each raw file shows the lines `// EF setup: effective journal_mode=delete, synchronous=2` and `... journal_mode=wal, synchronous=2`. |
| Load | **Not quiet, and not quiet in a way that changes between runs.** About 30 minutes were spent waiting for the machine to quiet down (load average 14 to 31 and CPU idle 13 to 39 per cent for most of it, from other users' processes that are not part of this work and were not stopped). The runs started when the load had begun to fall (load average 5 at the start), and it rose again from the second run on. During the five BenchmarkDotNet runs the one-minute load average at the start and end of each run was 4.9 to 5.8, 6.1 to 13.5, 12.4 to 10.5, 14.5 to 11.6 and 11.3 to 14.3, and the mean CPU idle was 56, 26, 49, 41 and 41 per cent (`vmstat` every 5 seconds, 16 virtual CPUs; I/O wait 1 to 2 per cent). This is heavier than the 73 per cent idle of the first 24 December runs. The per-run loads are in the table headings below and in `writers-rerun-environment.txt`. No build or test of this work ran beside any run. |
| What is **outside** the measured call | Event construction and the first size and fingerprint pass. Events are built, and their size and fingerprint computed, in setup (once for the JSONL pool of 1,024 events, and before every iteration for the EF writer, whose every stored event needs a new key). The 562-byte representative decision from above is the event. |
| What is **inside** the measured call | Everything the writer does for one `WriteAsync` and waiting for its completed result: admission, the lock, **the writer's own byte encoding of the record**, and the I/O. For the EF writer also a context from the factory, the connection, **the three PRAGMA reads that verify durability** (`synchronous`, `journal_mode`, `database_list`), the insert and its commit. For the JSONL writer the **rotation and the deletion of old files are inside the mean**, at about one rotation per 30,000 appends (the tally lines show 6,029,314 appends and 203 files created, one file per 29,700 appends). One thread, no contention. |
| Factory shape | The EF benchmark's `IDbContextFactory` builds its `DbContextOptions` **once**, as `AddDbContextFactory` would. The documented sample builds the options on every call instead, so the EF figures belong to the built-once shape and not to building options per call. The benchmark adds no connection interceptor: `synchronous` is the SQLite default and the writer verifies it on its own connection at every measured write. |
| Jobs | JSONL: one launch, 5 warm-up and 15 measured iterations, throughput strategy, BenchmarkDotNet chooses the invocation count. EF: one launch, 3 warm-up and 15 measured iterations of exactly 128 invocations each, throughput strategy, parameters `delete` and `wal` (run in that order within one run). Both with BenchmarkDotNet's default outlier handling, which removes upper outliers before it computes the mean. |

`Error` in the tables is half of the 99.9 per cent confidence interval that BenchmarkDotNet prints. "Mean of all 15" and "Fastest to slowest" are computed from every `WorkloadActual` line in the raw file; the table `Mean` is BenchmarkDotNet's, after it removes upper outliers (the last column says how many it removed, so a table mean can be below the mean of all 15).

### JSONL writer: warmed append (class `JsonlWriterBenchmarks`)

Default options (4 KiB events, 16 MiB files, 256 MiB quota, 30 days, 256 recent keys), one writer, a pool of 1,024 distinct events that cycles (larger than the 256-key window, so every call writes a new line and none is a duplicate retry; a tally line in each raw file confirms 0 duplicates). Every measured receipt was ACCEPTED / `Retained`. The tally line of every run reads 6,029,314 appends and 203 files created (187 deleted by quota), so a rotation with deletions happens about once per 29,700 appends, and that cost is **inside** the mean.

| Run | Machine (load average start to end; mean CPU idle) | Mean | Error | Std dev | Mean of all 15 | Fastest to slowest | Outliers removed | Allocated per operation (before `ValueTask`) |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 4.9 to 5.8; 56 % idle | 2.902 µs | 0.320 µs | 0.299 µs | 2.907 µs | 2.58 to 3.48 µs | 0 | 153 B |
| 2 | 6.1 to 13.5; 26 % idle | 3.574 µs | 0.600 µs | 0.561 µs | 3.579 µs | 2.91 to 4.59 µs | 0 | 153 B |
| 3 | 12.4 to 10.5; 49 % idle | 3.325 µs | 0.133 µs | 0.111 µs | 3.422 µs | 3.16 to 4.26 µs | 2 | 153 B |
| 4 | 14.5 to 11.6; 41 % idle | 3.204 µs | 0.301 µs | 0.267 µs | 3.256 µs | 2.85 to 3.92 µs | 1 | 153 B |
| 5 | 11.3 to 14.3; 41 % idle | 3.285 µs | 0.175 µs | 0.146 µs | 3.351 µs | 3.03 to 3.82 µs | 2 | 153 B |

- **About 2.9 to 3.6 µs per append in five runs** on a machine that was 26 to 56 per cent idle, and 153 bytes allocated per append in those runs ([81 B since `ValueTask`](#allocation-since-valuetask)) (Gen0 0.0114 per 1,000 operations in every run; the memory writer's figure above, 152 B, is a receipt and a completed task, and the JSONL figure was not broken down). The five means span 2.90 to 3.57 µs. Run 1, on the quietest machine, is the lowest. The errors are 4 to 17 per cent of the mean. BenchmarkDotNet printed a `MultimodalDistribution` warning for run 1 (the raw file has the text).
- **The first 24 December runs read 1.83 to 2.06 µs. For the plain append that difference is the machine: the control shows no difference between the committed code and the fixed code.** (The rotation path did change its allocation: see below.) A control run alternated the committed HEAD code (before the JSONL fixes) and the fixed code, A, B, A, B, A, B, on this machine at load 12 to 21, still not quiet (`writers-rerun-controls.txt`). HEAD gave 3.832, 4.063 and 3.866 µs (mean 3.920) and the fixed code 3.862, 3.818 and 3.757 µs (mean 3.812). The two are not distinguishable at that noise, and both are about twice the first morning figure. The allocation per append was 153 B for both. Why the machine ran twice as slow was not investigated beyond the load figures.
- The write is a system call to a file in the operating system's page cache. **No `fsync` happens**, so these figures say nothing about what making the line durable would cost. They are for `BestEffortPersistent` evidence only.
- Only the 562-byte event was measured, so nothing is said about other event sizes.

### JSONL writer: retained behaviour under rotation (scenario `jsonl-rotation`)

A small file size and quota make the writer rotate and delete constantly: 64 KiB files, a 256 KiB quota, 30-day expiry unchanged, 200,000 appends of the same pool of 4,096 distinct events (a 563-byte line each, 112,600,000 bytes in all, 116 lines per file). The timed pass has nothing else in its loop, after a 100,000-append warm-up on another writer. A second pass, not timed, lists the directory after **every** write and compares the bytes on disk with the quota. Six runs, one after another (`jsonl-rotation-rerun-run1.txt` to `jsonl-rotation-rerun-run6.txt`):

| Run | Machine (load average start to end; mean CPU idle, samples) | Mean time per append, rotation and deletion included | Allocated per append (before `ValueTask`) | Garbage collections |
| --- | --- | ---: | ---: | --- |
| 1 | 5.8 to 6.1; 56 % (2 samples) | 3,921.5 ns | 253.2 B | gen0 4, gen1 0, gen2 0 |
| 2 | 13.5 to 12.4; 54 % (1 sample) | 3,914.2 ns | 253.1 B | gen0 4, gen1 0, gen2 0 |
| 3 | 10.5 to 10.2; 40 % (2 samples) | 5,466.9 ns | 252.8 B | gen0 4, gen1 0, gen2 0 |
| 4 | 11.6 to 11.3; 46 % (10 samples) | 4,585.5 ns | 252.5 B | gen0 4, gen1 0, gen2 0 |
| 5 | 14.3 to 14.0; 39 % (10 samples) | 5,148.9 ns | 252.8 B | gen0 4, gen1 0, gen2 0 |
| 6 | 14.0 to 13.8; 45 % (10 samples) | 4,368.8 ns | 252.6 B | gen0 4, gen1 0, gen2 0 |

Every run gave the same counters: 1,725 files created (1,724 rotations), 1,721 files and 112,395,068 bytes deleted by quota, no age expiry, no deletion failure, not degraded, 4 files and 204,932 bytes on disk at the end, and no receipt other than ACCEPTED. In every run the second pass checked 200,000 writes: **the largest total of audit files seen on disk after any write was 261,232 bytes in at most 4 files, and the quota (262,144 bytes) was exceeded after 0 writes.**

- **The independent evidence is the directory listing.** Pass 2 sums the sizes of the files that are actually in the directory after every write, and does not use the writer's own counters. It shows the quota held on disk after each of 200,000 writes in each of six runs. It does not check the file contents or that each line is whole.
- **The "balance" line is not independent evidence.** Pass 1 prints that appended bytes equal deleted bytes plus bytes on disk, and it was True in every run, but all three numbers are the writer's own statistics, so the line checks the writer's counters against one another. Read it as a consistency check of the bookkeeping, not as proof about the disk.
- The largest total seen, 261,232 bytes (four files of 65,308 bytes), is 912 bytes under the quota, because the writer reserves room for the file it is filling.
- **A rotation, with its deletion, happens about every 116 appends here.** The scenario's mean (3.91 to 5.47 µs, span 1.55 µs) is above the same-time plain-append mean in all five runs that have a pair (runs 1 to 5, same machine state in the same minutes), by 1.02, 0.34, 2.14, 1.38 and 1.86 µs. That gap is as large as the spread between the scenario's own runs, and the two figures come from different harnesses (a timed loop and BenchmarkDotNet) and different machine states, so the cost of one rotation is **not** determined by these runs, and no per-rotation figure is quoted.
- **The scenario allocated about 253 bytes per append in these runs ([182 B since `ValueTask`](#allocation-since-valuetask)), 27 bytes more than the same scenario on the committed HEAD code of that day** (225.5 B in all three control runs, against 252.9 B for the fixed code in the control and 252.5 to 253.2 B above): the allocation does not depend on load. The plain append is 153 B for both. The difference shows only in the scenario that rotates every 116 appends (the benchmark rotates once per 29,700 and allocates the same 153 B as before), which points at the rotation path; it was not attributed further.
- The scenario writes one event shape from one thread. It says nothing about contention, about a slower disk or about a quota much larger than the file size.

### EF Core writer: one write to a SQLite file with `synchronous=FULL` (class `EfWriterBenchmarks`)

**Measured with one secondary index.** The table has had two since 26 December 2026 ([the schema](ef-writer.md#the-schema)), and this benchmark was not run again, so a write may now cost more than shown. The server-side insert cost of the index sets is in the [decision log](agents/decision-log.md#proposed-indexes-and-write-cost).

The verified-durable path: the writer reads `PRAGMA synchronous`, `PRAGMA journal_mode` and `PRAGMA database_list` on its own connection, saves one row and answers COMMITTED. The benchmark fails at cleanup if any measured receipt is not COMMITTED / `Retained`, and it did not: the tally line in every raw file counts 2,448 writes per journal mode, none other than COMMITTED / `Retained`. One thread, no contention, a table of about 2,400 rows at the end. Allocation is 67.83 to 67.88 KB per write in every row (BenchmarkDotNet's kilobyte of 1,024 bytes), against the JSONL writer's 153 bytes before `ValueTask`; where it goes was not profiled. One run [since `ValueTask`](#allocation-since-valuetask) read 67.78 KB (`delete`) and 67.77 KB (`wal`).

| Run | Machine | Journal mode | Mean | Error | Std dev | Mean of all 15 | Fastest to slowest | Outliers removed |
| --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 4.9 to 5.8; 56 % idle | delete | 4.539 ms | 0.588 ms | 0.491 ms | 5.031 ms | 3.72 to 9.29 ms | 2 |
| 1 | | wal | 2.234 ms | 0.584 ms | 0.517 ms | 2.342 ms | 1.72 to 3.85 ms | 1 |
| 2 | 6.1 to 13.5; 26 % idle | delete | 11.363 ms | 2.033 ms | 1.902 ms | 11.363 ms | 7.87 to 13.72 ms | 0 |
| 2 | | wal | 3.558 ms | 1.611 ms | 1.507 ms | 3.559 ms | 1.98 to 7.01 ms | 0 |
| 3 | 12.4 to 10.5; 49 % idle | delete | 5.128 ms | 1.001 ms | 0.936 ms | 5.128 ms | 3.87 to 7.28 ms | 0 |
| 3 | | wal | 2.659 ms | 0.516 ms | 0.458 ms | 2.762 ms | 2.24 to 4.21 ms | 1 |
| 4 | 14.5 to 11.6; 41 % idle | delete | 6.933 ms | 1.057 ms | 0.883 ms | 7.436 ms | 5.85 to 10.89 ms | 2 |
| 4 | | wal | 2.698 ms | 0.747 ms | 0.699 ms | 2.698 ms | 1.78 to 4.14 ms | 0 |
| 5 | 11.3 to 14.3; 41 % idle | delete | 8.487 ms | 1.558 ms | 1.381 ms | 8.815 ms | 6.32 to 13.40 ms | 1 |
| 5 | | wal | 3.113 ms | 0.370 ms | 0.328 ms | 3.174 ms | 2.53 to 4.03 ms | 1 |

- **The two journal modes differ, and by a lot more than the noise within a run.** In all five runs the `delete` mean is above the `wal` mean: the ratios are 2.03, 3.19, 1.93, 2.57 and 2.73, and the five `delete` means (4.54 to 11.36 ms) are all above the five `wal` means (2.23 to 3.56 ms). A control run with the order reversed (`wal` first, then `delete`, three runs, `writers-rerun-controls.txt`) gave wal 2.990, 4.169 and 3.379 ms against delete 6.380, 9.577 and 8.109 ms, ratios 2.13, 2.30 and 2.40. So `delete` was slower than `wal` in 8 of 8 paired runs, in either run order. **The size of the difference is not stable** (1.9 to 3.2 times, and the absolute figures move by a factor of 2.5 between runs), and the first 24 December rows that appeared to show no difference were two runs in WAL (see below). Why `delete` is slower here was not measured: a rollback-journal commit syncs more than once and a WAL commit syncs the log, which is a plausible reason, but the number of syncs was not counted. This says nothing about another disk or file system.
- **These figures are noisy.** The error is 12 to 45 per cent of the mean in every row, the slowest iteration within a row is 1.6 to 3.6 times the fastest, and BenchmarkDotNet printed a `MultimodalDistribution` warning for run 2 (the raw file has the text). The machine was 26 to 56 per cent idle, with other users' work on it. Do not quote a point value from this table: quote **about 2 to 4 ms per COMMITTED write in WAL and about 4 to 11 ms with the rollback journal, on this shared machine in this window.** Runs 1 to 5 are all kept; run 2 on the busiest machine is the highest in both modes.
- The first 24 December `wal` rows read 1.1 to 2.0 ms and these read 2.2 to 3.6 ms. They are not comparable: the machine was busier now, the writer now also reads `journal_mode` on every write, and the old benchmark ran an interceptor that issued an extra command when a connection was opened. What accounts for the difference was not isolated.
- **The SQLite figure reflects this machine's file system and its `synchronous=FULL` fsync behaviour**: an ext4 volume on a virtual disk, whose host may cache writes. It does not say what the same write costs on another disk, with another SQLite library or journal setting, on Windows, or on any other database. **PostgreSQL write performance has no figure here.**
- Per-write latency percentiles were not measured: one BenchmarkDotNet iteration is the mean of 128 writes, so its range is a range of means, not of single writes. Concurrent writers (the writer admits one at a time by default) and a table that has grown large were not measured.

### Superseded measurements

The first 24 December 2026 files are kept as recorded and marked superseded: `writers-environment.txt`, `writers-bdn-run1.txt` to `writers-bdn-run4.txt` (each now starts with a line saying so), `jsonl-writer-bdn-run1.csv` to `jsonl-writer-bdn-run4.csv`, `ef-writer-bdn-run1.csv` to `ef-writer-bdn-run4.csv` and `jsonl-rotation-scenario-run1.txt` and `jsonl-rotation-scenario-run2.txt` (the CSV files are BenchmarkDotNet exports, to which a note cannot be added, so the note is here). Do not quote them. Why:

- **The "rollback-journal" EF rows ran in WAL.** EF Core's `EnsureCreated` leaves a new SQLite file in WAL (the test `AFileCreatedByEnsureCreated_StartsInWalMode_WhichIsOneOfTheSafeModes` pins it), and that benchmark set a mode only for the `wal` parameter. So the old two rows were one journal mode measured twice, which is why they "could not be told apart". The new benchmark sets the mode explicitly for both parameters and asserts the effective mode at setup.
- **The old EF rows predate the writer's `journal_mode` check** (the writer reads the journal mode on every write now) and used an interceptor that the new benchmark does not.
- **The old JSONL rows and the two old rotation runs were measured before the JSONL retention, deduplication and sequence fixes.** The control above shows the fixed code is not distinguishable from the old code at the noise level of that afternoon; the old figures were taken on a quieter machine (about 73 per cent idle in three of the four runs) and are not reproduced on this one.
- **Three statements in the earlier version of this page were wrong.** It said 203 files were created over 6.0 million appends "in each run": run 3 of that set recorded 12,058,626 appends and 405 files (runs 1, 2 and 4 recorded 6,029,314 and 203). It said the rotation gap was "no larger than the spread between the two scenario runs (454 ns)": the gap between the scenario means (2.13 and 2.58 µs) and the plain-append mean of about 2.0 µs was 0.1 to 0.6 µs, and the spread was 0.45 µs, so the largest gap was larger than the spread. And it presented the rotation scenario's balance line as a check: it is the writer's own counters.

## Limits of these measurements

- **One machine, one virtual machine, a busy host.** Results will move on other hardware and under other load.
- **Two harnesses differ, and so do repeated runs.** For the same operation the scenario program reported 140.6 ns (count-bound) and 112.3 ns (byte-bound) against BenchmarkDotNet's 151.3 ns and 135.4 ns in this run: 7 per cent lower and 17 per cent lower, as a fraction of the BenchmarkDotNet figure. Against the earlier run of the same code (108.2 ns and 106.6 ns) the spread is larger. The scenarios run once per case. Quote a range.
- **One run per scenario cell, no repetition.** The contention figures are single 3-second samples. Latency percentiles, GC pause times, peak and settled resident memory were not measured. The design asks for them at host level, which does not exist yet.
- **A short BenchmarkDotNet job.** One launch, 15 iterations, no outlier tuning.
- **Steady state versus cold.** The append rows exclude the first pass. The first pass is measured in isolation, with a wider error because each iteration is short.
- **One event shape.** The size pass is linear in fields and bytes. Maximum-size events were not benchmarked.
- **No comparison between writers.** The memory writer was measured on 23 December and the JSONL and EF Core writers on 24 December, under different machine states and doing different work per call. No writer is called faster than another, and no alternative implementation was measured. The only comparison made on the JSONL and EF side is between two journal modes of one writer, and between two builds of one writer, each alternated on the same machine.
- **JSONL and EF Core.** One event shape, one thread, one virtual disk, one SQLite library, five short BenchmarkDotNet runs and six scenario runs on a shared machine that was 26 to 56 per cent idle (heavier than the first 24 December runs), no per-write percentiles, no durability cost for the JSONL writer (it never calls `fsync`), no Windows, no PostgreSQL and no other file system. The two controls (HEAD against the fixed code, and the reversed journal-mode order) are three runs each. The EF figures are for a factory that builds its options once.

## Native AOT and trimming evidence

The publish checks behind [Trimming and Native AOT](compatibility-and-versioning.md#trimming-and-native-aot) were run by hand on 24 December 2026 and are kept, with their command lines, versions and outputs, in `aot-lite-native.txt`, `aot-lite-trimmed.txt`, `aot-lite-framework-dependent.txt`, `aot-lite-rooted.txt`, `aot-ef-strict.txt` and `aot-ef-warnings-allowed.txt`. The check of the migration helper, run on 26 December 2026, is in `aot-migration-helper.txt`. They were observed once, on this machine; they are not timing measurements.

## Repeating the measurements

```text
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- --filter '*AppendBenchmarks*' '*FirstPassBenchmarks*' --artifacts artifacts/bdn
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- retained
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- contended 3
AUDITING_BENCH_DIRECTORY=<a directory on a real disk> dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- --filter '*JsonlWriterBenchmarks*' '*EfWriterBenchmarks*' --artifacts artifacts/bdn
AUDITING_BENCH_DIRECTORY=<a directory on a real disk> dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- jsonl-rotation 200000
```

`--artifacts artifacts/bdn` keeps BenchmarkDotNet's output under the git-ignored `artifacts/` folder. The first three commands are the memory writer's measurements; the last two are the JSONL and EF Core ones, and they need a scratch directory on a real disk (they use the system temporary directory when the variable is not set, which is often a RAM file system; the rotation scenario prints whether the variable was set). Close other heavy work first and record the machine load (`uptime`, and `vmstat 5` during the run), and run them one at a time: never beside a build or the tests. The EF benchmark asserts the effective journal mode and `synchronous` at setup and fails if they are not what its parameter names. Make no contended performance claim from a virtual machine. See [Testing and measurement](agents/testing-and-measurement.md).
