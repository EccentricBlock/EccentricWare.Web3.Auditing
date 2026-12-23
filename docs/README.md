# EccentricWare.Web3.Auditing documentation

Documentation for `EccentricWare.Web3.Auditing`: an immutable, validated audit event, a compact receipt, an `IAuditWriter` and one bounded in-memory writer. The package has no runtime package dependencies. No version has been released yet, so these pages describe the source in this repository.

The short consumer contract is the package page, [src/EccentricWare.Web3.Auditing/README.md](../src/EccentricWare.Web3.Auditing/README.md). The pages below go deeper. Every C# block here is copied from a tested sample (`test/EccentricWare.Web3.Auditing.Tests/Documentation/DocSamples.cs`) and the test suite fails if a block drifts.

## For developers using the package

| Read this | When you want to |
| --- | --- |
| [Getting started](getting-started.md) | Write your first event and read the receipt. |
| [Concepts and delivery semantics](concepts.md) | Know what COMMITTED, ACCEPTED, FAILED and UNKNOWN promise, and what the memory writer can and cannot claim. |
| [Event reference](event-reference.md) | Look up every `Web3AuditEvent` field, its limits, its allowed characters and which event kinds need it. |
| [Encoded-size model](encoded-size-model.md) | Predict the canonical encoded size of an event, with worked examples including multibyte values. |
| [Memory writer](memory-writer.md) | Configure limits, understand eviction, deduplication, conflicts and the loss counters. |
| [Privacy and data handling](privacy-and-data-handling.md) | See what the package refuses to store and what it leaves to the host. |
| [Errors and outcomes](errors-and-outcomes.md) | Find every exception and receipt outcome and what the caller should do. |
| [Requiring durable evidence](durable-evidence.md) | Build a host gate that withholds an action unless durable evidence exists. |
| [Deferred features and compatibility](deferred-and-compatibility.md) | See what is out of scope, what is planned, and the compatibility rules. |
| [Performance](performance.md) | Read the measured append cost, allocation and retained capacity, with environment and limits. |

## For agents and maintainers

Start with [agent-start-here.md](../agent-start-here.md). It links the deeper material in [docs/agents](agents/):

| Read this | When you want to |
| --- | --- |
| [Architecture and invariants](agents/architecture-and-invariants.md) | Know the design, the rules that must never break and why. |
| [Testing and measurement](agents/testing-and-measurement.md) | Run, extend and mutation-check the tests, and repeat the measurements. |
| [Change checklist](agents/change-checklist.md) | Change behaviour safely and update the right documents. |
| [Decision log](agents/decision-log.md) | See which decisions were made, by whom, and what remains open. |

Local-only inputs (`docs/specs/`, `deps/`) are git-ignored and are not linked from here. [agent-start-here.md](../agent-start-here.md) summarises what an agent needs from them.
