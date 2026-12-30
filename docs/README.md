# EccentricWare.Web3.Auditing documentation

Documentation for `EccentricWare.Web3.Auditing`: an immutable, validated audit event, a receipt bound to the exact event, an `IAuditWriter`, a JSONL file writer, an EF Core writer and reader, a bounded in-memory writer and a log mirror writer. The package depends on `Microsoft.EntityFrameworkCore`, `Microsoft.EntityFrameworkCore.Relational` and `Microsoft.Extensions.Logging.Abstractions`. These pages describe version 0.2.0; [what it changes](compatibility-and-versioning.md#in-020) from 0.1.0, the first release, is in one section, and the [changelog](../CHANGELOG.md) says what a host must do. nuget.org lists the versions that are published. To report a vulnerability, see the [security policy](../SECURITY.md).

Naming: prose writes receipt statuses in capitals (COMMITTED, ACCEPTED, FAILED, UNKNOWN) and code uses the enum names (`Committed`, `Accepted`, `Failed`, `Unknown`).

The short consumer contract is the [package README](../src/EccentricWare.Web3.Auditing/README.md). The pages below go deeper. Every page has one job and links to the page that owns a fact instead of repeating it.

## For developers using the package

| Read this | When you want to |
| --- | --- |
| [Getting started](getting-started.md) | Install, write your first event and read the receipt. |
| [Glossary and context](glossary-and-context.md) | Look up a term, or what Chaindall, Security, RPC and "the verification design" are. |
| [Concepts and delivery semantics](concepts.md) | Know what COMMITTED, ACCEPTED, FAILED and UNKNOWN promise, how receipts bind and whom to trust. |
| [Event reference](event-reference.md) | Look up every field, limit and rule, hash references and what the type leaves to the host. |
| [Encoded-size model](encoded-size-model.md) | Reproduce the canonical record, its size and its fingerprint. |
| [JSONL writer](jsonl-writer.md) | Write evidence to files: options, file format, rotation, quota and expiry, ownership, permissions, what ACCEPTED means, and how to read the files. |
| [EF Core writer](ef-writer.md) | Store evidence in a database and obtain COMMITTED receipts: the schema for your migrations, staging versus the independent writer, options, the receipt and durability rules, SQLite, and the dependency and Native AOT position. |
| [Migrations](migrations.md) | Create the audit table with your own EF Core migrations or a SQL script, on SQLite or PostgreSQL, in a chosen schema. |
| [Reading the audit table](reads.md) | Look up events by ID, operation or time: queries, pages and cursors, limits, outcomes, scope isolation and how to run it under load. |
| [Memory writer](memory-writer.md) | Configure limits and understand eviction, retries, conflicts and counters. |
| [Logging](logging.md) | Mirror events to `ILogger` (what ACCEPTED means there, content levels, privacy), turn on the writers' and reader's warnings, and look up event IDs and fields. |
| [Privacy and data handling](privacy-and-data-handling.md) | See what the package refuses to store and what the checks cannot catch. |
| [Errors and outcomes](errors-and-outcomes.md) | Find every exception and receipt outcome and what to do about it. |
| [Troubleshooting](troubleshooting.md) | Answer "why was this rejected" and "why is this a conflict". |
| [Requiring durable evidence](durable-evidence.md) | Build a host gate that withholds an action unless durable evidence exists, and check a writer's durability level at start-up. |
| [Implementing a writer](implementing-a-writer.md) | Write a durable writer or a test double against the contract. |
| [Deferred features](deferred-and-compatibility.md) | See what is out of scope and what is planned. |
| [Compatibility and versioning](compatibility-and-versioning.md) | See release state, dependencies, compatibility, the compatibility policy and planned changes. |
| [Performance](performance.md) | Read the measured costs, with environment and limits. |

## For agents and maintainers

Start with [agent-start-here.md](../agent-start-here.md). The deeper pages are in [docs/agents](agents/):

| Read this | When you want to |
| --- | --- |
| [Architecture and invariants](agents/architecture-and-invariants.md) | Know the design and the one list of invariants that must never break. |
| [Testing and measurement](agents/testing-and-measurement.md) | Run, extend and mutation-check the tests, and repeat the measurements. |
| [Change checklist](agents/change-checklist.md) | Change behaviour safely and update the right documents. |
| [Decision log](agents/decision-log.md) | See which decisions were made and by whom. |
| [Roadmap](agents/roadmap.md) | See planned work, with triggers, owners and definitions of done. |

## What the tests check in these pages

`DocumentationTests` (in several files), `DocSampleTests`, `EfMigrationSampleTests`, `DocumentedLimitTests`, `DocumentedPostgresLimitTests` and `WriterSwitchingTests` check exactly this, and nothing else about the prose.

**Samples and fences**

- Every C# fence (`csharp`, `cs` or `c#`, in any case, with or without trailing words) is preceded by `<!-- sample: name -->` on the line before it and matches a compiled region in `test/EccentricWare.Web3.Auditing.Tests/Documentation/DocSamples.cs`. The migration samples are marked `<!-- migration-sample: name -->` instead and match a region in `EfMigrationSample.cs` beside it, which tests also apply to a database; the migrations page shows every one of them and links both SQL scripts. A using, namespace and class wrapper may be added around the sample, but the sample lines must be unchanged. Every region is used by some page, and the samples are also run (`DocSampleTests`).
- A fence in a language other than `text`, `json`, `bash` or `mermaid` fails the build, so a C# block cannot hide under an unusual spelling (`EveryFence_HasAKnownLanguage_SoNoCSharpBlockEscapesTheSampleCheck`).
- No C# fence renders a `// sample:` marker inside the code (`NoDocument_RendersASampleMarkerInsideACodeBlock`).
- Every `json` fence parses and has the byte size it declares in `<!-- json-size: N -->`.

**Links and structure**

- Every relative link resolves to a file and, where it names one, to a heading. An absolute link into this repository's `blob/main`, or into its files at the tag of the project version (`blob/v<version>`), resolves to a local file and, where it names one, to a heading in it. No link may point into a git-ignored local folder (`deps/`, `docs/specs`, `scratchpad/`), tested on the repository-relative path.
- Every link from the package README into this repository names the tag of the project version (`ThePackageReadmesRepositoryLinks_AllNameTheTagOfTheProjectVersion`), and the changelog has a section for that version (`TheChangelog_HasASectionForTheProjectVersion`).
- Every page under `docs/` is linked from this index (found by glob, except `docs/performance-data/`).
- A fixed set of expected pages exists (`TheExpectedDocumentationSet_Exists`), and the roadmap exists, is linked from the entry document and the decision log and keeps its R-1 item.
- No page contains a local path (a Unix home, user, temporary or mounted path, a tilde path, a Windows drive or user path, a file URL), an attribution or generated-by statement (a co-author trailer, a statement that a tool produced the text, a model or vendor name) or an emoji (`Documents_ContainNoLocalPathsOrAttributionOrEmoji`, with its patterns listed in the test).
- Every backticked name that looks like a test (it starts with a capital and has an underscore, or is 25 characters or more) exists as a name in the code of `src`, `test` or `bench` or in a build file, and a name ending in `...` is the start of one (`EveryTestNameTheDocsMention_ExistsInTheTestSources`). A name that only a string or a comment spells does not count.

**Tables and figures equal to code**

- The limits tables (event reference, memory writer, JSONL writer, EF Core writer, reads, package README) equal the constants in code, in every globalization mode. The largest-event row equals a constructed event (`TheLimitsTables_LargestEventRow_MatchesAConstructedEvent`). The minimum per-event limit that the package README also states in a sentence equals the constant.
- The multibyte size table in the encoded-size model equals the sizes the library computes (`TheMultibyteSizeTable_AsciiRows_MatchTheCode` in every mode, `TheMultibyteSizeTable_NonAsciiRows_MatchTheCode`), and the documented known-answer fingerprint, the 225-byte and 128-byte sizes and the FNV test vectors equal the code.
- The constructor block in the event reference equals the reflected constructor.
- The durability table in [durable evidence](durable-evidence.md#choosing-and-checking-the-authoritative-writer) lists exactly the values of `AuditWriterDurability` and says which may return COMMITTED, and the status and reason matrix in [errors and outcomes](errors-and-outcomes.md#which-reasons-each-status-allows) equals what the `AuditReceipt` constructor accepts (`TheDurabilityTable_ListsExactlyTheEnumValues_AndOnlyDurableMayCommit`, `TheCoherenceMatrix_MatchesTheReceiptConstructor`).
- The JSONL writer page: its settings table lists every option with its type and default, its statistics table lists every statistic, and every status and reason pair in its receipt table is one the `AuditReceipt` constructor accepts and none is COMMITTED (`TheJsonl...` tests in `DocumentationTests`).
- The EF Core writer page: its schema table equals the EF Core model (columns, types, nullability, lengths, key and index), its settings table lists every option with its type and default, its limits table equals the constants, and every status and reason pair in its receipt table is one the `AuditReceipt` constructor accepts (`TheEf...` tests in `DocumentationTests`).
- The [logging page](logging.md): its event table for the log mirror, its settings table and its receipt table equal what the mirror does, and its warnings table lists every warning with its event ID, name, level and fields (`TheMirrorEventTable_ListsEveryLevelsIdNameLevelCategoryAndExactlyTheFieldsItEmits`, `TheMirrorSettingsTable_ListsEveryOptionWithItsTypeAndDefault`, `TheMirrorReceiptTable_ListsEveryOutcomeTheWriterReturns_AndWhetherItEmits`, `TheWarningTable_ListsEveryWarningMessageWithItsIdNameLevelAndFields`).
- The [reads page](reads.md): its limits table equals the constants, its status table lists every `AuditReadStatus` a read can return, its settings table lists every reader option with its default, and its query table names every query of the reader (`TheReadStatusTable_ListsEveryStatusAReadCanReturn`, `TheReadSettingsTable_ListsEveryOptionWithItsDefaultAndBounds`, `TheReadsPage_NamesEveryQueryTheReaderHas_AndNoOther`).
- In every receipt table that has a "Stored by this append?" column, that column agrees with the status and reason: FAILED stores nothing, UNKNOWN maybe, and the rest yes or already stored (`TheStoredColumn_OfEveryReceiptTable_AgreesWithTheStatusAndReason`).
- Every numbered or named pair of SQLite `synchronous` levels in any page is the pair that gives COMMITTED or the pair that gives ACCEPTED when the EF Core writer is run on a file at each level (`TheSynchronousLevelsThePagesName_AreExactlyTheOnesThatGiveCommitted_AndTheOthersGiveAccepted`).
- The EF Core writer page's durability table names exactly the journal modes the writer treats as crash safe (`TheEfDurabilityTable_NamesExactlyTheJournalModesTheWriterTreatsAsCrashSafe`), and exactly the settings and values it treats as durable on PostgreSQL (`TheEfDurabilityTable_NamesExactlyTheSettingsTheWriterTreatsAsDurableOnPostgreSql`).
- The credential markers listed in the privacy page are exactly the ones in code, and each is rejected in an identifier and accepted in a code (`TheCredentialMarkersThePrivacyPageLists_AreTheMarkersInCode_AndEachIsRejectedInAnIdentifierButNotACode`).
- The blank-looking letters that the event reference lists as a known limit are accepted today (`TheBlankLookingLetters_TheEventReferenceNamesAsAKnownLimit_AreStillAccepted`), so a change to the rule also forces the page to change.
- The package README's list of public types names exactly the types the library exports (`ThePackageReadmesPublicTypeList_NamesExactlyTheExportedTypes`), and the counts of identifiers and codes one event can carry in the privacy page are the ones the constructor and the constants give (`ThePrivacyPagesFreeDataCounts_AreTheOnesTheConstructorAndTheConstantsGive`).
- `DocumentedLimitTests` and `DocumentedPostgresLimitTests` run some of the known limits that the writer, reader and migration pages state, against the real writers, reader and migration helper. They do not read the pages.
- The order-of-checks table in [Switching writers](concepts.md#switching-writers) and the rules in [Combining the JSONL and EF Core writers](durable-evidence.md#combining-the-jsonl-and-ef-core-writers) describe behaviour that `WriterSwitchingTests` runs against the real writers; the table text itself is not read by a test. A context with no provider throws `InvalidOperationException` through the returned task, as the errors page says.
- Every raw data file the [performance](performance.md) page names exists in `docs/performance-data/`, and a name with a star matches at least one file (`EveryRawDataFile_ThePerformancePageNames_ExistsInThePerformanceDataFolder`). The figures themselves are not checked.

**Not checked by any test.** Claims in prose; every table other than those named; the "When" and "What the caller should do" columns of the receipt tables (only their status and reason, and their stored column, are checked); the rule texts in the EF and JSONL pages beyond the `synchronous` levels above (for example the journal-mode rule anywhere except the EF Core writer page's durability table, and that a file exactly `MaxFileAge` old is kept); the links to outside sites; spelling; and the numbers in the performance page, which are copied by hand from the raw output in `docs/performance-data/`. A mutation of such a sentence passes the documentation tests. Tests that build a non-ASCII identifier are reported as inconclusive under the .NET "invariant globalization" mode; the ASCII rows of the limits and multibyte tables are still checked there.

Local-only inputs (`docs/specs/`, `deps/`) are git-ignored and not linked here. [agent-start-here.md](../agent-start-here.md) summarises what an agent needs from them.
