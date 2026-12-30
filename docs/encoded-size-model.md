# Encoded-size model and content fingerprint

The writers enforce their per-event byte limits on one number per event, and the memory writer its total byte limit too: the **canonical encoded size**. Each event also has a **content fingerprint** computed from the same bytes. This page defines both exactly, so the JSONL writer, a durable writer in another package or a reader of the files can reproduce them.

## Canonical record

The canonical record of an event is one compact JSON object in UTF-8:

- no whitespace outside strings, `{` first and `}` last, **no trailing newline** (a JSONL writer adds its own `\n` and accounts for that one byte separately);
- members in the fixed order below, separated by `,`;
- optional members **omitted** when absent, `None`, `Unspecified`, `false` or an empty list;
- strings in double quotes and **never escaped**. Every non-ASCII character is written as raw UTF-8. This is valid JSON only because the allowlist excludes every character JSON must escape: `"`, `\` and control characters cannot occur in any value;
- integers in plain decimal: no sign, no leading zeros, no exponent.

The **canonical encoded size** is the byte length of that record. `GetCanonicalEncodedSize()` returns it. It is computed once per event, in the same single pass as the fingerprint, without building the text or allocating, and cached.

### Members, in order

| Order | Key | Present when | Value |
| --- | --- | --- | --- |
| 1 | `v` | always | `1`, the schema version, as a number. |
| 2 | `kind` | always | `"verification"`, `"decision"` or `"outcome"`. |
| 3 to 6 | `scope`, `producer`, `eventId`, `operationId` | always | The string. |
| 7 | `item` | always | `ItemOrdinal` as a decimal number. |
| 8 | `attemptId` | always | The string. |
| 9 | `observedAt` | always | UTC Unix time in whole milliseconds, as a decimal number. |
| 10 | `parentEventId` | not null | The string. |
| 11 | `disposition` | not `None` | `"allow"`, `"deny"`, `"review"`, `"unknown"` or `"notRun"`. |
| 12 | `comparison` | not `None` | `"match"`, `"mismatch"`, `"notRequested"` or `"incomplete"`. |
| 13 | `withheld` | `true` | The literal `true`. |
| 14 | `outcome` | not `None` | `"notDispatched"`, `"succeeded"`, `"failed"` or `"unknown"`. |
| 15 | `expectationLink` | not `Unspecified` | `"linked"`, `"missing"`, `"suppliedIncomplete"` or `"optionalAbsent"`. |
| 16 to 21 | `requestRef`, `expectationRef`, `policyRef`, `factsRef`, `engineRef`, `packRef` | not null | The string. |
| 22 to 24 | `findings`, `gaps`, `evidence` | not empty | Array of strings, in the order supplied. |

### The arithmetic

Each member costs `key length + 4` bytes of punctuation (`,"key":`) plus its value. The first member has no leading comma and the two braces add two bytes, so the object adds one byte overall:

```text
size = 1 + sum over present members of ( key length + 4 + value bytes )

value bytes  string   2 (quotes) + UTF-8 bytes of the string
             number   decimal digit count
             true     4
             array    2 (brackets) + (count - 1) commas + sum of ( 2 + UTF-8 bytes of each element )
```

The enum names above count as strings: `"allow"` is 7 bytes. In code:

<!-- sample: encoded-size -->
```csharp
public static int EncodedSizeOf(Web3AuditEvent entry)
{
    // Canonical UTF-8 bytes of the compact JSON record. One pass, nothing is serialised. Not managed memory.
    return entry.GetCanonicalEncodedSize();
}
```

## Worked examples

### The smallest valid event

A verification with one-character identifiers, time zero and nothing optional is this record, 128 bytes (the minimum per-event limit of a memory writer):

<!-- json-size: 128 -->
```json
{"v":1,"kind":"verification","scope":"s","producer":"p","eventId":"e","operationId":"o","item":0,"attemptId":"a","observedAt":0}
```

### A small decision

<!-- json-size: 225 -->
```json
{"v":1,"kind":"decision","scope":"tenant-a","producer":"security","eventId":"evt-1","operationId":"op-1","item":0,"attemptId":"att-1","observedAt":1798021815123,"disposition":"allow","comparison":"match","findings":["TX-01"]}
```

`observedAt` is 13 digits and `"findings":["TX-01"]` is 20 bytes.

### Multibyte values

The size counts UTF-8 bytes, never characters. Starting from the smallest event (128 bytes) and replacing the scope `s`:

| Scope | Characters | UTF-8 bytes | Event size |
| --- | ---: | ---: | ---: |
| `cafe` | 4 | 4 | 131 |
| `café` (precomposed é, two bytes) | 4 | 5 | 132 |
| `日本` (three bytes each) | 2 | 6 | 133 |
| `𝒜` (U+1D49C, four bytes, two UTF-16 units) | 1 character, 2 UTF-16 units | 4 | 131 |

The same rule sets the identifier limit of 64 UTF-8 bytes (see [Event reference](event-reference.md#limits)).

### The largest valid event

A decision with every optional field at its limit (twelve 64-byte identifiers of four-byte characters, `int.MaxValue` as the item, the latest representable time, sixteen 48-character finding codes, sixteen gap codes and eight evidence references) is the largest event of any kind. Its size is in the limits table of the [event reference](event-reference.md#limits) and is below the default per-event limit, so a default writer admits every valid event.

## Content fingerprint

`ContentFingerprint` is a `ulong`: the **FNV-1a 64-bit** hash of exactly the canonical record bytes, the bytes whose count is the canonical encoded size. FNV-1a is specified in the IETF draft [The FNV Non-Cryptographic Hash Algorithm](https://datatracker.ietf.org/doc/draft-eastlake-fnv/) and on the [authors' page](https://www.isthe.com/chongo/tech/comp/fnv/).

```text
hash = 0xcbf29ce484222325                 (offset basis)
for each byte b of the canonical record:
    hash = hash XOR b
    hash = (hash * 0x100000001b3) mod 2^64   (prime)
```

- It is stable across processes, runtimes, platforms and releases of the same schema version. A durable writer in another package can recompute it from a stored record.
- Equal events (same content in every field) have equal fingerprints. A change to any field changes the canonical record and, apart from collisions, the fingerprint. A test checks every field.
- Known answer: the 225-byte decision record above hashes to `0x3c9fe687046d2e22`. The published FNV-1a vectors `"a"` (`0xaf63dc4c8601ec8c`) and `"foobar"` (`0x85944171f73967e8`) pin the algorithm.
- Receipts carry the fingerprint of the event they are for, so a receipt is not mistaken for a receipt of different content with the same key (a deliberately constructed collision of the 64-bit FNV-1a fingerprint is the one case it cannot exclude).
- **It is a guard against mixing up events and receipts. It is not tamper evidence.** FNV-1a is not a cryptographic hash, and collisions can be constructed.

The size and fingerprint are cached on first use. Two threads that race compute and store identical values, so the race is benign and the event stays observably immutable.

## Writing the record from another library

No built-in `System.Text.Json` encoder reproduces the model for non-ASCII values:

- `JavaScriptEncoder.Default` escapes every non-ASCII character as `\uXXXX`.
- `JavaScriptEncoder.UnsafeRelaxedJsonEscaping` keeps characters in the basic multilingual plane raw but escapes a supplementary-plane character such as U+1D49C as two `\uXXXX` escapes (12 bytes against the model's 4).
- A test confirms both behaviours.

A writer that stores the record must therefore write the canonical form by hand or with a custom encoder, and be tested against the model and this fingerprint, not assumed equal. The JSONL writer does this with the internal `AuditCanonicalEncoder`, and its tests compare every line with an independent encoder and parse it with `System.Text.Json`.

## Encoded size is not managed memory

The model measures an encoding: an accounting figure that a writer can compute cheaply and enforce exactly, and the length of a JSONL line without its newline. It does not predict the .NET heap:

- The memory writer retains the immutable `Web3AuditEvent` object, not an encoded array. Each event costs an object header and fields, one string object per distinct string (UTF-16, two bytes per character), and the code-list arrays.
- Strings that several events share (for example one `Scope` literal) are held once. Strings built per request are held once per event.
- The memory writer also adds a queue slot and a hash-set entry for each retained event.

[Performance](performance.md) compares the two measures in a sustained-eviction run. The result depends on how many strings events share, so size your process memory budget separately. Resident set size is larger again.

## Changing the model

The model and the fingerprint are part of the contract. If a field, a name, the order or an encoding changes, sizes, fingerprints and any file written by a matching writer change. Change the walker in `AuditEncodedSize` (the size pass and the internal encoder the writers use to produce the bytes both run it), the internal parser that reads records back, the independent encoder in the tests, this page and the schema version together. See the [change checklist](agents/change-checklist.md).
