# EccentricWare.Web3.Auditing

Immutable, validated audit events and receipts for EVM verification and decision evidence, with a JSONL file writer, an optional EF Core writer, a bounded in-memory writer and a log mirror. Use it when a host must record what it decided, and must be able to tell, receipt by receipt, how safely that record was kept before it acts.

The package is the shared audit contract that the Chaindall host and the Security library build on. It is a recorder, not a logger and not a security engine: it stores evidence about decisions that other code makes. See [What the package does not do yet](#what-the-package-does-not-do-yet).

## Features

- **One validated event.** `Web3AuditEvent` is immutable and covers verification, decision and linked outcome events. It holds identifiers, enums, short codes and one timestamp, nothing free-form, and refuses anything else at construction.
- **A receipt bound to the exact event.** `AuditReceipt` says COMMITTED, ACCEPTED, FAILED or UNKNOWN. Cancellation, conflicts, oversize events and full or unusable storage come back as receipts, not exceptions.
- **One small writer contract.** `IAuditWriter` has one method, `WriteAsync`, and two members that describe a writer, `WriterId` and `Durability`, so a host can refuse an unsuitable writer when it starts.
- **JSONL file writer, the default.** One canonical record per line, in a directory the writer owns, with rotation, a storage quota and expiry. "Default" means the recommended starting point: the package registers no writer and selects none for you.
- **EF Core writer, optional.** Stores one row per event and is the only writer that can return COMMITTED.
- **Reads of that table.** By event ID, operation or time, for one scope at a time, in pages: rows without the record, or validated events ([Reading the audit table](docs/reads.md)).
- **Bounded memory writer.** Volatile, with counted eviction, for tests and routes that accept losing evidence.
- **Log mirror.** A copy of each event to `ILogger` at a content level you choose, beside the writer that holds the evidence. Never COMMITTED, and its ACCEPTED means only that the logger call returned ([Logging](docs/logging.md)).
- **Warnings, if you give a logger.** The JSONL writer, the EF Core writer and the reader warn about their own trouble, at most once a minute for each condition, with nothing of an event in the entry ([Logging](docs/logging.md#warnings-from-the-writers-and-the-reader)).
- **Honest durability.** A writer claims the weakest level it can keep. Where the writer checks the settings that make a commit durable, only a passing check gives COMMITTED; where it makes no check (PostgreSQL by default, and any provider other than SQLite and PostgreSQL), COMMITTED rests on the host's assertion (`AssertDurableCommit`). Where the EF Core writer checks, it does so at every write. On SQLite: `synchronous` is FULL or EXTRA on its own connection (with a `delete` journal only EXTRA), the journal mode is `delete`, `truncate`, `persist` or `wal`, the database is a file, and the audit table is in that main database (not an attached one, and not shadowed by a `TEMP` table). On PostgreSQL the check is opt-in (`StrictDurabilityCheck`, off by default): `synchronous_commit` is not `off` and `fsync` and `full_page_writes` are on, which says nothing about a replica. It cannot check the file system or the disk cache.

## The writers at a glance

| Writer | `Durability` | May return COMMITTED | Use it when |
| --- | --- | --- | --- |
| `JsonlAuditWriter` | `BestEffortPersistent` | No: ACCEPTED once the line is flushed to the operating system (not `fsync`ed) | You want evidence that outlives the process without a database. Start here. |
| `EfAuditWriter<TContext>` | `Durable` | Yes, when its durability checks pass (SQLite: `synchronous` FULL or EXTRA, with a `delete` journal only EXTRA, a journal mode of `delete`, `truncate`, `persist` or `wal`, a main database that is a file and holds the audit table; PostgreSQL with `StrictDurabilityCheck`: `synchronous_commit` not `off`, `fsync` and `full_page_writes` on; it cannot check the file system or the disk cache), or, where it makes no check (PostgreSQL without that option, another provider), on the host's `AssertDurableCommit` alone; otherwise ACCEPTED | A route must not act without durable evidence. |
| `MemoryAuditWriter` | `Volatile` | No | Tests, local inspection, or a route that accepts losing evidence. |
| `LogMirrorAuditWriter` | `Volatile` | No: ACCEPTED once the logger call returned, which does not mean stored | You also want events in your logs. Never instead of one of the writers above. |

The durability levels and the host gate are explained in [Requiring durable evidence](docs/durable-evidence.md#choosing-and-checking-the-authoritative-writer), which owns that table.

## What the package does not do yet

The EF Core table has [a reader](docs/reads.md); there is no read API for the JSONL files (the JSONL page shows how to read them), no package-owned `DbContext` or migration (the host owns its context and history, and can use the [migration helper or SQL scripts](docs/migrations.md)), no durability check for providers other than SQLite and PostgreSQL (the two the EF Core writer is tested on, PostgreSQL at version 18, where the check is opt-in), no integrity checkpoints or signing and no host integration. The [deferred features](docs/deferred-and-compatibility.md) page lists each one and why. What the package does not guarantee, in one list with its owner pages, is in [Concepts](docs/concepts.md#what-is-not-guaranteed). If you are moving between writers, read [Switching writers](docs/concepts.md#switching-writers) first.

## Install

Install the newest version on nuget.org:

```bash
dotnet add package EccentricWare.Web3.Auditing
```

These pages describe version 0.2.0. If the version you installed is 0.1.0, the first release, read [what 0.2.0 changes](docs/compatibility-and-versioning.md#in-020), and before you upgrade from it, [what a host must do](CHANGELOG.md#what-a-host-must-do). To use the source instead, reference the project from your own project, which you should keep outside this repository so that its build settings do not apply to your code:

```bash
dotnet add reference path/to/EccentricWare.Web3.Auditing/src/EccentricWare.Web3.Auditing/EccentricWare.Web3.Auditing.csproj
```

Requires .NET 10. **The package depends on EF Core.** It has three runtime package dependencies, `Microsoft.EntityFrameworkCore`, `Microsoft.EntityFrameworkCore.Relational` and `Microsoft.Extensions.Logging.Abstractions` (minimum 10.0.15, no upper bound), and they arrive even if you use only the JSONL or memory writer, because this is one package and assembly, the EF Core writer included. Check their versions against your application's. The [EF Core writer page](docs/ef-writer.md#dependencies-and-native-aot) has the details.

## Quick start

Build one event, then write it to a directory of JSONL files.

<!-- sample: verification-event -->
```csharp
using EccentricWare.Web3.Auditing;

namespace MyHost;

public static class AuditExamples
{
    public static Web3AuditEvent StandaloneVerification() => new(
        Web3AuditEventKind.Verification,
        scope: "tenant-a",
        producer: "security.engine",
        eventId: "evt-verify-0001",
        operationId: "op-0001",
        itemOrdinal: 0,
        attemptId: "attempt-1",
        observedAt: DateTimeOffset.UtcNow,
        comparison: AuditComparison.Incomplete,
        expectationLink: AuditExpectationLink.SuppliedIncomplete,
        requestReference: "req:0001",
        findingCodes: ["TX-01"],
        gapCodes: ["PRIOR_ALLOWANCE_MISSING"],
        evidenceReferences: ["evidence:capture-17"]);
}
```

In the same class:

<!-- sample: jsonl-quick-start -->
```csharp
public static async Task<AuditReceipt> RecordToAFileAsync(string directory, Web3AuditEvent decision)
{
    // One writer owns the directory for as long as it lives. A host creates it once, shares it and disposes it when it stops:
    // a second writer on the same directory fails with an IOException.
    using JsonlAuditWriter writer = new(new JsonlAuditWriterOptions { DirectoryPath = directory });

    AuditReceipt receipt = await writer.WriteAsync(decision, CancellationToken.None);

    // ACCEPTED with Retained means the line is in the file and handed to the operating system. It is never COMMITTED, so a
    // route that requires durable evidence cannot use this writer.
    return receipt;
}
```

The receipt is ACCEPTED with reason `Retained`: the line is in the file, but the JSONL writer never says COMMITTED. [Getting started](docs/getting-started.md) builds a decision event, writes it to a JSONL file and reads it back, and the [JSONL writer page](docs/jsonl-writer.md) covers options, file format, rotation and reading the files back. The EF Core writer has its own quick start on the [EF Core writer page](docs/ef-writer.md).

## Key concepts

- **Gate every action on `IsCommittedFor`.** A route that must not act without durable evidence proceeds only when `receipt.IsCommittedFor(authoritativeWriterId, entry)` is true: a COMMITTED receipt, under the writer identity you configured, for exactly this event. ACCEPTED, FAILED, UNKNOWN and a missing receipt all withhold the action. `WriterId` and `Durability` are claims that catch misconfiguration, not proof. Take receipts only from the writer instance you hold. See [Requiring durable evidence](docs/durable-evidence.md) and [Concepts](docs/concepts.md#receipts).
- **Keep the event and retry the same object.** A retry must be the same event. One rebuilt with a fresh `ObservedAt` is different content and comes back as a conflict. The audit key is the scope plus a host-minted event ID, never a client JSON-RPC ID.
- **Invalid events throw; run-time failures of a write are receipts.** The `Web3AuditEvent` constructor rejects any field that breaks a rule. A writer reports what happened to one append through the receipt, but a writer used wrongly still throws: a disposed JSONL writer, or an EF Core write inside a `TransactionScope` or through a context that has a transaction or unsaved changes or is enlisted in a `System.Transactions` transaction. See [Errors and outcomes](docs/errors-and-outcomes.md).
- **Stored data is deliberately thin.** Identifiers pass an allowlist and a backstop that catches long hexadecimal runs and credential-like markers. The backstop is a typo guard, not a security control. Do not put personal data in identifiers. See [Privacy and data handling](docs/privacy-and-data-handling.md).
- **Know each writer's limits.** The memory writer evicts the oldest events at its limits and counts them. The JSONL writer expires old files by age and quota and can hold the same event twice. The EF Core writer needs the host's own context, factory and migrations. Each page states what its writer can and cannot claim.

## Documentation

The [documentation index](docs/README.md) lists every page. The ones you will want first:

| Page | Covers |
| --- | --- |
| [Getting started](docs/getting-started.md) | Install, write a first event and read the receipt |
| [Concepts and delivery semantics](docs/concepts.md) | What each receipt status promises, how receipts bind, whom to trust |
| [Event reference](docs/event-reference.md) | Every field, limit and rule |
| [JSONL writer](docs/jsonl-writer.md) | Options, file format, rotation, quota and expiry, ownership, reading the files |
| [EF Core writer](docs/ef-writer.md) | The schema, staging versus the independent writer, COMMITTED rules, SQLite, dependencies |
| [Migrations](docs/migrations.md) | The helper and SQL scripts for the audit table, PostgreSQL schemas and collation |
| [Reading the audit table](docs/reads.md) | Queries, pages and cursors, limits, outcomes and scope isolation |
| [Logging](docs/logging.md) | The log mirror and the warnings of the writers and the reader |
| [Memory writer](docs/memory-writer.md) | Limits, eviction, retries and counters |
| [Requiring durable evidence](docs/durable-evidence.md) | Building a host gate and checking a writer at start-up |
| [Errors and outcomes](docs/errors-and-outcomes.md) | Every exception and receipt outcome |
| [Troubleshooting](docs/troubleshooting.md) | Why an event was rejected or a write conflicted |
| [Implementing a writer](docs/implementing-a-writer.md) | Writing your own writer against the contract |
| [Package README](src/EccentricWare.Web3.Auditing/README.md) | The short consumer contract |
| [Changelog](CHANGELOG.md) | What each version changes, and what a host must do |
| [Security policy](SECURITY.md) | How to report a vulnerability, and which versions are supported |

## Build and test

Requires the .NET 10 SDK (`global.json` asks for 10.0.100 or a later feature band). Run from the repository root. Warnings are errors.

```bash
dotnet restore EccentricWare.Web3.Auditing.slnx
dotnet build EccentricWare.Web3.Auditing.slnx -c Release --no-incremental
dotnet test EccentricWare.Web3.Auditing.slnx -c Release
```

Run part of the suite with `--filter "FullyQualifiedName~Name"`. The tests use real SQLite files and PostgreSQL in a Docker container for the EF Core writer and reader (without a Docker daemon the PostgreSQL tests are inconclusive, and fail on GitHub Actions) and temporary directories for the JSONL writer. The documentation tests compile and run every C# sample in these pages and check their links.

## Repository layout

| Path | Contents |
| --- | --- |
| `src/EccentricWare.Web3.Auditing` | The library, the only packed project. The EF Core writer is in its `EntityFrameworkCore` folder and namespace. |
| `test/EccentricWare.Web3.Auditing.Tests` | The MSTest suite and the documentation samples. |
| `bench/EccentricWare.Web3.Auditing.Benchmarks` | The BenchmarkDotNet suite behind [Performance](docs/performance.md). |
| `docs/` | User documentation. `docs/agents/` holds the maintainer and agent pages. |

## Status and compatibility

Version 0.2.0, set once in `Directory.Build.props`, targeting `net10.0`. The first release, 0.1.0, was published on 28 December 2026, and nuget.org lists the versions that are published. A CI workflow and a release workflow (NuGet Trusted Publishing) are in `.github/workflows`, written for Linux x64. Both have run on GitHub, and the release workflow published 0.1.0 and 0.2.0. Tagging, publishing, releasing and version numbers are the maintainer's decision. The [changelog](CHANGELOG.md) records what each version changes, and [compatibility and versioning](docs/compatibility-and-versioning.md) has the policy, the dependency facts and the changes in full.

## Contributing

Start with [agent-start-here.md](agent-start-here.md), which covers the design, the commands, the invariants and the documentation map. [AGENTS.md](AGENTS.md) holds the working rules: tests first, evidence over assertion, documentation updated with each change, and the release left to the maintainer.

## Licence

GNU General Public License, version 3 only (GPL-3.0-only). Copyright (C) 2026 EccentricBlock. See [LICENSE](LICENSE).
