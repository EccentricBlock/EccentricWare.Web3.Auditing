# Event reference

`Web3AuditEvent` is one immutable, validated record. It is a sealed class with get-only properties. Its constructor validates everything and throws on any violation, so an event that exists is valid. Strings are immutable and lists are copied into `ImmutableArray<string>`, so nothing a caller does afterwards can change an event.

## Constructor

Required parameters come first, in this order, and optional parameters follow. Use named arguments.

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

The code lists are `ReadOnlySpan<string>` so the event can never keep the caller's array. They are copied. An array, a collection expression (`["A", "B"]`) and `default` all work.

## Fields

| Property | Type | Required | Rule |
| --- | --- | --- | --- |
| `SchemaVersion` | `int` | Always `1` | Set by the type. Not a parameter. |
| `Kind` | `Web3AuditEventKind` | Yes | `Verification`, `Decision` or `Outcome`. `None` and undefined values are rejected. |
| `Scope` | `string` | Yes | Identifier. The trusted scope, chosen by the host. |
| `Producer` | `string` | Yes | Identifier. The component that produced the event. |
| `EventId` | `string` | Yes | Identifier. Host-minted. With `Scope` it is the audit key. |
| `OperationId` | `string` | Yes | Identifier. The workflow or operation. |
| `ItemOrdinal` | `int` | Yes | Zero or more. Position of the item in the operation. |
| `AttemptId` | `string` | Yes | Identifier. The attempt of the operation. |
| `ObservedAt` | `DateTimeOffset` | Yes | Normalised to UTC and truncated to whole milliseconds. Must not precede 1970-01-01 UTC. `default` is rejected. |
| `ParentEventId` | `string?` | Outcome only | Identifier. The event this one follows, in the same scope. Must differ from `EventId`. Only its form is checked: nothing verifies that the parent exists or is retained. |
| `Disposition` | `AuditDisposition` | Decision | See the kind rules below. |
| `Comparison` | `AuditComparison` | No | `Match`, `Mismatch`, `NotRequested`, `Incomplete`. Not allowed on an outcome. |
| `ActionWithheld` | `bool` | No | Only a decision can set it. |
| `ObservedOutcome` | `AuditObservedOutcome` | Outcome | `NotDispatched`, `Succeeded`, `Failed`, `Unknown`. Only an outcome carries one. |
| `ExpectationLink` | `AuditExpectationLink` | No | `Linked`, `Missing`, `SuppliedIncomplete`, `OptionalAbsent`, or `Unspecified`. Not allowed on an outcome. |
| `RequestReference` | `string?` | No | Identifier. A host-minted reference to the request evidence. Allowed on every kind. |
| `ExpectationReference` | `string?` | No | Identifier. Not allowed on an outcome. |
| `PolicyReference` | `string?` | No | Identifier. An immutable revision or scoped reference. Not allowed on an outcome. |
| `FactsReference` | `string?` | No | Identifier. Not allowed on an outcome. |
| `EngineReference` | `string?` | No | Identifier. Not allowed on an outcome. |
| `PackReference` | `string?` | No | Identifier. Not allowed on an outcome. |
| `FindingCodes` | `ImmutableArray<string>` | No | Up to 16 codes. Never `default`. |
| `GapCodes` | `ImmutableArray<string>` | No | Up to 16 codes. Never `default`. |
| `EvidenceReferences` | `ImmutableArray<string>` | No | Up to 8 identifiers. Never `default`. |

## Identifiers

Every identifier (scope, producer, event ID, operation ID, attempt ID, parent, and every reference) must satisfy all of these:

- At least one character and at most **64 UTF-8 bytes**. The limit counts bytes, not characters. `Web3AuditEvent.MaxIdentifierUtf8Bytes` is 64. Thirty-two `é` (two bytes each) fit. Thirty-three do not, although 33 is fewer than 64 characters.
- Letters and digits of any script (Unicode categories Lu, Ll, Lt, Lm, Lo and Nd), plus the four joiners `_`, `-`, `.` and `:`.
- The first character is a letter or a digit, never a joiner.
- No control characters, whitespace, format characters (zero-width, bidirectional overrides), combining marks, symbols, emoji or unpaired surrogates. A decomposed `é` (`e` plus a combining acute) is rejected: use the precomposed form. The library does not normalise.
- Not sensitive-looking. See [Privacy and data handling](privacy-and-data-handling.md).

Identifiers are compared ordinally. Choose them from a controlled vocabulary: they are meant to be host-minted, not typed by clients.

## Referencing content hashes

The 40-hex-run backstop (see [Privacy and data handling](privacy-and-data-handling.md)) rejects a full SHA-256 digest written as 64 hex digits, bare, with `0x` or with a prefix. It does so in every identifier field and every evidence reference: `RequestReference`, `ExpectationReference`, `PolicyReference`, `FactsReference`, `EngineReference`, `PackReference`, `EvidenceReferences`, and also scope, producer, IDs and parent. Finding and gap codes follow the same rule, but a code is not the place for a hash.

To refer to content by hash, use one of these forms, all accepted by the tests:

| Form | Example shape | Notes |
| --- | --- | --- |
| Truncated hex, under 40 digits | `sha256:` plus 32 hex digits | 128 bits. Fewer than 40 consecutive hex digits. |
| base32 without padding | `sha256:` plus 52 letters and digits `A-Z2-7` | The full digest, 59 characters with the prefix. |
| base64url without padding | `sha256:` plus 43 characters | The full digest, 50 characters with the prefix. Keep a prefix: an identifier cannot start with `-` or `_`, and a bare base64url value can. |
| A scoped revision identifier | `facts:rev-12` | Resolves in a system that holds the actual content. Usually the best choice. |

Every form must still fit 64 UTF-8 bytes. A reference should resolve in a store you control: it is a pointer, not a proof. If you must carry a full hex digest, record it in the evidence store and reference that record. Whether the backstop should allow full digests is an open question in the [decision log](agents/decision-log.md).

## Codes

Finding codes and gap codes are short ASCII strings, not enums, so a newer rule pack can introduce a code without a library change. Each code:

- is 1 to **48** ASCII characters (`Web3AuditEvent.MaxCodeLength`);
- uses `A-Z`, `a-z`, `0-9` and the four joiners `_`, `-`, `.`, `:`, and starts with a letter or digit;
- passes the same sensitive-looking checks as identifiers.

The credential-marker check also applies to codes, so a plausible code such as `AUTHORIZATION_MISSING`, `BEARER_TOKEN_ABSENT` or `PASSWORD_POLICY` is rejected. Choose another word (`AUTH_MISSING`, `TOKEN_ABSENT`). The marker list is a heuristic and is deliberately not scoped to identifiers only.

A list holds at most **16** codes (`Web3AuditEvent.MaxCodesPerList`). A list with a null element, a duplicate or too many elements is rejected as a whole. The library never truncates, deduplicates or drops a code: that would hide a finding. Order is preserved and matters for equality.

`Web3AuditEvent.MaxEvidenceReferences` is 8 for the evidence list.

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

An event cannot be its own parent.

## Examples

A standalone verification with a gap:

```csharp
// sample: verification-event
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

```csharp
// sample: decision-and-outcome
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

## Equality

`Web3AuditEvent` implements `IEquatable<Web3AuditEvent>` with content equality over every field, including the order of the code lists and `ObservedAt` to the millisecond. Writers use it to tell an identical retry from a conflict. `GetHashCode` is consistent with `Equals`.

## Immutability

There are no setters, no public fields, no `Span` or `Memory` members and no dictionary. The constructor copies the code lists. Changing the array you passed in has no effect on the event, which the test suite checks.

## Size

`GetCanonicalEncodedSize()` returns the canonical UTF-8 size of the event. See [Encoded-size model](encoded-size-model.md). The largest valid event, a decision with every field at its limit, is 3,332 bytes, so it fits the 4 KiB default per-event limit. A smaller configured limit can reject valid events.
