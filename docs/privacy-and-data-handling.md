# Privacy and data handling

The package accepts owned, bounded, allowlisted data and nothing else. Validation runs when a `Web3AuditEvent` is constructed, before any writer sees it. A value that fails validation is never stored.

## What an event can hold

| Allowed | Form |
| --- | --- |
| Identity | Identifiers (scope, producer, event, operation, attempt, parent) of at most 64 UTF-8 bytes. |
| Classifications | Enums: kind, disposition, comparison, observed outcome, expectation link. |
| Findings and gaps | Short ASCII codes, at most 16 per list. |
| References | Identifiers naming independently retained evidence, policy, facts, engine and pack revisions. At most 8 evidence references. |
| Time | One UTC timestamp in whole milliseconds. |

Every string is an identifier or a code: letters and digits, plus `_ - . :`. There is no free-text field. See [Event reference](event-reference.md) for the exact rules.

## What an event cannot hold

| Excluded | How it is kept out |
| --- | --- |
| Arbitrary payloads, dictionaries, bags of properties | No such member exists. |
| Free text and diagnostic strings | No such member exists. Diagnostics belong in logging, outside the hot path. |
| URLs | The character allowlist rejects `/`, `?`, `=`, `&`, `#` and `%`, so a full URL with a path, query or `//` cannot be stored. It is a heuristic, not a URL parser: a bare host name (`example.test`) or a `scheme:` value without a slash passes, because it is only letters, digits, `.` and `:`. |
| Raw requests and JSON bodies | Braces, quotes, commas and whitespace are rejected. |
| Exception text and stack traces | No such member exists, and whitespace and punctuation are rejected. |
| Secrets, keys, signatures, raw signed bytes | See the sensitive-looking checks below. Not stored by design. |
| Borrowed memory (`Span`, `Memory`, `ReadOnlySequence`, rented buffers) | The constructor takes spans only for the code lists and copies them. No member of the event can refer to caller memory. |
| A client-supplied JSON-RPC ID as the key | No such member exists. |
| Control characters, bidirectional overrides, zero-width characters | Rejected by the allowlist. |

## Sensitive-looking checks

The character allowlist is the main defence. Two further checks run on every identifier and code as a backstop:

1. **Long hexadecimal runs.** Forty or more consecutive ASCII hex digits are rejected. That covers an address (40 digits), a 32-byte hash or private key (64) and a signature (128 to 130), with or without `0x`. Thirty-nine digits pass. A separator resets the run, so a GUID in `D` form (hyphenated) passes, as does a 32-digit compact GUID.
2. **Credential markers.** Case-insensitive substrings are rejected: `password`, `passwd`, `secret`, `apikey`, `api_key`, `api-key`, `bearer`, `authorization`, `mnemonic`, `privatekey`, `private_key`, `private-key`, `seedphrase`, `seed_phrase` and `seed-phrase`.

The marker list can reject plausible vocabulary. A code such as `AUTHORIZATION_MISSING` or `BEARER_TOKEN_ABSENT` is refused because it contains `authorization` or `bearer`. Pick a different word. Scoping the markers to identifiers only would be a small change, but it would stop codes carrying obvious credential words and was left alone. These are heuristics, not a classifier. They will not recognise every secret and they reject some harmless values (an identifier that contains `secret` for an unrelated reason). Use them as a guard against mistakes, never as redaction. The host decides what goes into an event, and should put references there, not data.

Rejection messages name the parameter and the rule. They never echo the rejected value, so a secret that reaches a constructor does not reach an exception message or a log.

## Referencing content hashes

A full 64-digit hexadecimal digest is rejected by the long-hex-run check, wherever it appears (see the check above). That includes the references an event exists to carry. To refer to content by hash, use:

- a **truncated digest** with fewer than 40 hex digits, for example `sha256:` plus 32 digits;
- the full digest in **base32 or base64url** without padding, with a prefix such as `sha256:` (a bare base64url value can start with `-` or `_`, which identifiers forbid);
- or a **scoped revision identifier** such as `facts:rev-12` that resolves in a store you control.

Each form is accepted in every reference field and in evidence references, and a test covers them. The [event reference](event-reference.md#referencing-content-hashes) lists them with sizes. The decision to reject full hex digests is recorded in the [decision log](agents/decision-log.md) and awaits maintainer confirmation.

## Retention and your responsibilities

- Events live in process memory until evicted or until the process ends. The memory writer does not encrypt, expire or redact.
- Choose the scope from trusted host authorisation. The package does not authenticate anyone.
- Restrict who can read a writer's snapshot: `GetRetainedEvents()` returns everything it holds.
- Keep references opaque. A reference such as `req:0001` should resolve in a system that has its own access control and retention rules.
- A later file or database writer must apply its own storage quota, file permissions and expiry. The v3 design asks for append-only corrections, restricted update and delete rights and separate retention authority. None of that exists in this package yet. See [Deferred features and compatibility](deferred-and-compatibility.md).

## Unicode

Identifiers allow letters and digits of any script so that tenant and component names are not forced into ASCII. The limit is still in UTF-8 bytes. The library does not normalise: `é` as one code point and `e` plus a combining accent are different, and the second is rejected as a combining mark. Mixed-script lookalikes are not detected. If lookalike identifiers matter to you, restrict the vocabulary in the host.
