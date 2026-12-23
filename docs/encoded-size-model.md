# Encoded-size model

The memory writer enforces its byte limits on one number per event: the **canonical encoded size**. This page defines it exactly so a later JSONL writer can produce the same record and the same number.

## Definition

The canonical encoded size of an event is the length in bytes of this text in UTF-8:

- one compact JSON object: no whitespace outside strings, `{` first and `}` last;
- **no trailing newline** (a JSONL writer adds `\n` itself, one byte, and accounts for it separately);
- members in the fixed order below, separated by `,`;
- optional members **omitted** when absent, `None`, `Unspecified`, `false` or an empty list;
- strings in double quotes, **never escaped**, because validation guarantees that no value contains `"`, `\` or a control character, and every non-ASCII character is emitted as raw UTF-8;
- integers in plain decimal: no sign, no leading zeros, no exponent.

`GetCanonicalEncodedSize()` computes the length in one pass without building the text, so it allocates nothing. The test suite compares it with an independent encoder that builds the actual text, over hand-written cases and 2,000 random events with multibyte values, and it also parses that text with `System.Text.Json` to confirm that it is valid JSON whose values round-trip unescaped.

In code, ask the event:

```csharp
// sample: encoded-size
public static int EncodedSizeOf(Web3AuditEvent entry)
{
    // Canonical UTF-8 bytes of the compact JSON record. One pass, nothing is serialised. Not managed memory.
    return entry.GetCanonicalEncodedSize();
}
```

## Members, in order

| Order | Key | Present when | Value |
| --- | --- | --- | --- |
| 1 | `v` | always | `1`, the schema version, as a number. |
| 2 | `kind` | always | `"verification"`, `"decision"` or `"outcome"`. |
| 3 | `scope` | always | The string. |
| 4 | `producer` | always | The string. |
| 5 | `eventId` | always | The string. |
| 6 | `operationId` | always | The string. |
| 7 | `item` | always | `ItemOrdinal` as a decimal number. |
| 8 | `attemptId` | always | The string. |
| 9 | `observedAt` | always | UTC Unix time in whole milliseconds, as a decimal number. |
| 10 | `parentEventId` | not null | The string. |
| 11 | `disposition` | not `None` | `"allow"`, `"deny"`, `"review"`, `"unknown"` or `"notRun"`. |
| 12 | `comparison` | not `None` | `"match"`, `"mismatch"`, `"notRequested"` or `"incomplete"`. |
| 13 | `withheld` | `true` | The literal `true`. |
| 14 | `outcome` | not `None` | `"notDispatched"`, `"succeeded"`, `"failed"` or `"unknown"`. |
| 15 | `expectationLink` | not `Unspecified` | `"linked"`, `"missing"`, `"suppliedIncomplete"` or `"optionalAbsent"`. |
| 16 | `requestRef` | not null | The string. |
| 17 | `expectationRef` | not null | The string. |
| 18 | `policyRef` | not null | The string. |
| 19 | `factsRef` | not null | The string. |
| 20 | `engineRef` | not null | The string. |
| 21 | `packRef` | not null | The string. |
| 22 | `findings` | not empty | Array of strings, in the order supplied. |
| 23 | `gaps` | not empty | Array of strings, in the order supplied. |
| 24 | `evidence` | not empty | Array of strings, in the order supplied. |

## The arithmetic

Each member costs `key length + 4` bytes of punctuation (`,"key":`) plus its value. The first member has no leading comma and the two braces add two bytes, so the object adds one byte overall:

```text
size = 1
     + sum over present members of ( key length + 4 + value bytes )

value bytes  string       2 (quotes) + UTF-8 bytes of the string
             number       decimal digit count
             true         4
             array        2 (brackets) + (count - 1) commas + sum of ( 2 + UTF-8 bytes of each element )
```

The enum names above count as strings: `"allow"` is 7 bytes.

## Worked examples

### The smallest valid event

A verification with one-character identifiers, time zero and nothing optional:

```text
{"v":1,"kind":"verification","scope":"s","producer":"p","eventId":"e","operationId":"o","item":0,"attemptId":"a","observedAt":0}
```

That is 128 bytes.

### A small decision

```text
{"v":1,"kind":"decision","scope":"tenant-a","producer":"security","eventId":"evt-1","operationId":"op-1","item":0,"attemptId":"att-1","observedAt":1798021815123,"disposition":"allow","comparison":"match","findings":["TX-01"]}
```

That is 225 bytes. `observedAt` is 13 digits, `"findings":["TX-01"]` is 20 bytes.

### Multibyte values

The size counts UTF-8 bytes, never characters. Starting from the smallest event (128 bytes) and replacing the scope `s`:

| Scope | Characters | UTF-8 bytes | Event size |
| --- | ---: | ---: | ---: |
| `cafe` | 4 | 4 | 131 |
| `café` (precomposed é, two bytes) | 4 | 5 | 132 |
| `日本` (three bytes each) | 2 | 6 | 133 |
| `𝒜` (U+1D49C, four bytes, two UTF-16 units) | 1 (2 UTF-16 units) | 4 | 131 |

The same rule sets the identifier limit: 64 UTF-8 bytes. Thirty-two `é` are 64 bytes and are accepted; thirty-three are 66 bytes and rejected.

### The largest valid event

The largest valid event is a decision with every optional field present at its limit: twelve 64-byte identifiers made of four-byte characters, `int.MaxValue` as the item, the largest representable time, sixteen 48-character finding codes, sixteen 48-character gap codes and eight 64-byte evidence references. It is **3,332 bytes**. The default per-event limit is 4,096, so with the defaults every valid event fits. A smaller configured limit can reject valid events with `EventTooLarge`.

## Encoded size is not managed memory

The model measures an encoding. It is an accounting figure that the writer can compute cheaply, enforce exactly and compare with a future JSONL file. It does not predict the .NET heap:

- The writer retains the immutable `Web3AuditEvent` object, not an encoded array. Each event costs an object header and fields, one string object per distinct string (header, length and UTF-16 characters, two bytes per character), and three small list structures.
- Strings that several events share (for example one `Scope` literal) are held once. Strings built per request are held once per event.
- UTF-16 doubles the bytes of ASCII text but a four-byte UTF-8 character is also two UTF-16 units, so the ratio varies with content.
- The writer adds a queue slot and a hash-set entry for each retained event.

In the sustained-eviction run recorded in [Performance](performance.md) the managed heap held about 483 to 516 bytes per retained event against 562 encoded bytes, but that figure depends on how many strings the events share. Treat the encoded limit as a bound on evidence volume, and size your process memory budget separately. Resident set size is larger again: it includes the runtime, the garbage collector's reserved space and everything else in the process.

## Changing the model

The model is part of the contract. If a field, a name or a rule changes, the size of an existing event changes, retained totals change, and any file written by a matching JSONL writer changes. Change `AuditEncodedSize`, the independent encoder in the tests, this page and the schema version together. See [Change checklist](agents/change-checklist.md).
