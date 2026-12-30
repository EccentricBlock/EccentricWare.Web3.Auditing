# Getting started

This page takes you from nothing to one audit event written to a file and one receipt. No keys, network or database are involved. Terms are in the [glossary](glossary-and-context.md).

## Install

Install the newest version on nuget.org:

```text
dotnet add package EccentricWare.Web3.Auditing
```

These pages describe version 0.2.0. If the version you installed is 0.1.0, the first release, read [what 0.2.0 changes](compatibility-and-versioning.md#in-020), and before you upgrade from it, [what a host must do](../CHANGELOG.md#what-a-host-must-do). To use the source, reference the project instead (a project reference to `src/EccentricWare.Web3.Auditing/EccentricWare.Web3.Auditing.csproj`). The package targets `net10.0`. It depends on `Microsoft.EntityFrameworkCore` and `Microsoft.EntityFrameworkCore.Relational` (the EF Core writer's packages) and on `Microsoft.Extensions.Logging.Abstractions`, so a host that uses only the JSONL or memory writer receives them too ([dependencies](ef-writer.md#dependencies-and-native-aot)).

**Keep your own project outside this repository.** A project placed under the repository root inherits its build settings (`Directory.Build.props`, `Directory.Packages.props` and `.editorconfig`): warnings are errors and the analysers are on, so even the quick start below fails to build there: its `await` triggers analyser error CA2007 (consider `ConfigureAwait`). This was checked by building the quick start in a project placed under the repository root. Outside the repository, or with `ConfigureAwait(false)` added where the analyser asks, it builds as shown.

## Write one event

The JSONL writer is the one to start with: it needs no database and keeps the evidence in files after the process exits. The samples below are complete methods. Put them in a static class in your own namespace, with `using EccentricWare.Web3.Auditing;` (the first sample shows the wrapper). They assume implicit usings (`System`, `System.Threading`, `System.Threading.Tasks`, `System.Collections.Generic`), which a default `net10.0` project enables. Without them, add those `using` lines.

<!-- sample: quick-start -->
```csharp
using EccentricWare.Web3.Auditing;

namespace MyHost;

public static class AuditExamples
{
    public static async Task<AuditReceipt> RecordADeniedRequestAsync(string directory)
    {
        // One writer owns the directory for as long as it lives. A host creates it once, shares it and disposes it when it stops:
        // a second writer on the same directory fails with an IOException. This method creates and disposes one only to stay short.
        using JsonlAuditWriter writer = new(new JsonlAuditWriterOptions { DirectoryPath = directory });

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

        // ACCEPTED with Retained: the line is in the file and handed to the operating system. The JSONL writer never says
        // COMMITTED, so a route that requires durable evidence cannot use it.
        return receipt;
    }
}
```

What happens:

1. The `Web3AuditEvent` constructor validates every field. A violation throws and nothing is created ([Event reference](event-reference.md), [Errors and outcomes](errors-and-outcomes.md)). The code lists take arrays or collection expressions; for a `List<string>` use `.ToArray()`.
2. `JsonlAuditWriter` creates the directory if it is missing and takes ownership of it. `WriteAsync` appends one line to a new file, the event's canonical record followed by a newline, and flushes it to the operating system. The returned `ValueTask` is already complete.
3. The receipt says ACCEPTED with reason `Retained`: the line is in the file, handed to the operating system and not `fsync`ed. The JSONL writer never says COMMITTED ([JSONL writer](jsonl-writer.md#receipts)). A receipt has one of four statuses, COMMITTED, ACCEPTED, FAILED or UNKNOWN: [Concepts](concepts.md#receipts) says what each promises and [Errors and outcomes](errors-and-outcomes.md) what to do with each.

## Read it back

The files are plain text, one record per line, so any reader can open them. This sample needs `using System.Text.Json;`. It follows the three rules for reading: skip an incomplete last line, collapse duplicates by scope and event ID, and report a line that does not parse ([Reading the files](jsonl-writer.md#reading-the-files)). It returns the keys and the numbers of the lines it could not use.

<!-- sample: jsonl-read -->
```csharp
public static (List<(string Scope, string EventId)> Keys, List<int> UnreadableLines) ReadAuditKeys(string path)
{
    // Open with sharing: the writer may still hold the file, and on Windows a reader must allow it to.
    using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    using MemoryStream copy = new();
    stream.CopyTo(copy);
    ReadOnlyMemory<byte> bytes = copy.ToArray();

    HashSet<(string, string)> seen = [];
    List<(string Scope, string EventId)> keys = [];
    List<int> unreadable = [];
    int start = 0;
    int lineNumber = 0;
    while (true)
    {
        int length = bytes.Span[start..].IndexOf((byte)'\n');
        if (length < 0)
        {
            // Whatever follows the last newline is an incomplete line, left by a write that failed part way. Skip it.
            break;
        }

        ReadOnlyMemory<byte> text = bytes.Slice(start, length);
        start += length + 1;
        lineNumber++;

        try
        {
            using JsonDocument line = JsonDocument.Parse(text);
            string? scope = line.RootElement.GetProperty("scope").GetString();
            string? eventId = line.RootElement.GetProperty("eventId").GetString();

            // The same event can appear more than once (a retry outside the writer's recent-key window, or after a restart).
            // Collapse by scope and event ID, and keep the first.
            if (scope is null || eventId is null)
            {
                unreadable.Add(lineNumber);
            }
            else if (seen.Add((scope, eventId)))
            {
                keys.Add((scope, eventId));
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            // The writer does not write such a line: something else changed the file. Report it and read on.
            unreadable.Add(lineNumber);
        }
    }

    return (keys, unreadable);
}
```

## Choose limits

`new JsonlAuditWriterOptions { DirectoryPath = directory }` uses the defaults in [JSONL writer: options and limits](jsonl-writer.md#options-and-limits): files of 16 MiB, a 256 MiB quota for the directory and 30 days of retention. Old files are deleted by age and by quota, and every deletion is counted. For tests you can go smaller:

<!-- sample: jsonl-options -->
```csharp
public static JsonlAuditWriter SmallJsonlWriterForATest(string directory) => new(new JsonlAuditWriterOptions
{
    DirectoryPath = directory,
    MaxFileBytes = 1024 * 1024,
    MaxTotalBytes = 8 * 1024 * 1024,
    MaxFileAge = TimeSpan.FromDays(7),
    WriterId = "jsonl:test",
});
```

## When the action needs durable evidence

The JSONL writer is not durable evidence. If a route must not act unless the record is durably committed, use the EF Core writer ([EF Core writer](ef-writer.md)) and decide, in your host, what to do when it cannot be: [Requiring durable evidence](durable-evidence.md).

## In tests: the memory writer

`MemoryAuditWriter` keeps events in process memory and loses them when the process exits or when it evicts the oldest at its limits. It suits unit tests and local inspection. `new MemoryAuditWriter()` uses the defaults in [Memory writer](memory-writer.md#options-and-limits); a smaller one for a test:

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

It answers ACCEPTED (retained) or FAILED for an append, never COMMITTED. Its events and counters can be read back. The following sample also needs `using System.Collections.Immutable;`.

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

## Next

- Record a verification, a decision and a linked outcome: [Event reference](event-reference.md).
- Everything the JSONL writer does, including rotation, ownership and reading the files: [JSONL writer](jsonl-writer.md).
- Decide what your host does when evidence cannot be made durable: [Requiring durable evidence](durable-evidence.md).
- Understand what you lose when the memory writer evicts: [Memory writer](memory-writer.md).
- Something rejected? [Troubleshooting](troubleshooting.md).
