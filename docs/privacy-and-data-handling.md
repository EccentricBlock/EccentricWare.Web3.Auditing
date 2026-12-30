# Privacy and data handling

The package accepts owned, bounded, allowlisted data and nothing else. Validation runs when a `Web3AuditEvent` is constructed, before any writer sees it. A value that fails validation is never stored.

**The sensitive-input checks are a typo guard and a backstop, not a security control.** The allowlist limits what can be typed, but one event can still carry arbitrary alphanumeric data in up to 20 identifiers and references of up to 64 UTF-8 bytes each and up to 32 codes of up to 48 characters each. Treat the host as responsible for what goes into an event.

## What an event can hold

- **Identity:** identifiers (scope, producer, event, operation, attempt, parent).
- **Classifications:** enums (kind, disposition, comparison, observed outcome, expectation link).
- **Findings and gaps:** short ASCII codes.
- **References:** identifiers naming independently retained evidence, policy, facts, engine and pack revisions.
- **Time:** one UTC timestamp in whole milliseconds.

Every string is an identifier or a code. There is no free-text field. The exact rules and limits are in the [event reference](event-reference.md).

## What an event cannot hold

| Excluded | How it is kept out |
| --- | --- |
| Arbitrary payloads, dictionaries, property bags | No such member exists. |
| Free text and diagnostic strings | No such member exists. A host's own diagnostics belong in its logging, not in an event. |
| Raw requests, JSON bodies | Braces, quotes, commas and whitespace are rejected. |
| Exception text and stack traces | No such member exists, and whitespace and most punctuation are rejected. |
| URLs | The allowlist rejects `/`, `?`, `=`, `&`, `#` and `%`, so a URL with a path, query or `//` cannot be stored. This is a heuristic, not a URL parser: a bare host name (`example.test`) or a value such as `https:example.test` passes, because it is only letters, digits, `.` and `:`. |
| Borrowed memory (`Span`, `Memory`, `ReadOnlySequence`, rented buffers) | The constructor takes spans only for the code lists and copies them before validating. No member of the event can refer to caller memory. |
| A client JSON-RPC ID as the key | No such member exists. |
| Control characters, bidirectional overrides, zero-width characters | Rejected by the allowlist. So are the four Hangul fillers (`U+115F`, `U+1160`, `U+3164`, `U+FFA0`), which are letters but blank in most fonts ([identifiers](event-reference.md#identifiers); 0.1.0 accepts them). |
| Secrets, keys, signatures, raw signed bytes | Partly caught by the backstop below. Not stored by design, but not guaranteed to be detected. |

## The sensitive-input backstop

Two checks run on identifiers and references, and the first also on codes.

1. **Long hexadecimal runs** (identifiers, references and codes). Forty or more hex digits are rejected, with or without `0x`. A single separator (`-`, `:`, `.` or `_`) between hex digits does not break a run and is not counted. This catches an address (40 digits), a SHA-1 (40), a 32-byte hash or private key (64) and a signature (128 to 130), including when they are split by dashes. It also rejects a 40-digit decimal run. Thirty-nine digits pass, however they are split. A GUID has 32 digits, so it passes in either form. To refer to a hash see [Referencing content hashes](event-reference.md#referencing-content-hashes).
2. **Credential markers** (identifiers and references only, **not codes**). Case-insensitive substrings are rejected: `password`, `passwd`, `secret`, `apikey`, `api_key`, `api-key`, `bearer`, `authorization`, `mnemonic`, `privatekey`, `private_key`, `private-key`, `seedphrase`, `seed_phrase` and `seed-phrase`. Codes are exempt because findings such as `SEED_PHRASE_REQUESTED` or `BEARER_TOKEN_IN_PARAMS` are legitimate and come from a controlled vocabulary. Identifiers such as `secretary`, `passwordless` or `authorization-v2` are false positives and are rejected.

What the backstop does **not** catch: base58, base64, JWT-shaped or other encoded secrets, AWS key IDs, secrets split by more than one separator or by other characters, separator or lookalike evasions of the markers (`p4ssword`), and anything shorter than 40 hex digits. It is not a classifier. Use it as a guard against mistakes, never as redaction. The host decides what goes into an event and should put references there, not data.

Rejection messages name the parameter and the rule. They never echo the rejected value, so a secret that reaches a constructor does not reach an exception message or a log.

## The JSONL file

The [JSONL writer](jsonl-writer.md) writes the canonical record of each event, which is exactly the allowlisted data above and nothing else: identity, enums, codes, references and one timestamp. It adds no field, no host name and no process information. A file therefore holds whatever the host put into its events, and the host is responsible for it.

- **Access.** On Unix a file the writer creates has mode `0600` and a directory it creates `0700`. An existing directory is left as it is, so a world-readable directory stays so, except that from version 0.2.0 one that others may write to is refused, and one that its group may write to is refused unless `AllowGroupWritableDirectory` is set ([permissions](jsonl-writer.md#permissions), with what is not checked). The message of an exception that the constructor throws for a permission failure [holds the full path](jsonl-writer.md#what-a-refusal-says). On Windows the files inherit the directory's access control list and nothing is changed. Restrict the directory yourself where it matters.
- **Not encrypted, not signed.** Anyone who can read the directory can read the evidence and anyone who can write to it can change a file. There is no tamper evidence.
- **Retention is by expiry and quota.** Closed files older than `MaxFileAge`, and the oldest closed files beyond `MaxTotalBytes`, are deleted at a rotation. Deletion is counted and not silent. It is not secure erasure: the writer only deletes the files.
- **Duplicates.** The same event can appear twice in the files. A reader collapses them by scope and event ID.
- **Do not put personal data in identifiers**, for the same reason as above: the files keep them until they expire.

## The EF Core table

The [EF Core writer](ef-writer.md) and `StageWeb3Audit` store the same allowlisted data in the table `web3_audit_events`, one row per event: the identity columns, the kind, disposition and outcome names, the time in epoch milliseconds, the withheld flag, the fingerprint, the schema version and one `record` column that holds the canonical record, which repeats the references and codes. Nothing is added: no host name, no process information, no exception text. A row therefore holds whatever the host put into its event, and the host is responsible for it.

- **Access, encryption and retention belong to the database and the host.** This package grants nothing, encrypts nothing, deletes nothing and signs nothing. Anyone who can update the table can change evidence. Restrict who can read, update and delete the table; consider an append-only role for the writer.
- **Reads are scoped by the host.** [The reader](reads.md#scope-isolation) returns rows of the one scope it is asked for, compared byte for byte, but it authorises no one: derive the scope from the authenticated principal, never from request input. A host's own queries need the same care, and a comparison that does not depend on the column's collation.
- **Stored text is untrusted.** Whoever can update the table chooses what a row holds. A validated read checks a row against its record; a row read otherwise is checked only in the columns the query filtered on. Do not log or render its values as if they were checked.
- **A page of rows holds pooled memory.** It is cleared when the page is disposed; a span kept beyond that can show another read's data ([lifetime](reads.md#a-page-of-rows-and-its-lifetime)).
- **The record column repeats the other columns**, so a redaction or deletion has to cover both.
- **Do not put personal data in identifiers**, for the same reason as above: the rows keep them until the host deletes them.

## The log mirror

[`LogMirrorAuditWriter`](logging.md) hands events to your logging pipeline, at the level of content you choose. The default, `Outcome`, carries no scope, identifier, code, reference, fingerprint or record. `Keys` adds the scope and identifiers and `Full` adds the whole event.

- **The log pipeline has its own access control, retention and backups.** `Keys` and `Full` copy the tenant identity and identifiers out of the table's or the directory's controls into it, and identifiers can carry personal data. Route the category `EccentricWare.Web3.Auditing.Mirror` where the people who may see that data can read it, and keep it no longer than you may.
- **The package cannot delete or redact a log entry.** A deletion request reaches the pipeline through your own means.
- **The content checks are a typo guard, not a security control** ([above](#the-sensitive-input-backstop)). What the host put into an event is what a `Full` entry holds.

The [warnings of the writers and the reader](logging.md#warnings-from-the-writers-and-the-reader) are a different thing: they carry nothing of an event, a request or a row, and no exception message.

## Retention and your responsibilities

- Events in the memory writer live in process memory until evicted or until the process ends. The memory writer does not encrypt, expire or redact.
- Choose the scope from trusted host authorisation. The package does not authenticate anyone.
- Restrict who can read a writer's snapshot: `GetRetainedEvents()` returns everything it holds.
- Keep references opaque. A reference such as `req:0001` should resolve in a system that has its own access control and retention rules.
- **Do not put personal data in identifiers.** Letters of many scripts are accepted, so a person's name fits.
- The JSONL writer applies a storage quota, expiry and Unix file modes ([above](#the-jsonl-file)). The EF Core writer applies none: retention, access and deletion rights belong to the database and the host ([above](#the-ef-core-table)). Append-only corrections, restricted update and delete rights and separate retention authority are not provided here. See [Deferred features](deferred-and-compatibility.md).
