# Performance

These are measurements of this implementation on one machine, taken for the first increment. They are not a promise, a requirement or a comparison with anything else. The verification design asks that each cost be measured separately, so append cost is measured apart from event construction.

## Environment

| Item | Value |
| --- | --- |
| Hardware | Intel Core Ultra 9 185H as a VMware virtual machine with 16 virtual CPUs (`lscpu` reports 4 sockets of 4 cores with 1 thread per core, as the hypervisor presents them; BenchmarkDotNet reports "16 logical and 16 physical cores") and about 50 GB of memory |
| Operating system | Ubuntu 26.04.1 LTS, Linux 7.0.0-56-generic, x64 |
| .NET | SDK 10.0.116, runtime 10.0.16, RyuJIT x86-64-v3, Release build |
| Garbage collector | Concurrent workstation (default, not tuned) |
| Load | The host was not idle. One-minute load average was about 4 to 5 on 16 logical processors for the whole session, from other processes outside this repository. |
| Tool | BenchmarkDotNet 0.15.8 with `MemoryDiagnoser`, plus a small scenario program in the same project |

## What was measured

Events are built once, before timing. Timed operations call `WriteAsync` only and wait on the already-complete task. A pool of 1,024 distinct events cycles through a writer that holds 256 (or about 128 by bytes), so each timed append in the eviction cases evicts exactly one older event. That is sustained eviction at steady state. The representative event is a decision with all decision inputs, two finding codes, one gap code and two evidence references: 562 canonical encoded bytes.

### Append cost and allocation (BenchmarkDotNet)

One launch, 5 warm-up iterations and 15 measured iterations per benchmark. A single iteration ran about two million operations for the fast cases. The error column is the 99.9 per cent confidence half-interval that BenchmarkDotNet reports.

| Operation | Mean | Error | Std dev | Allocated per operation |
| --- | ---: | ---: | ---: | ---: |
| Append, evict one by count (steady state) | 285.7 ns | 8.9 ns | 8.3 ns | 120 B |
| Append, evict by bytes (steady state) | 310.1 ns | 27.6 ns | 25.8 ns | 120 B |
| Identical retry (duplicate, no new record) | 178.5 ns | 18.4 ns | 17.2 ns | 120 B |
| Canonical encoded size only | 119.7 ns | 4.0 ns | 3.6 ns | 0 B |
| Event construction and validation (not part of an append) | 1,886.1 ns | 129.1 ns | 114.5 ns | 432 B |

Reading the numbers:

- An append is cheap next to building the event: about 0.3 microseconds against 1.9 microseconds.
- About 120 ns of an append is the single pass that measures the encoded size. That pass allocates nothing.
- The 120 bytes allocated per append are the `AuditReceipt` (48 B) and the completed `Task<AuditReceipt>` (72 B). Eviction, retention and duplicate detection allocate nothing at steady state. These two objects are the price of the `Task` baseline.
- The construction row is not a pure validation cost. The benchmark builds each event with string interpolation (three identifiers) and fresh code-list arrays, so its 1,886 ns and 432 B include those. Read it as "what building one representative event costs in a caller", not as the cost of the constructor alone.
- The duplicate case reported a possibly multimodal distribution (BenchmarkDotNet warning), so treat its figure as indicative.

### Sustained eviction: retained capacity and heap

The scenario program (`bench/EccentricWare.Web3.Auditing.Benchmarks`, argument `retained`) writes one million events per case through a writer with fixed limits. It first runs 2,000,000 warm-up appends and pauses so the tiered JIT settles. It measures the append loop with prebuilt events and counts allocated bytes on the calling thread. It then repeats with freshly built events, forces collections and reads the managed heap.

Three complete runs:

| Case | Mean per append, three runs | Allocated per append | Retained after one million writes | Evicted |
| --- | --- | ---: | --- | ---: |
| Default limits (4 KiB, 256 events, 1 MiB); the 256-event count binds | 208.9, 212.8, 225.1 ns | 120.0 B | 256 events, 143,872 encoded bytes | 999,744 |
| Byte-bound (limit of 100 events by bytes, count limit 100,000) | 203.8, 201.1, 239.1 ns | 120.0 B | 100 events, 56,200 encoded bytes | 999,900 |

The bounds held exactly, and the loss counters balanced: one million accepted minus the evicted count equalled the retained count in every run.

Managed heap growth after forced collections, with each event built fresh so the writer is the only owner:

| Case | Heap growth | Per retained event | Encoded size per event |
| --- | ---: | ---: | ---: |
| Default limits | 123,792 B | 483 B | 562 B |
| Byte-bound | 51,696 B | 516 B | 562 B |

This shows the gap between the two measures, not a rule. These events share their scope, producer and reference literals, so those strings are held once. Events whose strings are all distinct cost more. Do not derive a heap budget from the encoded limit. See [Encoded-size model](encoded-size-model.md).

Process working set read about 62 to 63 MiB during the scenario. It includes the runtime and the benchmark harness and says nothing about the writer.

## Limits of these measurements

- **One machine, one virtual machine, a busy host.** Results will move on other hardware and under other load. The two append figures in the two tables above came from different harnesses and differ by up to about 40 per cent, mostly noise and tiering, so quote a range, not a point.
- **Single-threaded.** Contention on the writer's lock was not measured. The concurrent tests check correctness under contention, not speed.
- **Latency percentiles, GC pauses, peak and settled resident memory and throughput under load were not measured.** The design asks for them at host level, which does not exist yet.
- **A short BenchmarkDotNet job.** One launch, 15 iterations, no outlier tuning. The confidence intervals are the ones printed above.
- **Prebuilt events and shared strings.** The append figures exclude event construction by design. The heap figure depends on string sharing.
- **One event shape.** Larger events cost more to measure (the size pass is linear in fields and bytes). Smaller ones cost less. Maximum-size events were not benchmarked.
- **No comparison.** There is no baseline, no other writer and no alternative implementation measured. Nothing here shows the design is optimal. The simple single-lock implementation stays unless a measured change improves a bottleneck without weakening evidence.

## Repeating the measurements

```text
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- --filter '*' --artifacts artifacts/bdn
dotnet run -c Release --project bench/EccentricWare.Web3.Auditing.Benchmarks -- retained
```

`--artifacts artifacts/bdn` keeps BenchmarkDotNet's output under the git-ignored `artifacts/` folder instead of the repository root. Close other heavy work first and record the machine load. Make no contended performance claim from a virtual machine. See [Testing and measurement](agents/testing-and-measurement.md).
