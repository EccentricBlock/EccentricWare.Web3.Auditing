# Event reference

`Web3AuditEvent` is one immutable, validated record. It is a sealed class with get-only properties. Its constructor validates everything and throws on any violation, so an event that exists is valid. Strings are immutable. The code lists are copied into `ImmutableArray<string>` before they are checked, so nothing a caller does afterwards, or concurrently, can change an event.

## Constructor

Required parameters come first, in this order, and optional parameters follow. Use named arguments. The code lists are `ReadOnlySpan<string>` so the event can never keep the caller's collection: pass an array or a collection expression. For a `List<string>` use `.ToArray()` (or `CollectionsMarshal.AsSpan(list)`).

```text
public Web3AuditEvent(
    Web3AuditEventKind kind,
    string scope,
    string producer,
    string eventId,
    string operationId,
    int itemOrdinal,
    string attemptId,
    DateTimeOffset observedAt,
    string? parentEventId = null,
    AuditDisposition disposition = AuditDisposition.None,
    AuditComparison comparison = AuditComparison.None,
    bool actionWithheld = false,
    AuditObservedOutcome observedOutcome = AuditObservedOutcome.None,
    AuditExpectationLink expectationLink = AuditExpectationLink.Unspecified,
    string? requestReference = null,
    string? expectationReference = null,
    string? policyReference = null,
    string? factsReference = null,
    string? engineReference = null,
    string? packReference = null,
    ReadOnlySpan<string> findingCodes = default,
    ReadOnlySpan<string> gapCodes = default,
    ReadOnlySpan<string> evidenceReferences = default)
```

## Limits

This table is the single source for the event limits. A test compares every row with the constant in code.

| Limit | Value | Constant |
| --- | ---: | --- |
| Identifier or reference, in UTF-8 bytes (not characters) | 64 | `Web3AuditEvent.MaxIdentifierUtf8Bytes` |
| Finding or gap code, in ASCII characters | 48 | `Web3AuditEvent.MaxCodeLength` |
| Finding codes, and gap codes, per event | 16 | `Web3AuditEvent.MaxCodesPerList` |
| Evidence references per event | 8 | `Web3AuditEvent.MaxEvidenceReferences` |
| Schema version | 1 | `Web3AuditEvent.CurrentSchemaVersion` |
| Canonical size of the largest valid event, in bytes | 3,332 | `largest valid event` |

Apart from the largest-event row (a computed figure), every limit is a `public const`, which the compiler copies into consumer assemblies. Changing one is therefore a recompile-required change for every consumer.

## Fields

| Property | Type | Rule |
| --- | --- | --- |
| `SchemaVersion` | `int` | Always `1`. Set by the type. Not a parameter. |
| `Kind` | `Web3AuditEventKind` | Required. `Verification`, `Decision` or `Outcome`. `None` and undefined values are rejected. |
| `Scope` | `string` | Required identifier. The trusted scope, chosen by the host. |
| `Producer` | `string` | Required identifier. The component that produced the event. |
| `EventId` | `string` | Required identifier. Host-minted. With `Scope` it is the audit key. |
| `OperationId` | `string` | Required identifier. The workflow or operation. |
| `ItemOrdinal` | `int` | Required. Zero or more. Position of the item in the operation. |
| `AttemptId` | `string` | Required identifier. The attempt of the operation. |
| `ObservedAt` | `DateTimeOffset` | Required. See [Time](#time). |
| `ParentEventId` | `string?` | Required for an `Outcome`, optional for the other kinds. Identifier. Must differ from `EventId`. Only its form is checked: nothing verifies that the parent exists or is retained. |
| `Disposition` | `AuditDisposition` | `None` (the default), `Allow`, `Deny`, `Review`, `Unknown` or `NotRun`. See [the rules by kind](#rules-by-kind). |
| `Comparison` | `AuditComparison` | `None` (the default), `Match`, `Mismatch`, `NotRequested` or `Incomplete`. Only `None` on an outcome. |
| `ActionWithheld` | `bool` | Only a decision can set it. |
| `ObservedOutcome` | `AuditObservedOutcome` | `None` (the default), `NotDispatched`, `Succeeded`, `Failed` or `Unknown`. An outcome requires a value other than `None`; the other kinds allow only `None`. |
| `ExpectationLink` | `AuditExpectationLink` | `Unspecified` (the default), `Linked`, `Missing`, `SuppliedIncomplete` or `OptionalAbsent`. Only `Unspecified` on an outcome. |
| `RequestReference` | `string?` | Identifier. The concrete request evidence. Allowed on every kind. |
| `ExpectationReference`, `PolicyReference`, `FactsReference`, `EngineReference`, `PackReference` | `string?` | Identifiers. Immutable revisions or scoped references to the decision inputs. Not allowed on an outcome. |
| `FindingCodes`, `GapCodes` | `ImmutableArray<string>` | Codes. Never `default`. |
| `EvidenceReferences` | `ImmutableArray<string>` | Identifiers. Never `default`. |

## Identifiers

Every identifier (scope, producer, event ID, operation ID, attempt ID, parent and every reference, and a writer's `WriterId`) must satisfy all of these:

- At least one character and at most 64 UTF-8 bytes. The limit counts bytes. Thirty-two `é` (two bytes each) fit. Thirty-three do not, although 33 is fewer than 64 characters.
- Each character is a Unicode letter (categories Lu, Ll, Lt, Lm, Lo), a decimal digit (Nd) or one of `_`, `-`, `.`, `:`. The first character is a letter or a digit.
- The string is in Unicode Normalization Form C. `U+212B` (angstrom sign) and `U+00C5` are the same letter in two spellings; only the second is accepted. A Hangul syllable is accepted and its conjoining jamo spelling is not. (A decomposed `é`, `e` plus U+0301, is rejected by the combining-mark rule below before normalisation is considered.)
- No control characters, whitespace, format characters (zero-width, bidirectional overrides), symbols, emoji or unpaired surrogates.
- **No combining marks (Mn, Mc).** Scripts that need them, such as Devanagari and Thai, cannot be written. Hebrew, Cyrillic, Greek, CJK, Hangul syllables and Latin with precomposed accents can.
- Letters and digits from different scripts are not compared for lookalikes. A Cyrillic `а` and a Latin `a` give two distinct scopes.
- **None of the four Hangul fillers:** `U+115F` (Hangul choseong filler), `U+1160` (Hangul jungseong filler), `U+3164` (Hangul filler) and `U+FFA0` (halfwidth Hangul filler). Unicode counts them as letters, but they are blank in most fonts, so a scope, producer or reference that held one could show as empty or shortened in a log or on a screen. Other blank-looking characters (the Braille blank `U+2800`, `U+17B4`, `U+180E`) are not letters or digits, so the rule above already rejects them. 0.1.0 accepts the four fillers: see [identifiers stored by 0.1.0](#identifiers-stored-by-010).
- It passes the credential-marker and long-hex checks in [Privacy and data handling](privacy-and-data-handling.md).

Identifiers are compared ordinally. Choose them from a controlled vocabulary: they are meant to be host-minted. Because letters of many scripts are accepted, a person's name could be carried in an identifier. Do not put personal data in identifiers.

Normalisation needs the runtime's globalisation support. Under the .NET "invariant globalization" mode (`DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`) the runtime reports every string as normalised, so the library fails closed: every non-ASCII identifier is rejected. ASCII identifiers always work.

### Identifiers stored by 0.1.0

0.1.0 accepts the four Hangul fillers, so what it stored can hold one. The upgrade rewrites and deletes nothing, and from 0.2.0 such a value is refused wherever it is validated again:

- **Writing.** An event that holds one cannot be built, so it cannot be written or retried. A `WriterId` that holds one makes the writer's constructor, or `new AuditReceipt(...)`, throw `ArgumentException`: choose another identity.
- **Naming it in a read.** A read of the EF Core table whose scope, event ID or operation ID holds one throws `ArgumentException`. So the [reader](reads.md) can read nothing of a scope whose own name holds one.
- **Validated reads.** A page of events that meets a stored row holding one, in any identifier or reference, is refused as `CorruptRecord`, with the sound rows of that page. A walk of events cannot pass the row: choose a time or item range that leaves it out. A sound event left out this way can still be read by its event ID.
- **Row pages.** They do not check which characters a stored identifier holds, so they still return such a row. The exception is a page that has more rows after it and would end on an event ID holding one: no cursor can be made from that ID, so the page is `CorruptRecord`. A cursor that 0.1.0 made on such an ID is `InvalidCursor`.

The rows are not damaged. Read them with 0.1.0, or query the table directly.

## Codes

Finding codes and gap codes are short ASCII strings, not enums, so a newer rule pack can introduce a code without a library change.

- 1 to 48 ASCII characters from `A-Z`, `a-z`, `0-9` and `_`, `-`, `.`, `:`, starting with a letter or digit.
- The long-hex check applies. The credential-marker check does **not** apply to codes, so findings such as `SEED_PHRASE_REQUESTED` or `EIP7702_AUTHORIZATION_PRESENT` are accepted.
- A list with a null element, a duplicate or too many elements is rejected as a whole. Nothing is truncated, deduplicated or dropped, because that would hide a finding. Order is preserved and matters for equality.

### Check states

The verification design tracks each check as TRIGGERED, CLEAR, UNKNOWN or NOT_APPLICABLE. The event has only finding codes and gap codes. The convention below is a recommendation; the Security projection that builds events owns the mapping:

- A check ID in `FindingCodes` means TRIGGERED.
- A check ID in `GapCodes` means UNKNOWN: the evidence was missing or incomplete.
- CLEAR and NOT_APPLICABLE are representable only as explicit codes, for example `TX-01:CLEAR` and `TX-01:NA`. They count against the 16-code limit.
- An absent code means nothing was recorded. **An empty list does not mean CLEAR.**

## Rules by kind

| | Verification | Decision | Outcome |
| --- | --- | --- | --- |
| `Disposition` | `None` or `NotRun` | Required (not `None`) | `None` |
| `Comparison` | Optional | Optional | `None` |
| `ActionWithheld` | `false` | Optional | `false` |
| `ObservedOutcome` | `None` | `None` | Required (not `None`) |
| `ParentEventId` | Optional | Optional | Required |
| `ExpectationLink` | Optional | Optional | `Unspecified` |
| Expectation, policy, facts, engine and pack references | Optional | Optional | Must be absent |
| `RequestReference`, codes, evidence references | Optional | Optional | Optional |

A verification may carry a policy reference (it records what was compared and under which policy revision), but it records no policy decision: its disposition is `None` or `NotRun`.

## What the type validates, and what it leaves to the host

The type validates form and kind shape. It does **not** judge whether a decision is complete or consistent. These are all accepted, and the host and the Security projection own them:

- an `Allow` decision with no references at all, or with a `Mismatch` comparison (there is no second policy engine here);
- a `Deny`, `Review` or `Unknown` decision with `ActionWithheld` false. That means no enforcement (a shadow or inspection route): a `Deny` is a recorded decision, not an action taken;
- a verification with `None` and a verification with `NotRun`, and a decision with `NotRun`. They encode differently, so a writer treats them as different content;
- any `OperationId` and `RequestReference`. `OperationId` is the workflow and `RequestReference` the concrete request, but the type does not check that they are distinct, or that a planned dispatch has both.

Which references and codes a route requires is a host decision. If a route requires them, check before constructing the event.

### The event never omits, it rejects

The verification design allows omitting optional detail only with an explicit omission flag. This type has no such flag: it never omits and never truncates, it rejects. Every valid event fits the 4 KiB default per-event limit (see the largest-event row above), so required identity and reasons always fit a default writer. A smaller configured limit rejects with `EventTooLarge`. The other consequence is that 17 finding codes, or one duplicated code, throws and the whole event is lost. Hosts must cap and de-duplicate codes before construction. A future omission flag would be an additive schema change.

## Time

- `ObservedAt` is normalised to UTC and truncated to whole milliseconds. A non-UTC offset is converted, not rejected.
- A time before 1970-01-01 UTC, including `default(DateTimeOffset)`, is rejected. There is no upper bound below year 9999.
- A `DateTime` of kind `Unspecified` converts to `DateTimeOffset` through .NET's local-time rules. Pass a UTC value.

## Referencing content hashes

This section is the single source for hash references.

A full SHA-256 digest written as 64 hex digits is rejected by the long-hex check, bare, with `0x`, or with a prefix, in every identifier field and every evidence reference. To refer to content by hash use one of these forms. A test accepts each.

| Form | Shape | Notes |
| --- | --- | --- |
| Truncated hex | `sha256:` plus up to 35 hex digits (32, which is 128 bits, is a convenient choice) | The prefix `sha256` contains the hex digits `a256`, and one separator does not break a run, so the prefix counts four digits and 36 digits after it are rejected. |
| base32, no padding | `sha256:` plus 52 characters from `A-Z2-7` | The full digest, 59 characters. A run of 40 hex-valid characters in base32 is astronomically unlikely, not impossible. |
| base64url, no padding | `sha256:` plus 43 characters | The full digest, 50 characters. Keep the prefix: an identifier cannot start with `-` or `_`, and base64url can. |
| Scoped revision identifier | `facts:rev-12` | Resolves in a store you control. Usually the best choice. |

A reference is a pointer, not a proof. If you must carry a full hex digest, store it in an evidence store and reference that record. The threshold is recorded in the [decision log](agents/decision-log.md).

## Equality and immutability

- `Equals` and `GetHashCode` are content equality over every field, including `ObservedAt` to the millisecond and the order of the code lists. `IEquatable<Web3AuditEvent>` is implemented.
- There is no `==` operator. `a == b` on two events is **reference** equality, while `a.Equals(b)` is content equality. A test asserts that no operator exists.
- There are no setters, public fields, `Span` or `Memory` members or dictionaries. The constructor copies the code lists before validating them.
- `ContentFingerprint` and `GetCanonicalEncodedSize()` are computed once, cached and described in the [encoded-size model](encoded-size-model.md).

## Examples

A standalone verification with a gap:

<!-- sample: verification-event -->
```csharp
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
```

A decision followed by its linked outcome:

<!-- sample: decision-and-outcome -->
```csharp
public static (Web3AuditEvent Decision, Web3AuditEvent Outcome) PlannedDispatch()
{
    Web3AuditEvent decision = new(
        Web3AuditEventKind.Decision,
        scope: "tenant-a",
        producer: "chaindall.host",
        eventId: "evt-0002",
        operationId: "op-0002",
        itemOrdinal: 0,
        attemptId: "attempt-1",
        observedAt: DateTimeOffset.UtcNow,
        disposition: AuditDisposition.Allow,
        comparison: AuditComparison.Match,
        expectationLink: AuditExpectationLink.Linked,
        requestReference: "req:0002",
        expectationReference: "order:77",
        policyReference: "policy:pilot-1",
        factsReference: "facts:rev-12");

    // The outcome is its own event, linked to the decision. Never merge the two across a side effect.
    Web3AuditEvent outcome = new(
        Web3AuditEventKind.Outcome,
        scope: "tenant-a",
        producer: "chaindall.host",
        eventId: "evt-0003",
        operationId: "op-0002",
        itemOrdinal: 0,
        attemptId: "attempt-1",
        observedAt: DateTimeOffset.UtcNow,
        parentEventId: decision.EventId,
        observedOutcome: AuditObservedOutcome.Succeeded,
        requestReference: "req:0002");

    return (decision, outcome);
}
```
