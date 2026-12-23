# Troubleshooting

Question-led. Each answer links to the page that owns the fact.

## Why did my retry return FAILED / Conflict?

A retry is only a duplicate if it is the same event: the same object, or equal in every field. If you rebuilt the event and stamped a fresh `ObservedAt` (even one millisecond later), the content differs and the writer rejects it. Keep the event and retry with it. See [Memory writer](memory-writer.md#retrying-safely).

## Why FAILED / Cancelled, but my event is retained?

That is expected: FAILED describes this append only. See the FAILED row in [Concepts](concepts.md#receipts).

## Why was my code or identifier rejected?

Check, in order: length (64 UTF-8 bytes for an identifier, 48 ASCII characters for a code); characters (letters, decimal digits and `_ - . :`, first character a letter or digit; no spaces, no combining marks); Unicode Normalization Form C (an angstrom sign `U+212B`, a Kelvin sign or Hangul jamo is rejected; a decomposed `é` is rejected earlier, as a combining mark); a run of 40 or more hex digits (a separator does not break it); and, for identifiers and references only, a credential marker such as `secret` or `bearer`. The exception names the parameter but never shows the value. Under invariant globalization mode every non-ASCII identifier is rejected. See the [event reference](event-reference.md#identifiers) and [Privacy and data handling](privacy-and-data-handling.md).

## Why was my 64-hex digest rejected, and what do I use?

The long-hex check rejects 40 or more hex digits. Use a truncated digest, base32 or base64url with a prefix, or a scoped revision identifier. See [Referencing content hashes](event-reference.md#referencing-content-hashes).

## Why EventTooLarge?

The event's canonical encoded size exceeds the writer's `MaxEventBytes`. A default writer admits every valid event, so this means you configured a smaller limit. See [Memory writer](memory-writer.md#options-and-limits) and the [encoded-size model](encoded-size-model.md).

## Why does 17 finding codes, or a duplicated code, throw?

The type never truncates or deduplicates: that would hide a finding, so it rejects the whole event. Cap and de-duplicate codes before you construct the event. See [Event reference](event-reference.md#the-event-never-omits-it-rejects).

## Why is a decision with no references accepted?

The type validates form and kind shape only. Which references and codes a route requires is a host decision. See [Event reference](event-reference.md#what-the-type-validates-and-what-it-leaves-to-the-host).

## Why does my receipt not satisfy the durable gate?

Use `receipt.IsCommittedFor(configuredWriterId, entry)`. It is false when the status is not COMMITTED (a memory writer never returns it), when the `WriterId` differs from the one you configured, or when the receipt is for another event: different scope, event ID, kind, operation, item, attempt or content fingerprint. A rebuilt event with a different `ObservedAt` has a different fingerprint. See [Requiring durable evidence](durable-evidence.md).

## Why did `AuditReceipt` construction throw?

The status and reason are incoherent (for example COMMITTED with `Cancelled`, or ACCEPTED with `Saturated`), the writer ID is not a valid identifier, or the event is null. See [Errors and outcomes](errors-and-outcomes.md#auditreceipt).

## Why does my writer report `Unspecified` and a null `WriterId`?

You read them through an `IAuditWriter` reference and the writer does not implement the members, so the defaults apply. A writer written for the one-method interface reports `Unspecified` and `null` until it is updated. If it does declare a `WriterId` or `Durability`, the type must be exactly `string?` and `AuditWriterDurability`: a same-named member of another type silently leaves the default in force. See [Implementing a writer](implementing-a-writer.md#describing-the-writer).

## Why does my host reject a writer for a durable route?

The route accepts only a writer that reports `Durable`, with the identity you configured. `MemoryAuditWriter` reports `Volatile`, a file writer reports `BestEffortPersistent`, and an older writer reports `Unspecified`. None can satisfy the route. No writer in this package reports `Durable` yet. See [Requiring durable evidence](durable-evidence.md#choosing-and-checking-the-authoritative-writer).

## What do FAILED / `Saturated` and FAILED / `StorageUnavailable` mean?

Both mean this append stored nothing. `Saturated`: the writer was at its admission limit and refused the append before touching anything. `StorageUnavailable`: the file or connection could not be used. The memory writer never returns either. See [Errors and outcomes](errors-and-outcomes.md#receipt-outcomes-from-the-memory-writer).

## Why is `a == b` false for two equal events?

`==` on events is reference equality. Use `a.Equals(b)`. See [Event reference](event-reference.md#equality-and-immutability).

## Why can I not pass my `List<string>`?

The code lists are `ReadOnlySpan<string>`. Use `list.ToArray()` or `CollectionsMarshal.AsSpan(list)`.
