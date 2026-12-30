# Performance

These are measurements of this implementation on one machine. They are not a promise, a requirement or a comparison with anything else. Append cost is measured apart from event construction. The raw output is kept in [performance-data](performance-data/environment.txt): `environment.txt`, `append-benchmarks-bdn.*`, `first-pass-benchmarks-bdn.*`, `retained-scenario.txt` and `contended-scenario.txt` for the memory writer (23 December 2026); `writers-rerun-environment.txt`, `writers-rerun-bdn-run*.txt` (with matching `jsonl-writer-rerun-bdn-run*.csv` and `ef-writer-rerun-bdn-run*.csv`), `jsonl-rotation-rerun-run*.txt` and `writers-rerun-controls.txt` for the JSONL and EF Core writers (24 December 2026, the current figures for the JSONL writer); `ef-writer-final-schema-bdn-run*.txt` for the EF Core writer on SQLite and `read-path-*.txt` for [reads and the EF write on PostgreSQL](#reads-and-the-ef-write-on-postgresql) (27 December 2026, and `read-path-logger-*.txt` for [reads with a logger](#reads-with-a-logger), 29 December 2026); `jsonl-open-file-check.txt` for [the JSONL open file check](#the-jsonl-open-file-check) and `jsonl-start.txt` for [constructing the JSONL writer](#constructing-the-jsonl-writer) (30 December 2026); `aot-*.txt` for the Native AOT and trimming checks (24 to 28 December 2026, see [Native AOT and trimming evidence](#native-aot-and-trimming-evidence)); and the superseded first 24 December files, `writers-environment.txt`, `writers-bdn-run*.txt`, `jsonl-writer-bdn-run*.csv`, `ef-writer-bdn-run*.csv` and `jsonl-rotation-scenario-run*.txt` ([why](#superseded-measurements)).

The sections up to [the JSONL and EF Core writers](#the-jsonl-and-ef-core-writers) measure the **memory writer**, on 23 December 2026. That section covers the other two writers, on 24 December 2026, under its own environment.

**Which raw files hold iteration lines.** The files for the JSONL and EF Core writers (`writers-rerun-bdn-run*.txt`) keep every `WorkloadActual` iteration line, BenchmarkDotNet's warnings and its outlier hints, as [Testing and measurement](agents/testing-and-measurement.md) asks. The two memory-writer BenchmarkDotNet files, `append-benchmarks-bdn.txt` and `first-pass-benchmarks-bdn.txt`, hold only the summary table: they have **no** iteration lines, no warning text and no outlier hints, because the console log of those runs was not kept. The scenario files (`retained-scenario.txt`, `contended-scenario.txt` and the rotation files) are the scenario programs' own output and have no iteration lines by nature. A statement below about what BenchmarkDotNet printed for the memory writer therefore cannot be checked against the kept files.

## Allocation since `ValueTask`

`IAuditWriter.WriteAsync` now returns `ValueTask<AuditReceipt>`, so a writer that answers synchronously allocates no task. Allocation was measured again on 25 December 2026. **These are the latest full set of allocation figures.** They were not measured again as a set for 0.2.0; what 0.2.0 was measured to change in a write on SQLite is under [the table lookup](#the-sqlite-table-lookup). The allocation columns further down that say "before `ValueTask`" are superseded and kept as recorded.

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
| SQLite | `Microsoft.EntityFrameworkCore.Sqlite` 10.0.15 with its bundled native library (SQLitePCLRaw 2.1.13). The SQLite library version was not recorded. A file database, connection pooling on (the default), `synchronous` FULL (the default) and a journal mode set explicitly to `delete` (SQLite's rollback journal) or `wal`. Setup read `journal_mode` and `synchronous` back on a connection from the measured factory and would have failed the run on any other values; each raw file shows the lines `// EF setup: effective journal_mode=delete, synchronous=2` and `... journal_mode=wal, synchronous=2`. |
| Load | **Not quiet, and not quiet in a way that changes between runs.** About 30 minutes were spent waiting for the machine to quiet down (load average 14 to 31 and CPU idle 13 to 39 per cent for most of it, from other users' processes that are not part of this work and were not stopped). The runs started when the load had begun to fall (load average 5 at the start), and it rose again from the second run on. During the five BenchmarkDotNet runs the one-minute load average at the start and end of each run was 4.9 to 5.8, 6.1 to 13.5, 12.4 to 10.5, 14.5 to 11.6 and 11.3 to 14.3, and the mean CPU idle was 56, 26, 49, 41 and 41 per cent (`vmstat` every 5 seconds, 16 virtual CPUs; I/O wait 1 to 2 per cent). This is heavier than the 73 per cent idle of the first 24 December runs. The per-run loads are in the table headings below and in `writers-rerun-environment.txt`. No build or test of this work ran beside any run. |
| What is **outside** the measured call | Event construction and the first size and fingerprint pass. Events are built, and their size and fingerprint computed, in setup (once for the JSONL pool of 1,024 events, and before every iteration for the EF writer, whose every stored event needs a new key). The 562-byte representative decision from above is the event. |
| What is **inside** the measured call | Everything the writer does for one `WriteAsync` and waiting for its completed result: admission, the lock, **the writer's own byte encoding of the record**, and the I/O. For the EF writer also a context from the factory, the connection, **the three PRAGMA reads that verified durability when this was measured** (`synchronous`, `journal_mode`, `database_list`; the third is now [the table lookup](#the-sqlite-table-lookup)), the insert and its commit. For the JSONL writer the **rotation and the deletion of old files are inside the mean**, at about one rotation per 30,000 appends (the tally lines show 6,029,314 appends and 203 files created, one file per 29,700 appends). One thread, no contention. |
| Factory shape | The EF benchmark's `IDbContextFactory` builds its `DbContextOptions` **once**, as `AddDbContextFactory` would. The documented sample builds the options on every call instead, so the EF figures belong to the built-once shape and not to building options per call. The runs recorded here added no connection interceptor: `synchronous` was the SQLite default in both journal modes. The benchmark now adds one for `delete`, which sets `synchronous=EXTRA`; for `wal` it adds none. The writer verifies the settings on its own connection at every measured write. |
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

### The JSONL open file check

The figures above were measured without it. From version 0.2.0, on Unix, each write first compares the open file with the one at its name ([A file changed under the writer](jsonl-writer.md#a-file-changed-under-the-writer)): one `stat` of the name and one of the open handle. Measured on 30 December 2026 on the same virtual machine (ext4, SDK 10.0.116, runtime 10.0.16), the same two programs built from commit `957b66f` (without) and from the change (with), alternated without then with in each of three rounds ([raw output](performance-data/jsonl-open-file-check.txt)). The machine was shared and not quiet.

| Round | Load average while it ran; mean CPU idle | Warmed append without (`JsonlWriterBenchmarks` mean, error) | With | `jsonl-rotation` mean without | With |
| --- | --- | --- | --- | ---: | ---: |
| 1 | 5.1 to 8.0; 70 to 78 % | 1.879 µs ± 0.075 | 4.916 µs ± 0.501 | 2,571.8 ns | 5,613.8 ns |
| 2 | 4.1 to 5.2; 67 to 79 % | 1.897 µs ± 0.104 | 4.319 µs ± 0.240 | 2,547.8 ns | 4,985.0 ns |
| 3 | 3.4 to 4.1; 74 to 79 % | 1.729 µs ± 0.049 | 4.470 µs ± 0.115 | 2,303.2 ns | 5,203.9 ns |

- **The check added 2.4 to 3.0 µs to an append** in each pair of runs, of both programs: the append took 2.3 to 2.6 times as long. What two metadata calls cost depends on the kernel, the file system and the machine; no other was measured, and no network file system, where each call can be a round trip.
- **It allocates nothing per write.** The warmed append allocated 81 B in all six runs. The rotation scenario allocated 186.4 to 186.5 B without and 188.5 B with: a `FileInfo` for each new file, about one per 116 appends there.
- No budget for the JSONL writer has been set. The check runs under the writer's lock, so it also lengthens what a waiting write waits for.
- The rotation scenario's second pass, which lists the directory after every write, is in the raw output. No write failed or was refused in any run.

### Constructing the JSONL writer

From version 0.2.0 the constructor reads recent keys back from the newest files ([the window after a restart](jsonl-writer.md#the-window-after-a-restart)). Measured on 30 December 2026 on the same virtual machine (ext4, SDK 10.0.116, runtime 10.0.16) with the `jsonl-start` scenario, built from commit `7f8a0f5` (without) and from the change (with), alternated in each of three rounds ([raw output](performance-data/jsonl-start.txt)). Each figure is the median of 50 constructions in one process (10 for the large window), and the range is over the three rounds. **The files were in the operating system's cache**: what reading them from a disk adds was not measured. Load average 3.9 to 4.7, CPU idle 71 to 82 per cent.

| Directory | Window | Without | With | Allocated without | Allocated with |
| --- | ---: | ---: | ---: | ---: | ---: |
| No audit file | 256 | 0.033 to 0.047 ms | 0.036 to 0.039 ms | 8.5 kB | 8.6 kB |
| One full 16 MiB file of events (563-byte lines) | 256 | 0.069 to 0.083 ms | 1.63 to 1.79 ms | 10 kB | 393 kB |
| Sixteen full 16 MiB files (the default quota) | 256 | 0.19 to 0.27 ms | 2.02 to 2.41 ms | 30 kB | 413 kB |
| One full 16 MiB file, every line read | 100,000 | 0.066 to 0.094 ms | 121 to 196 ms | 10 kB | 36.5 MB |
| One 16 MiB file of NUL bytes | 256 | 0.065 to 0.144 ms | 0.18 to 0.21 ms | 10 kB | 76 kB |
| One 16 MiB file of lines that the event constructor refuses | 256 | 0.069 to 0.103 ms | 35.3 to 36.0 ms | 10 kB | 6.7 MB |

- **With the default options the read adds about 1.6 to 2.2 ms and about 0.4 MB, once**, whatever the number and size of the files: it stops at 256 keys. The first construction in a process also compiles the reading code and took 18 to 21 ms in the case that ran first with events to read.
- **A large window costs in proportion to the lines it reads**: about 4 to 7 µs and 1.2 kB a line here, for the 29,800 lines of one full file.
- **The worst case with the default window is a file of damaged lines of the kind that costs an exception each.** The allowance of 1,048,832 bytes bounds it: about 8,100 such lines, 35 ms.
- No budget for the constructor has been set.

### EF Core writer: one write to a SQLite file with `synchronous=FULL` (class `EfWriterBenchmarks`)

**Measured with one secondary index.** The table has had two since 26 December 2026 ([the schema](ef-writer.md#the-schema)). [The run with both](#the-run-with-both-indexes) found no change in allocation and established none in time.

The verified-durable path: in these runs the writer read `PRAGMA synchronous`, `PRAGMA journal_mode` and `PRAGMA database_list` on its own connection, saved one row and answered COMMITTED (the third read is now [a lookup of the table](#the-sqlite-table-lookup)). **The `delete` figures here were measured with `synchronous=FULL`, under which 0.1.0 answers COMMITTED. From 0.2.0 that write is ACCEPTED**, and a COMMITTED write on a `delete` journal needs `synchronous=EXTRA`, which on Linux adds a directory sync to each commit: no figure for it is recorded here. The benchmark now runs `delete` with `EXTRA`, so a new run is not comparable with these `delete` figures. The benchmark fails at cleanup if any measured receipt is not COMMITTED / `Retained`, and it did not: the tally line in every raw file counts 2,448 writes per journal mode, none other than COMMITTED / `Retained`. One thread, no contention, a table of about 2,400 rows at the end. Allocation is 67.83 to 67.88 KB per write in every row (BenchmarkDotNet's kilobyte of 1,024 bytes), against the JSONL writer's 153 bytes before `ValueTask`; where it goes is [profiled further down](#where-an-ef-write-allocates). One run [since `ValueTask`](#allocation-since-valuetask) read 67.78 KB (`delete`) and 67.77 KB (`wal`).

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
- **The SQLite figure reflects this machine's file system and its `synchronous=FULL` fsync behaviour**: an ext4 volume on a virtual disk, whose host may cache writes. It does not say what the same write costs on another disk, with another SQLite library or journal setting, on Windows, or on any other database. PostgreSQL figures are under [Reads and the EF write on PostgreSQL](#reads-and-the-ef-write-on-postgresql).
- Per-write latency percentiles were not measured: one BenchmarkDotNet iteration is the mean of 128 writes, so its range is a range of means, not of single writes. Concurrent writers (the writer admits one at a time by default) and a table that has grown large were not measured.

#### The SQLite table lookup

From 0.2.0 the third read is one `SELECT` that gives the main database's file only when the audit table is in that database ([the rule](ef-writer.md#when-durability-is-established)), in place of `PRAGMA database_list`. It adds no command: three before the save, as before. Measured on 29 December 2026 on one shared virtual machine with a throwaway harness ([raw output](performance-data/sqlite-table-lookup.txt)):

| | Before | After |
| --- | ---: | ---: |
| Allocation of one COMMITTED write, `wal`, bytes (median) | 69,868 | 70,196 |
| Allocation of one COMMITTED write, `delete` with `EXTRA`, bytes (median of two runs) | 73,649 and 73,773 | 73,977 and 73,977 |
| The third command alone, 1, 100 and 1,000 tables in the database, µs | 2.9, 2.6 and 1.3 | 23.1, 18.5 and 16.2 |

- **About 200 to 330 bytes and 15 to 20 µs more a write**, against writes that take milliseconds here. A whole write was not timed again. A comparison of whole writes with 0.1.0 on 30 December 2026, with `read-path write-profile` on the same kind of machine, found about 310 to 400 bytes more a SQLite write (0.5 to 1.3%) and about 30 bytes more an unpooled PostgreSQL write, with no difference beyond run-to-run variation on a pooled one. Those figures include every 0.2.0 change to the write, not the lookup alone.
- **The time does not grow with the host's schema**, because the lookup is answered by SQLite's own name table. Reading `sqlite_master` instead took 26.7, 27.8 and 69.3 µs.

#### The run with both indexes

The benchmark was run again on 27 December 2026 on the current code and, alternated with it, on commit `b26889e`, the tree before the second index: two sessions of four runs, each in the order current, earlier, earlier, current, at load averages of 9 to 16 (`ef-writer-final-schema-bdn-run1.txt` to `ef-writer-final-schema-bdn-run8.txt`):

| Tree | Rollback journal (`delete`), means of four runs | WAL, means of four runs | Allocated per write |
| --- | --- | --- | --- |
| Current (two indexes) | 5.70 to 7.93 ms, 7.21 on average | 2.62 to 3.48 ms, 3.07 on average | 67.60 to 67.65 KB |
| `b26889e` (one index) | 6.49 to 7.71 ms, 7.14 on average | 2.75 to 3.47 ms, 3.08 on average | 67.57 to 67.62 KB |

- **Allocation did not change**: the two trees are within 0.1 KB of each other, and both read 0.1 to 0.2 KB under the 67.77 to 67.78 KB of 25 December.
- **No difference in time is established.** The averages differ by 0.07 ms or less. In the first session alone both current runs were slower with the rollback journal than both earlier ones; the second session did not repeat it. All sixteen means lie within the ranges of 24 December.

### Superseded measurements

The first 24 December 2026 files are kept as recorded and marked superseded: `writers-environment.txt`, `writers-bdn-run1.txt` to `writers-bdn-run4.txt` (each now starts with a line saying so), `jsonl-writer-bdn-run1.csv` to `jsonl-writer-bdn-run4.csv`, `ef-writer-bdn-run1.csv` to `ef-writer-bdn-run4.csv` and `jsonl-rotation-scenario-run1.txt` and `jsonl-rotation-scenario-run2.txt` (the CSV files are BenchmarkDotNet exports, to which a note cannot be added, so the note is here). Do not quote them. Why:

- **The "rollback-journal" EF rows ran in WAL.** EF Core's `EnsureCreated` leaves a new SQLite file in WAL (the test `AFileCreatedByEnsureCreated_StartsInWalMode_WhichIsOneOfTheSafeModes` pins it), and that benchmark set a mode only for the `wal` parameter. So the old two rows were one journal mode measured twice, which is why they "could not be told apart". The new benchmark sets the mode explicitly for both parameters and asserts the effective mode at setup.
- **The old EF rows predate the writer's `journal_mode` check** (the writer reads the journal mode on every write now) and used an interceptor that the new benchmark does not.
- **The old JSONL rows and the two old rotation runs were measured before the JSONL retention, deduplication and sequence fixes.** The control above shows the fixed code is not distinguishable from the old code at the noise level of that afternoon; the old figures were taken on a quieter machine (about 73 per cent idle in three of the four runs) and are not reproduced on this one.
- **Three statements in the earlier version of this page were wrong.** It said 203 files were created over 6.0 million appends "in each run": run 3 of that set recorded 12,058,626 appends and 405 files (runs 1, 2 and 4 recorded 6,029,314 and 203). It said the rotation gap was "no larger than the spread between the two scenario runs (454 ns)": the gap between the scenario means (2.13 and 2.58 µs) and the plain-append mean of about 2.0 µs was 0.1 to 0.6 µs, and the spread was 0.45 µs, so the largest gap was larger than the spread. And it presented the rotation scenario's balance line as a check: it is the writer's own counters.

## Reads and the EF write on PostgreSQL

The finished read path against the budgets the maintainer [approved](agents/decision-log.md#decided-by-the-maintainer-answers-to-the-proposals-questions) (the [budget table](agents/decision-log.md#proposed-budgets), with the unpooled-factory line [raised to 40 KiB](agents/decision-log.md#decided-by-the-maintainer-the-validated-point-lookup-and-the-unpooled-factory-budget)), measured on 27 December 2026 with [`read-path`](agents/testing-and-measurement.md#measurement): PostgreSQL 18.7 in a container (4 CPUs, 4 GiB, loopback, `fsync`, `full_page_writes` and `synchronous_commit` on, data on ext4), a pooled context factory, the table created by the checked-in script, the representative decision event, on the same shared virtual machine as the rest of this page. The environment is in `read-path-environment.txt`.

**The timings are indicative.** The machine was busy with other projects' work, so the timing phases ran twice, at 15:19 to 16:19 and, a little quieter, at 16:34 to 17:06 UTC (`read-path-load-run*.txt`). During the two runs a median of 8.0 and 5.9 of the 16 CPUs were busy elsewhere (4.9 to 14.2, and 3.5 to 9.5), and latency was measured at one-minute load averages of 5.9 to 27.2 and 5.8 to 19.3, mostly above the 6 the runs waited for. `SELECT 1` through the same path (a context from the factory, its connection, one command), with no library code, took 1.03 ms or more at p50 with one caller even in the quieter run, over the point lookup's 1 ms p50 limit by itself. So a timing inside its limit is called met, and a timing outside it is not called missed: it is **not measurable here**. Allocation and written bytes do not depend on load. For the timing runs the container was pinned to 4 CPUs and the load generator to the other 12.

**This is a virtual machine**, and [testing and measurement](agents/testing-and-measurement.md#measurement) says to make no contended performance claim from one. The two verdicts below that rest on concurrency (p99 of 1,000 rows by operation with 8 callers, and the writer's rate beside 8 readers) are readings of this machine, not claims about a host; the maintainer [confirmed](agents/decision-log.md#measured-against-the-approved-budgets) on 30 December 2026 that neither is relied on until it is repeated on physical hardware, at the budgeted read rate.

| Budget, allocation and bytes written | Limit | Measured | Verdict |
| --- | --- | --- | --- |
| Point lookup | 4 KiB a call | 3.2 KiB | Met |
| By operation or time, up to 50 rows | 6 KiB a call, 2 B a further row | 3.8 to 4.3 KiB, first and continuation pages; no byte more at 50 rows than at 1, median to median; BenchmarkDotNet's mean of one case (first page by operation) is 136 B more, 2.8 B a further row, over | Met |
| By operation or time, 1,000 rows | 8 KiB a call, 2 B a further row | 4.3 to 4.5 KiB; under 0.6 B a further row | Met |
| Validated events | 8 KiB a call, 1.5 KiB a further row | a page of one event 5.0 to 5.5 KiB, each further row 1,105 to 1,107 B (57.9 to 58.5 KiB at 50 rows), so a per-call constant of 4.0 to 4.4 KiB, derived as the one-event page less one row; 4.5 KiB for a point lookup | Met |
| A factory that is not pooled | adds at most 40 KiB | adds 38.4 to 39.1 KiB, median to median; by BenchmarkDotNet's means 38.8 to 40.3 KiB, one case (1,000 rows by operation) over | Met |
| Index write cost above the primary key alone, for [short identifiers](#client-cpu-throughput-cold-reads-and-index-cost) | 500 B of WAL and 300 B of index a row | 457 B of WAL and 274 B of index | Met for that shape |

| Budget, timings | Limit | First run | Second, quieter run | Verdict |
| --- | --- | --- | --- | --- |
| Point lookup, 1 caller: p50, p99 | 1 ms, 5 ms | 1.57 to 1.62; 3.46 to 3.79 (open 4.82 to 4.84) ms | 1.38 to 1.66; 3.64 to 4.86 (open 4.28 to 4.92) ms | p99 met; p50 not measurable here |
| Point lookup, 8 callers | 1.5 ms, 5 ms | 2.41 to 2.45; 6.26 to 6.28 (open 8.21 to 9.93) ms | 2.12 to 2.35; 5.43 to 6.39 (open 5.25 to 8.56) ms | Not measurable here |
| Page of up to 50 rows, 1 caller | 1.5 ms, 8 ms | 1.86 to 2.68; 4.05 to 5.79 (open 5.01 to 7.27) ms | 1.71 to 2.79; 3.77 to 5.91 (open 4.99 to 8.29) ms | p99 by time met; p99 by operation not measurable here (one open-loop case of the second run read 8.29 ms); p50 not measurable here |
| Page of up to 50 rows, 8 callers | 2 ms, 8 ms | 3.14 to 4.31; 7.89 to 10.59 (open: calls refused) ms | 2.90 to 3.87; 7.07 to 8.86 (open 12.98 to 14.49, small scopes refused) ms | Not measurable here |
| Page of 1,000 rows, 1 caller | 3 ms, 10 ms | by operation 3.99; 8.07 (open 9.73); by time 6.65; 11.71 (27.02) ms | by operation 3.50; 7.17 (open 7.37); by time 6.10; 10.27 (12.18) ms | p99 by operation met [for cached pages only](#the-1000-row-pages-by-operation-and-by-time); the rest not measurable here |
| Page of 1,000 rows, 8 callers | 5 ms, 25 ms | by operation 8.99; 20.28 (open 21.93); by time 14.32; 27.33 (refused) ms | by operation 7.77; 17.49 (open 12.58); by time 14.04; 26.90 (101.05) ms | p99 by operation met here [for cached pages only](#the-1000-row-pages-by-operation-and-by-time) (contended, virtual machine); the rest not measurable here |
| Validated events, 50 rows, 1 caller | 5 ms, 20 ms | 2.99 to 4.26; 7.71 to 13.97 (open 10.54 to 16.54) ms | 2.23 to 2.86; 4.71 to 6.05 (open 5.39 to 6.49) ms | Met |
| Client CPU, point lookup and page of up to 50 rows | 700 µs with 1 caller, 300 µs with 8 | 2.77 to 3.80 ms; 0.94 to 1.37 ms | 2.57 to 3.90 ms; 0.93 to 1.39 ms | Not measurable here |
| Client CPU, page of 1,000 rows (by operation, by time: [not comparable](#the-1000-row-pages-by-operation-and-by-time)) | 3 ms with 1 caller, 1.2 ms with 8 | 8.34, 13.53 ms; 3.58, 5.74 ms | 8.06, 12.85 ms; 3.76, 5.76 ms | Not measurable here |
| Reads of 50 rows a second, 8 readers | at least 5,000 | 1,539 to 2,331 | 1,840 to 2,449 | Not measurable here |
| Writer's rate beside 8 readers, against beside 1 | at least half | 0.58 and 0.58 | 0.60 and 0.56 | Met here at under half the budgeted read rate (contended, virtual machine); with the opt-in [strict durability check](#the-postgresql-durability-check) on, 0.54 to 0.61 |

**Allocation** is BenchmarkDotNet's `MemoryDiagnoser` mean, in process (`read-path-allocation.txt`), which counts the whole process. That mean moves by a few hundred bytes a call between cases, more than a budget of 2 B a row, so the per-row and unpooled lines rest also on the median of 400 single calls (`read-path-allocation-floor.txt`). Judge single calls by their median and not their smallest: a read's allocation has levels up to about 1.3 KiB apart, so the smallest of one page size and of another can come from different levels and read as a cost per row that is not there. A whole run of one case, which is one reader, can also sit on the higher level, so a surprising per-row figure needs the phase repeated. The measured call includes the caller's `async` method around the read. A validated row costs about 1.1 KiB: the event and its strings.

**Latency** (`read-path-latency-run*.txt`): 2,000,000 rows, in the workload model's one scope of 1,000,000 and 10,000 scopes of 100, 10,000 calls a scenario. A range spans the hot and small scopes and, for pages, by-operation and by-time queries. In each pair the first figure is the closed-loop p50 and the second the closed-loop p99, both service times. "open" is the p99 of the open loop, which sends 250 and 2,000 calls a second (100 and 500 for 1,000 rows, 250 and 1,000 for validated pages) and counts each latency from the time the call was due; the lower rate is set against the one-caller limit and the higher against the eight-caller limit. At the higher rate some calls were refused as `Saturated`, in most page scenarios of the first run and those of small scopes in the second, the rate being above what the loaded machine served; those percentiles mix refusals in and are not latency figures. `SELECT 1` is stated and not subtracted from any figure, a [departure](agents/decision-log.md#measured-against-the-approved-budgets) from the benchmark protocol.

### Reads with a logger

The figures above are of a reader with no `Logger`. With one whose `Warning` level is enabled, each read is also timed and keeps what it threw, in one small object ([what warnings cost](logging.md#what-warnings-cost)). On 29 December 2026 the two allocation phases were run with and without such a logger, on the tree of commit `27fa416` with the logger cases added to the benchmarks and a logged read made one asynchronous method, on the same shared virtual machine at one-minute load averages of 2 to 5 (`read-path-logger-environment.txt`, `read-path-logger-allocation.txt`, `read-path-logger-allocation-floor-run1.txt` and `read-path-logger-allocation-floor-run2.txt`). The logger takes every level and keeps nothing, so what a real provider allocates for an entry is not in these figures. BenchmarkDotNet's means, one run:

| Read, pooled factory unless said | Limit | Without a logger | With a logger |
| --- | --- | --- | --- |
| Point lookup | 4 KiB a call | 3.5 KiB | 3.5 KiB |
| Validated point lookup | 8 KiB a call | 4.7 KiB | 4.7 KiB |
| By operation or time, 1 and 50 rows | 6 KiB a call, 2 B a further row | 4.0 to 4.5 KiB | 4.1 to 4.5 KiB; under 0.7 B a further row |
| By operation or time, 1,000 rows | 8 KiB a call, 2 B a further row | 4.6 to 4.8 KiB | 4.7 to 4.9 KiB; under 0.8 B a further row |
| Validated events, a page of one | 8 KiB a call | 5.2 to 5.7 KiB | 5.3 to 5.7 KiB |
| Validated events, each further row | 1.5 KiB | 1.1 KiB | 1.1 KiB |
| A factory that is not pooled, every read and size | adds at most 40 KiB | adds 39.0 to 39.3 KiB | adds 39.0 to 39.2 KiB |

In the first run's single calls the median with a logger was 64 B above the one without in 44 of the 46 cases, and 248 B above it in two 1,000-row cases. Without a logger, the ranges of the means of the pooled point lookups, row pages and one-event pages are 0.2 to 0.3 KiB above those of 27 December in the first table; the tree and the session both differ, and the difference was not attributed.

**A point lookup's allocation has more than one level**, and which level a run of calls is on is not the same from one reader to the next. The limit is per call, so the highest level is the one to hold against it. In 40 blocks of 400 point lookups for each setting, each block with a new reader (`read-path-logger-point-blocks.txt`, from a temporary variant of the benchmark that is not in the tree):

| Block median | Without a logger | With a logger |
| --- | --- | --- |
| Lowest level | 2,976 B in 37 blocks | 3,040 B in 38 blocks |
| Between | 3,264 B in 1 block | none |
| Highest level | 3,936 B in 2 blocks | 4,000 B in 2 blocks |

The two highest blocks with a logger had a median of 4,000 B and no call below it, 96 B inside the limit of 4,096 B. Why a block lands on a level was not found. Before a logged read was made one method (commit `e43dbfc`, whose logged path is that of 0.1.0), the same program read 3,336 B in 38 blocks with a logger, and in the other 2 a median of 4,296 B with no call below it, 200 B over the limit (`read-path-logger-point-blocks-before.txt`).

### The 1,000-row pages by operation and by time

In the latency table the page by time costs about 1.7 times the p50 of the page by operation. **That is the harness, not the query.** By-operation pages came only from 20 operations of 5,000 items in the first 100,000 rows of the hot scope, and by-time pages started anywhere in its 1,000,000. A follow-up (`read-path-page-locality.txt`; a temporary program, not in the tree) paired the two queries on the same 1,000 rows, in four rounds with the order alternated, at one-minute load averages of 6.6 to 28.9. Medians of the rounds with one caller; where two figures are given, the first was measured on a copy of the latency phase's database layout and the second on a layout whose 5,000-item operations cover the whole hot scope. Of the single figures, the two for pages drawn from all 1,000,000 rows use the second layout, and the one drawn as the latency phase draws it uses the first:

| Pages drawn from | Query | p50, ms | Client CPU, ms | Server CPU, ms | Heap pages a call not found in shared buffers |
| --- | --- | --- | --- | --- | --- |
| The first 100,000 rows | by operation | 3.53, 3.53 | 7.94, 8.07 | 2.91, 2.93 | 5 |
| The first 100,000 rows | by time, the same rows | 3.35, 3.52 | 8.29, 7.91 | 2.85, 2.93 | 5 |
| All 1,000,000 rows | by operation | 6.59 | 12.67 | 5.90 | 162 |
| All 1,000,000 rows | by time, the same rows | 7.30 | 13.15 | 6.49 | 161 |
| All 1,000,000 rows | by time, as the latency phase draws them | 6.37 | 13.25 | 5.69 | 167 |

- **On the same rows neither query was consistently the slower.** Round by round, the p50 by time over the p50 by operation was 0.52 to 1.84 with one caller and 0.78 to 1.07 with eight: the range includes 1 in every pairing, and the machine's load moved single cells a lot.
- **The library's SQL and decoding are not the cause.** Each statement, as the reader sends it, ran as one scan of its own index, with no sort and the keyset condition in the index condition (the plans are in the file), and in the captured plans of the same rows both touched the same number of buffers.
- **Where the pages come from is the cause.** A page of 1,000 rows lies on about 180 pages of the table, because the hot scope's rows alternate with other scopes' rows. PostgreSQL's shared buffers are 128 MB (the image's default) and the table is 1.4 GiB: a page drawn from the whole scope was mostly copied into them from the operating system's cache (the container read almost nothing from its disk), about doubling server CPU and p50. Client CPU with one caller rose by about 60 per cent with it; how much of that is the client spin-waiting longer was not measured.
- The [proposal](agents/decision-log.md#how-the-figures-were-measured) measured the two queries as equal; its program read one and the same first page of each at every call.

**So the 1,000-row verdicts by operation hold for pages PostgreSQL mostly had in its buffers.** Drawn from the whole scope, by-operation p99 in the follow-up was 10.1 to 20.1 ms with one caller (limit 10) and 28.7 to 46.2 ms with eight (limit 25). The follow-up's cached pages also went over both limits in its most loaded rounds (by operation up to 14.0 ms with one caller and 35.5 ms with eight). Those figures come from fewer calls (3,000 and 4,000 a cell) and mostly a heavier load than the table's, so they are not a miss either: the budget for pages that are not cached is not judged.

### Client CPU, throughput, cold reads and index cost

**Client CPU** is the whole process's CPU time divided by calls. `SELECT 1` alone took 1.97 to 2.31 ms of it with one caller and 0.71 to 0.75 ms with eight, more than the point lookup's limits before any library code runs. A control (`read-path-cpu-control.txt`; a temporary variant of the latency phase on a 400,000-row table, which is not in the tree) found that pinning made no clear difference (within 7 per cent either way), and that stopping idle thread-pool threads from spin-waiting (`DOTNET_ThreadPool_UnfairSemaphoreSpinLimit=0`) cut client CPU by 56 to 68 per cent with one caller and by 43 to 47 per cent with eight, with p50 latency within 11 per cent either way. So more than half of the one-caller figures there went on idle threads spin-waiting, and less than half of the eight-caller ones. **Every read the control ran is still over its CPU limit with spin-wait off** (it did not run the 50-row page by operation): a point lookup 0.90 to 0.97 ms with one caller and 0.48 to 0.52 ms with eight (limits 0.7 and 0.3 ms), a 50-row page by time 1.00 to 1.12 and 0.57 to 0.61 ms, a 1,000-row page by operation 3.6 to 3.7 and 2.1 ms (limits 3 and 1.2 ms), and by time 5.2 and 2.1 ms (the two 1,000-row queries read [differently drawn pages](#the-1000-row-pages-by-operation-and-by-time)). The verdict stays not measurable here: with eight callers `SELECT 1` alone, spin-wait off, still cost 0.36 to 0.38 ms, more than the 0.3 ms limit. That reason does not reach the 1,000-row lines, whose 1.2 ms limit `SELECT 1` is well under: for them the verdict rests on the load of this machine alone, and a quiet one has to settle them. The setting served as a diagnosis and is not advice: what it does to throughput and latency elsewhere was not measured.

**Throughput** (`read-path-throughput-run*.txt`, two rounds of 20-second cells in each run): in the second run 8 readers read 50 rows 2,340 to 2,406 times a second by time and 2,446 to 2,449 by operation in the hot scope, and 1,840 to 1,845 by time in small scopes; the first run read 1,539 to 2,331. `SELECT 1` itself reached 2,473 to 4,078 a second with 8 callers. The writer, one write at a time and ACCEPTED (as the default still does; the opt-in [strict durability check](#the-postgresql-durability-check) about halved its rate here), wrote 384 and 393 events a second alone, 362 and 365 beside one reader, and 219 and 206 beside eight in the second run. Beside the writer, the 8 readers managed 1,844 to 2,320 reads a second over both runs, under half the 5,000 the read budget names, so the writer's share was not tested at the budgeted read rate, and the ratio (0.56 to 0.60) is not far above the half it must keep.

**Cold and warm** (`read-path-cold-run*.txt`, 500 calls, one caller): each read first after PostgreSQL's buffers and the operating system's cache of the data files were dropped, then the same calls again. The p50 cold and warm, over both runs: point lookups 2.4 to 3.3 ms and 1.4 to 1.7 ms; 50-row pages of the hot scope 4.2 to 5.9 ms and 1.4 to 1.9 ms; of a small scope 21 to 27 ms and 2.3 to 3.4 ms, its rows lying on separate pages of the table; 1,000 rows by operation 3.8 to 5.3 ms and 3.6 to 4.5 ms, by time 10.6 to 13.6 ms and 6.2 to 7.7 ms ([drawn differently](#the-1000-row-pages-by-operation-and-by-time), so not a comparison of the two). The first call after the drop took 55 to 108 ms, opening a connection included. No budget covers the cold case, and a cache below the container may have stayed warm.

**Index write cost** is one server-side insert of 500,000 rows with random-looking event IDs, three rounds in alternating order (`read-path-index-cost.txt`). Above the primary key alone, the by-operation index adds 260 B of WAL and 142 B of index a row, the time index 202 B and 132 B, and both together 457 B and 274 B (the proposal measured [458 B and 274 B](agents/decision-log.md#proposed-indexes-and-write-cost)). These are bytes for one bulk insert after a checkpoint, not for single committed writes, whose WAL was not measured.

**The budget of 500 B of WAL and 300 B of index a row is for identifiers of the measured shape.** The indexes hold the scope, the operation ID and the event ID, so their cost follows yours. The rows above had scopes of 3 to 5 characters (`t-0` to `t-999`), event IDs of 36 characters in random order, and operation IDs of 4 to 8 characters (`op-0` upwards, assigned in insert order). With GUID-like identifiers, well inside the 64-byte limit (scopes of 34 characters and operation IDs of 35 in random order; the event IDs unchanged), the same insert cost **704 B of WAL and 393 B of index a row** above the primary key, about 40% and 30% over the budget (`read-path-index-cost-long-ids.txt`, 28 December 2026: a variant of the phase that is not in the tree, with the scope and operation ID made from an MD5 of the same numbers). The difference includes the effect of the random order of the operation IDs as well as of their length; the two were not separated.

### Size per million rows on PostgreSQL

What the table of the checked-in script, with its primary key and both indexes, took on disk in PostgreSQL 18.7, per million rows (`pg_table_size`, which counts the free space and visibility maps and any TOAST, and `pg_indexes_size`):

| Rows | Table | Indexes | Total | Bytes a row: table, indexes | Source |
| --- | ---: | ---: | ---: | ---: | --- |
| Short, mostly increasing event IDs; records of 555 bytes on average | 710 MiB | 146 MiB | 857 MiB | 745, 154 | 2,000,000 rows of the latency phase, copied in time order, then `VACUUM ANALYZE` (`read-path-latency-run*.txt`) |
| Random-looking event IDs of 36 characters; records of 560 bytes | 782 MiB | 344 MiB | 1,126 MiB | 819, 361 | 500,000 rows of the index-cost phase, one server-side insert, not vacuumed, doubled (`read-path-index-cost.txt`) |

The two loads differ in identifiers, insert order and method, and their indexes differ more than twofold in size; of the second row's 361 B of index a row, the primary key is 87 B. Your figures depend on your identifiers and record sizes (a record can be [larger than these](event-reference.md#limits)). WAL retention, replicas and backups are extra, and neither row was measured after a long run of single writes.

### Where an EF write allocates

Bytes a call, the median of five batches of 200 calls, events built beforehand (`read-path-write-profile.txt`). The parts are measured alone on the same database, so their differences are estimates of what each costs inside a write.

| Call | PostgreSQL, pooled | PostgreSQL, not pooled | SQLite, pooled | SQLite, not pooled |
| --- | ---: | ---: | ---: | ---: |
| `EfAuditWriter.WriteAsync` by default | 26,680 | 63,452 | 30,992 | 69,327 |
| `EfAuditWriter.WriteAsync` with the [strict PostgreSQL check](#the-postgresql-durability-check), a later run | 29,400 | 65,853 | 31,016 | 69,207 |
| A context created, a connection opened and closed | 182 | 33,342 | 5,640 | 42,320 |
| A context, and the row staged (built and tracked) | 3,246 | 36,045 | 3,216 | 35,687 |
| A context, the row staged and saved by EF Core | 25,117 | 60,679 | 27,552 | 65,005 |
| A context, and a ready-built row inserted with a plain command | 6,214 | 41,124 | 10,304 | 47,040 |

- **Without context pooling, most of the difference is the context's first use**: opening its connection allocates 33 KB on PostgreSQL. In the runtime's allocation sampling the largest type of an unpooled write is the dictionary entries of EF Core's per-context service cache, 22 per cent (about 14 KB).
- **With pooling, most is EF Core's save**: about 22 KB of 27 KB on PostgreSQL. The writer's own part (the connection, the receipt, its state machines) is about 1.6 KB by default; the strict PostgreSQL check adds about 2.7 KB. The sampled types of a pooled write lead with `String` (24 per cent), `NpgsqlParameter` (11), EF Core's `ColumnModification` (8) and `char[]` (7). The sampled total, 26,975 B a write, agrees with the measured 26,680.
- **SQLite's three durability reads** cost about 2.1 KB of a pooled write, measured when the third was `PRAGMA database_list` ([now the table lookup](#the-sqlite-table-lookup)).
- The proposals that follow from this are in the [decision log](agents/decision-log.md#the-write-path-profile-and-proposals). None is implemented: no approved budget covers a write's allocation.

### The PostgreSQL durability check

With `EfAuditWriterOptions.StrictDurabilityCheck`, added on 27 December 2026 and off by default, a PostgreSQL write is one explicit transaction that reads the server's durability settings before its INSERT ([the check](ef-writer.md#the-postgresql-check)). Without it the write path is the one from before the check. The figures below are from a tree before the check, which stands for the default, and a tree with the check, then always on, which stands for the option on. The two trees were measured with `read-path write-profile` and then `read-path throughput`, old tree then new in each phase, in two sessions on the same server settings and shared virtual machine as above (`read-path-durability-check-environment.txt`). The first session's tree with the check did not yet send the savepoint with its `COMMIT`, which adds no round trip; the second session's did. **The machine was loaded by other work**, so the times and rates are indicative; allocation and round trips do not depend on load. The one-minute load average was 8 to 22 in the first session, and in the second 11 to 29 except in the throughput of the tree before the check, where it reached 43.

| A write on PostgreSQL | Default (before the check), session 1 | With the check, session 1 | Default (before the check), session 2 | With the check, session 2 |
| --- | ---: | ---: | ---: | ---: |
| Round trips to the server | 1 | 3 | 1 | 3 |
| Allocation, pooled factory, bytes (median) | 26,684 | 29,288 | 26,686 | 29,400 |
| Allocation, factory not pooled, bytes (median) | 65,357 | 65,871 | 63,392 | 65,853 |
| Time, pooled, p50, ms | 1.99 | 4.33 | 2.59 | 5.12 |
| Time, pooled, p99, ms | 4.12 | 7.18 | 6.20 | 9.66 |
| Time, not pooled, p50, ms | 2.95 | 5.57 | 6.27 | 6.60 |
| Writes a second, writer alone, two 20-second cells | 405, 430 | 219, 190 | 195, 339 | 215, 208 |
| Writes a second beside 1 reader | 381, 397 | 170, 196 | 322, 372 | 176, 189 |
| Writes a second beside 8 readers | 229, 207 | 104, 105 | 179, 203 | 99, 102 |
| Reads of 50 rows a second, 8 readers beside the writer | 2,457, 2,272 | 2,308, 2,346 | 2,010, 2,212 | 2,264, 2,345 |

With the check a pooled write allocates about 2.7 KB more, in three round trips for one (`BEGIN` with the settings read, the INSERT, `COMMIT`). In the first session, the one whose two halves ran under alike loads, the writer's rate about halved. The writer beside 8 readers kept at least half its rate beside 1 in all eight readings (0.52 to 0.61). SQLite's write is unchanged: 31,016 bytes pooled in both sessions, against 31,024.

**The default path after the check became opt-in** was measured again, with `read-path write-profile`, twice for that tree and twice for the tree before the check, alternating, in one session on 28 December 2026 (`read-path-write-profile-default-run*.txt`, `read-path-write-profile-default-baseline-run*.txt`, `read-path-write-profile-default-environment.txt`). The medians in bytes of one `WriteAsync`, first and second run:

| A write | Default | Before the check |
| --- | ---: | ---: |
| PostgreSQL, pooled factory | 26,454 and 26,496 | 26,601 and 26,593 |
| PostgreSQL, factory not pooled | 65,214 and 65,212 | 64,212 and 65,350 |
| SQLite, pooled factory | 29,960 and 30,768 | 30,880 and 30,880 |
| SQLite, factory not pooled | 69,207 and 69,207 | 69,359 and 69,359 |

Only one default figure is above the one it alternated with (the first run of the unpooled PostgreSQL write, by about 1 KiB), and the tree before the check itself moved by more than that between its two runs. So these runs show no extra allocation on the default path. They cannot show a difference of a few bytes: one tree's own figure moved by up to 1.1 KiB. The compiled async state machines of the writer have two fields that the tree before the check does not: the provider's name in `IsDurableAsync` and the PostgreSQL save object, not created by default, in `WriteAdmittedAsync`. Each is one reference, 8 bytes on this machine, in a write where that method suspends. The times in the raw files are not comparable (the one-minute load average around the timed writes was 7.6 to 14.8 and differed between the runs), and the rates were not measured again. The harness builds the writer with default options, so to measure the option on now, set `StrictDurabilityCheck` in `ReadPath/WriteProfile.cs` and `ReadPath/ReadThroughput.cs`.

The raw output is `read-path-write-profile-before-check-run*.txt`, `read-path-write-profile-with-check-run*.txt`, `read-path-throughput-before-check-run*.txt` and `read-path-throughput-with-check-run*.txt`. The round trips were counted with a temporary TCP proxy that is not in the tree. It also showed five round trips when EF Core's automatic savepoint around the save was left on, which is why the writer turns it off.

Before anything was measured, the maintainer accepted [an estimate of about 1.8 ms a write](agents/decision-log.md#decided-by-the-maintainer-answers-to-the-proposals-questions), taken from the [proposal's figures](agents/decision-log.md#proposed-postgresql-rule-for-committed). Here the pooled p50 rose by 2.3 and 2.5 ms. The proposal used another program at another load, so this shows neither that the cost grew nor that it did not. The measured figure has not been accepted as a budget; the maintainer made the cost [opt-in](agents/decision-log.md#decided-by-the-maintainer-the-postgresql-committed-check-is-opt-in).

## Limits of these measurements

- **One machine, one virtual machine, a busy host.** Results will move on other hardware and under other load.
- **Two harnesses differ, and so do repeated runs.** For the same operation the scenario program reported 140.6 ns (count-bound) and 112.3 ns (byte-bound) against BenchmarkDotNet's 151.3 ns and 135.4 ns in this run: 7 per cent lower and 17 per cent lower, as a fraction of the BenchmarkDotNet figure. Against the earlier run of the same code (108.2 ns and 106.6 ns) the spread is larger. The scenarios run once per case. Quote a range.
- **One run per scenario cell, no repetition.** The contention figures are single 3-second samples. Latency percentiles, GC pause times, peak and settled resident memory were not measured. The design asks for them at host level, which does not exist yet.
- **A short BenchmarkDotNet job.** One launch, 15 iterations, no outlier tuning.
- **Steady state versus cold.** The append rows exclude the first pass. The first pass is measured in isolation, with a wider error because each iteration is short.
- **One event shape.** The size pass is linear in fields and bytes. Maximum-size events were not benchmarked.
- **Reads and PostgreSQL.** One busy virtual machine, a container on loopback (no production network), one event shape, one table size, one PostgreSQL version; 8 callers were the most. The open loop ran at two rates a scenario, and no test holds a timing or a rate (a test holds, for a pooled factory, the per-call budgets up to 50 rows and that a further row allocates no object; the 2 B a row and the 1,000-row budget are measured by the benchmarks only, because on the CI runners rows arrive in pieces and measured 2.8 B a row). Allocation was measured and is held on loopback, where rows arrive all at once: when they reach the reader in pieces a read allocates more, and in a simulation with small, paced pieces the per-row budget and the 1,000-row page budget were exceeded, so over a real network hop the budgets may not be met.
- **No comparison between writers.** The memory writer was measured on 23 December and the JSONL and EF Core writers on 24 December, under different machine states and doing different work per call. No writer is called faster than another, and no alternative implementation was measured. The only comparison made on the JSONL and EF side is between two journal modes of one writer, and between two builds of one writer, each alternated on the same machine.
- **JSONL and EF Core.** One event shape, one thread, one virtual disk, one SQLite library, five short BenchmarkDotNet runs and six scenario runs on a shared machine that was 26 to 56 per cent idle (heavier than the first 24 December runs), no per-write percentiles, no durability cost for the JSONL writer (it never calls `fsync`), no Windows, no PostgreSQL in these runs and no other file system. The two controls (HEAD against the fixed code, and the reversed journal-mode order) are three runs each. The EF figures are for a factory that builds its options once.

## Native AOT and trimming evidence

The publish checks behind [Trimming and Native AOT](compatibility-and-versioning.md#trimming-and-native-aot) were run by hand on 24 December 2026 and are kept, with their command lines, versions and outputs, in `aot-lite-native.txt`, `aot-lite-trimmed.txt`, `aot-lite-framework-dependent.txt`, `aot-lite-rooted.txt`, `aot-ef-strict.txt` and `aot-ef-warnings-allowed.txt`. The later runs are the migration helper (`aot-migration-helper.txt`), the log mirror (`aot-log-mirror.txt`) and the reader (`aot-reads.txt`) on 26 December 2026, the loggers (`aot-diagnostics.txt`) on 27 December, and the strict PostgreSQL check and the finished reads and migrations branch (`aot-strict-check-rooted.txt`, `aot-reads-migrations-final.txt`) on 28 December. Each file says how often its runs were made, on this machine; they are not timing measurements.

## Repeating the measurements

```text
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- --filter '*AppendBenchmarks*' '*FirstPassBenchmarks*' --artifacts artifacts/bdn
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- retained
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- contended 3
AUDITING_BENCH_DIRECTORY=<a directory on a real disk> dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- --filter '*JsonlWriterBenchmarks*' '*EfWriterBenchmarks*' --artifacts artifacts/bdn
AUDITING_BENCH_DIRECTORY=<a directory on a real disk> dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- jsonl-rotation 200000
AUDITING_BENCH_DIRECTORY=<a directory on a real disk> dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- jsonl-start 50
AUDITING_BENCH_DIRECTORY=<a directory on a real disk> dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- read-path <output directory>
```

`--artifacts artifacts/bdn` keeps BenchmarkDotNet's output under the git-ignored `artifacts/` folder. The first three commands are the memory writer's measurements and the last is for reads and the EF write on PostgreSQL, which needs Docker ([what it runs](agents/testing-and-measurement.md#measurement)). The fourth, fifth and sixth are the JSONL and EF Core ones, and they need a scratch directory on a real disk (they use the system temporary directory when the variable is not set, which is often a RAM file system; the rotation scenario prints whether the variable was set). Close other heavy work first and record the machine load (`uptime`, and `vmstat 5` during the run), and run them one at a time: never beside a build or the tests. The EF benchmark asserts the effective journal mode and `synchronous` at setup and fails if they are not what its parameter names. Make no contended performance claim from a virtual machine. See [Testing and measurement](agents/testing-and-measurement.md).
