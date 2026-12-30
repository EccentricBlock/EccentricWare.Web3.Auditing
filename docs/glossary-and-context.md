# Glossary and context

The user documentation is self-contained. The design documents behind this package are internal to the maintainers and are not linked here; wherever a rule from them matters, the rule is stated in the page that needs it.

## Context

- **The verification design:** an internal architecture decision review for verification and auditing in Chaindall. It defines the shared audit contract this package implements.
- **Chaindall:** the host application that authenticates callers, selects a scope, decides policy, withholds or dispatches actions, and writes audit events.
- **Security** (`EccentricWare.Web3.Security`): a separate package that evaluates a bounded request against trusted facts and policy. It will project its results into audit events. This package does not depend on it.
- **RPC** (`EccentricWare.Web3.RPC`): a separate JSON-RPC 2.0 request codec package with an event sink. The host adapts its sink. This package does not depend on it.
- **DataTypes** (`EccentricWare.Web3.DataTypes`): a separate package of EVM data types. This package does not depend on it.
- **Package family:** this package is the shared contract. The JSONL writer, the EF Core writer and the log mirror are in it. The Security projection is later work ([Deferred features](deferred-and-compatibility.md)).

## Terms

- **Host:** the application that uses this package (for example Chaindall). It owns scope, routes, policy selection, the withhold decision and the audit requirement.
- **Scope:** the trusted tenant or account boundary the host chose. Part of the audit key.
- **Event ID:** the host-minted identifier of one audit event. With the scope it is the audit key.
- **Operation:** the workflow an event belongs to (`OperationId`). **Item ordinal:** the position of an item within it. **Attempt:** one try of the operation (`AttemptId`).
- **Event kinds:** verification (what was compared), decision (what policy said, and whether the action was withheld) and outcome (what was observed after a planned action).
- **Evidence reference:** an identifier that points to independently retained evidence (a captured request, a facts snapshot). It is a pointer, not the data.
- **Finding code, gap code:** short ASCII codes for what was found and for what evidence was missing.
- **Withheld:** the host did not let the action proceed. A denied or incomplete decision should be withheld by the host (the type does not enforce it: a `Deny` with `ActionWithheld` false constructs, and means a shadow or inspection route). A decision that was allowed can still be withheld, for example when durable evidence is required and unavailable.
- **Writer:** an `IAuditWriter`: something that takes an event and returns a receipt.
- **Log mirror (`LogMirrorAuditWriter`):** the writer that hands each event to `ILogger`. A copy for diagnostics, never evidence. See [Logging](logging.md).
- **Receipt:** the writer's answer for one append: a status, a reason, the writer's identity and a copy of the event's identity and fingerprint.
- **COMMITTED, ACCEPTED, FAILED, UNKNOWN:** the four receipt statuses. COMMITTED: committed by an authoritative writer that had checked the settings that make a commit durable or, where it makes no check, took the host's assertion (`AssertDurableCommit`). ACCEPTED: stored or handed on, but not verified durable (a volatile or best-effort destination, a durable writer that could not verify, or the log mirror, whose ACCEPTED does not mean stored). FAILED: this append stored nothing. UNKNOWN: ambiguous. See [Concepts](concepts.md#receipts).
- **Writer identity (`WriterId`):** the string a writer stamps on its receipts. `IAuditWriter.WriterId` exposes it (default `null`). A host compares it with the identity it configured. It is a claim, not authentication.
- **Durability level (`AuditWriterDurability`):** what a writer says it can promise. Only `Durable` may return COMMITTED. The four levels are defined in [durable evidence](durable-evidence.md#choosing-and-checking-the-authoritative-writer).
- **Default interface member:** a member of an interface that has a body, so an older implementer that does not write it still compiles. `WriterId` and `Durability` are two. They are reachable only through an interface reference.
- **Saturated, StorageUnavailable:** two receipt reasons, both with FAILED: the writer was at its admission limit, or the storage could not be used, and in both cases nothing was stored. See [errors and outcomes](errors-and-outcomes.md#which-reasons-each-status-allows).
- **Authoritative writer:** the one writer instance, with a configured identity, that a route trusts for durable evidence.
- **Canonical record, encoded size, content fingerprint:** see the [encoded-size model](encoded-size-model.md).
- **Eviction:** the memory writer dropping its oldest retained events to stay within its bounds. It is counted in the statistics.
- **JSONL, line:** JSON Lines: one JSON object per line. The [JSONL writer](jsonl-writer.md) writes one canonical record plus `\n` per event.
- **Recent-key window:** the bounded set of keys the JSONL writer remembers to recognise a retry, read back from the newest files at a restart. Outside it the files can hold the same event twice.
- **Rotation, quota, expiry:** the JSONL writer starting a new file when the current one is full, then deleting old files by age and then oldest first to stay within the storage quota. Done at a rotation, never by a timer, and counted.
- **Incomplete tail:** a file whose last line has no newline, left by a write that failed part way. The writer never repairs it and a reader skips it.
- **Degraded:** the JSONL writer's sticky flag that it found or caused damage to its files. See [JSONL writer](jsonl-writer.md#degraded).
- **EF Core writer (`EfAuditWriter<TContext>`):** the writer that stores each event as one row of `web3_audit_events` through a host-supplied `IDbContextFactory<TContext>`. It reports `Durable` and returns COMMITTED only when its durability checks pass or, where it makes none, on the host's assertion. See [EF Core writer](ef-writer.md).
- **Staging (`StageWeb3Audit`):** tracking an audit row on the host's own context so that the host's `SaveChanges` stores it. It has no receipt and is not independent evidence.
- **Resolution read:** the one read of the stored record, on a fresh context with its own timeout, that the EF Core writer makes after a save fails or reports no row written, to turn an uncertain save into a duplicate retry, a conflict or UNKNOWN.
- **Reader (`EfAuditReader<TContext>`):** reads the EF table for one scope at a time. A read is not a receipt. See [Reading the audit table](reads.md).
- **Rows and validated events:** the two results of a read: the columns without the record, checked only where the query filtered, or `Web3AuditEvent` objects rebuilt from the record and compared with every column.
- **Page and cursor:** the items one read returns, and the opaque text that asks for the next ones. A walk over pages is not a snapshot.
- **Default (writer):** the recommended starting point in the documentation: the JSONL writer. The package registers or selects no writer for you.
- **Durability verification:** the EF Core writer's check, on every write, of the settings that make a successful save durable: for SQLite, `PRAGMA synchronous` FULL or EXTRA on its own connection, a journal mode of `delete`, `truncate`, `persist` or `wal` (with a `delete` journal only EXTRA) and a file database that holds the audit table as its main database; for PostgreSQL with `StrictDurabilityCheck`, `synchronous_commit` other than `off` with `fsync` and `full_page_writes` on, read in the saving transaction; for another provider, and PostgreSQL without that option, there is no check, only the host's `AssertDurableCommit`. It cannot check the file system or the disk's write cache.
- **BestEffortPersistent:** the durability level of the JSONL writer, defined in [durable evidence](durable-evidence.md#choosing-and-checking-the-authoritative-writer).
