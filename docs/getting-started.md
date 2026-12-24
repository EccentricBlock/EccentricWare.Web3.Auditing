# Getting started

This page takes you from nothing to one retained audit event and one receipt. No keys, network or database are involved. Terms are in the [glossary](glossary-and-context.md).

## Install

The package version is 0.1.0, but **it has not been published**. Once it is, add it from nuget.org:

```text
dotnet add package EccentricWare.Web3.Auditing
```

Before a release, reference the project (a project reference to `src/EccentricWare.Web3.Auditing/EccentricWare.Web3.Auditing.csproj`). The package targets `net10.0`. It depends on `Microsoft.EntityFrameworkCore` and `Microsoft.EntityFrameworkCore.Relational` (the EF Core writer's packages), so a host that uses only the memory or JSONL writer receives them too ([dependencies](ef-writer.md#dependencies-and-native-aot)).

**Keep your own project outside this repository.** A project placed under the repository root inherits its `Directory.Build.props`: warnings are errors and the analyzers are on, so even the quick start below fails to build there: its `await` triggers analyser error CA2007 (consider `ConfigureAwait`). This was checked by building the quick start in a project placed under the repository root. Outside the repository, or with `ConfigureAwait(false)` added where the analyser asks, it builds as shown.

## Write one event

The samples below are complete methods. Put them in a static class in your own namespace, with `using EccentricWare.Web3.Auditing;` (the first sample shows the wrapper). They assume implicit usings (`System`, `System.Threading`, `System.Threading.Tasks`, `System.Collections.Generic`), which a default `net10.0` project enables. Without them, add those `using` lines.

<!-- sample: quick-start -->
```csharp
using EccentricWare.Web3.Auditing;

namespace MyHost;

public static class AuditExamples
{
    public static async Task<AuditReceipt> RecordADeniedRequestAsync(MemoryAuditWriter writer)
    {
        // Build the event once and keep it. To retry, send this same object again: an event rebuilt
        // with a fresh timestamp is different content, and the writer rejects it as a conflict.
        Web3AuditEvent decision = new(
            Web3AuditEventKind.Decision,
            scope: "tenant-a",
            producer: "chaindall.host",
            eventId: "evt-0001",
            operationId: "op-0001",
            itemOrdinal: 0,
            attemptId: "attempt-1",
            observedAt: DateTimeOffset.UtcNow,
            disposition: AuditDisposition.Deny,
            comparison: AuditComparison.Mismatch,
            actionWithheld: true,
            requestReference: "req:0001",
            findingCodes: ["AMOUNT_MISMATCH"]);

        AuditReceipt receipt = await writer.WriteAsync(decision, CancellationToken.None);

        // A memory writer answers ACCEPTED (retained) or FAILED for this append, never COMMITTED.
        return receipt;
    }
}
```

What happens:

1. The `Web3AuditEvent` constructor validates every field. A violation throws and nothing is created ([Event reference](event-reference.md), [Errors and outcomes](errors-and-outcomes.md)). The code lists take arrays or collection expressions; for a `List<string>` use `.ToArray()`.
2. `MemoryAuditWriter.WriteAsync` retains the event if it fits. The returned task is already complete.
3. The receipt says ACCEPTED with reason `Retained`: held in volatile memory, not durable ([Concepts](concepts.md)).

## Read it back

The following sample also needs `using System.Collections.Immutable;`.

<!-- sample: inspect -->
```csharp
public static (ImmutableArray<Web3AuditEvent> Events, MemoryAuditWriterStatistics Statistics) Inspect(MemoryAuditWriter writer)
{
    // Both are immutable copies. Events are immutable, so keeping the snapshot is safe.
    ImmutableArray<Web3AuditEvent> retained = writer.GetRetainedEvents();
    MemoryAuditWriterStatistics statistics = writer.GetStatistics();

    // Retained and lost evidence always balance.
    long evicted = statistics.AppendedEvents - statistics.RetainedEvents;
    if (evicted != statistics.EvictedEvents)
    {
        throw new InvalidOperationException("The counters do not balance.");
    }

    return (retained, statistics);
}
```

## Choose limits

`new MemoryAuditWriter()` uses the defaults in [Memory writer](memory-writer.md#options-and-limits). For tests you can go smaller:

<!-- sample: writer-options -->
```csharp
public static MemoryAuditWriter SmallWriterForATest() => new(new MemoryAuditWriterOptions
{
    MaxEventBytes = 1024,
    MaxEvents = 8,
    MaxTotalBytes = 4096,
    WriterId = "memory:test",
});
```

## Next

- Record a verification, a decision and a linked outcome: [Event reference](event-reference.md).
- Decide what your host does when evidence cannot be made durable: [Requiring durable evidence](durable-evidence.md).
- Keep the evidence in files instead of memory: [JSONL writer](jsonl-writer.md). It survives the process, never returns COMMITTED, and its page has a quick start.
- Understand what you lose when the writer evicts: [Memory writer](memory-writer.md).
- Something rejected? [Troubleshooting](troubleshooting.md).
