using System.Collections.Immutable;

namespace EccentricWare.Web3.Auditing;

/// <summary>
/// One immutable, validated audit record: a verification, a decision or the linked outcome of a planned action.
/// </summary>
/// <remarks>
/// <para>
/// Every field is a small typed value. There is no payload bag, free text, URL, secret, signature, raw request or
/// exception text. Every string is validated against an allowlist at construction, copied, and then never changes.
/// A client-supplied JSON-RPC ID is deliberately not a field: the host mints <see cref="EventId"/>.
/// </para>
/// <para>
/// An identifier, which every string here but a finding or gap code is, holds Unicode letters, decimal digits and <c>_ - . :</c>,
/// in Normalization Form C, starting with a letter or digit, in at most <see cref="MaxIdentifierUtf8Bytes"/> UTF-8 bytes. The
/// Hangul fillers U+115F, U+1160, U+3164 and U+FFA0 are refused although Unicode counts them as letters, because they look blank.
/// Version 0.1.0 accepts them. A writer's identity follows the same rule.
/// </para>
/// <para>
/// Equality is content equality over every field, including <see cref="ObservedAt"/> to the millisecond. Writers use it to
/// tell an identical retry from a conflict for the same <see cref="Scope"/> and <see cref="EventId"/>. To retry safely, keep
/// the event and send the same object again: an event rebuilt with a fresh timestamp is different content and conflicts.
/// There is deliberately no <c>==</c> operator: <c>a == b</c> compares references, while <see cref="Equals(Web3AuditEvent?)"/>
/// and <see cref="GetHashCode"/> compare content.
/// </para>
/// </remarks>
public sealed class Web3AuditEvent : IEquatable<Web3AuditEvent>
{
    /// <summary>The schema version this type produces.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>The longest identifier or reference, in UTF-8 bytes, not characters.</summary>
    public const int MaxIdentifierUtf8Bytes = AuditFieldRules.MaxIdentifierUtf8Bytes;

    /// <summary>The longest finding or gap code, in ASCII characters.</summary>
    public const int MaxCodeLength = AuditFieldRules.MaxCodeLength;

    /// <summary>The most finding codes, and the most gap codes, one event can carry.</summary>
    public const int MaxCodesPerList = AuditFieldRules.MaxCodesPerList;

    /// <summary>The most evidence references one event can carry.</summary>
    public const int MaxEvidenceReferences = AuditFieldRules.MaxEvidenceReferences;

    private readonly long _observedAtUnixMilliseconds;

    // Lazily computed, once, in the single canonical pass. _encodedSize is 0 until the pair is published: a valid event is
    // never smaller than 128 bytes. The fingerprint is written first and the size last, both with release semantics. Two
    // threads that race both compute and write identical values, so the race is benign and the event stays observably
    // immutable.
    private int _encodedSize;
    private ulong _contentFingerprint;

    /// <summary>Creates and validates an audit event. Any rule violation throws and nothing is created.</summary>
    /// <param name="kind">The role of the event. Must be defined and not <see cref="Web3AuditEventKind.None"/>.</param>
    /// <param name="scope">The trusted scope (tenant or account boundary), chosen by the host, never by the client.</param>
    /// <param name="producer">The component that produced the event.</param>
    /// <param name="eventId">The host-minted event ID. With <paramref name="scope"/> it is the audit key.</param>
    /// <param name="operationId">The workflow or operation the event belongs to.</param>
    /// <param name="itemOrdinal">The zero-based position of the item within the operation.</param>
    /// <param name="attemptId">The attempt of the operation the event belongs to.</param>
    /// <param name="observedAt">When the host observed the fact. Normalised to UTC (a non-UTC offset is converted) and truncated to whole milliseconds. Must not precede 1970-01-01 UTC; there is no upper bound below year 9999. A <see cref="DateTime"/> of kind Unspecified converts through .NET local-time rules, so pass a UTC value.</param>
    /// <param name="parentEventId">The event this one follows in the same scope. Required for an outcome, optional otherwise. Only its form is checked: the constructor and the writers do not check that the parent exists or is retained.</param>
    /// <param name="disposition">The policy decision. Required for a decision, <see cref="AuditDisposition.None"/> or <see cref="AuditDisposition.NotRun"/> for a verification, <see cref="AuditDisposition.None"/> for an outcome.</param>
    /// <param name="comparison">The expectation comparison. Not allowed on an outcome.</param>
    /// <param name="actionWithheld">Whether the host withheld the action. Only a decision can set it.</param>
    /// <param name="observedOutcome">The independently observed outcome. Required for an outcome, not allowed otherwise.</param>
    /// <param name="expectationLink">How an independent expectation relates to the decision. Not allowed on an outcome.</param>
    /// <param name="requestReference">An immutable or scoped reference to the request evidence.</param>
    /// <param name="expectationReference">An immutable or scoped reference to the expectation. Not allowed on an outcome.</param>
    /// <param name="policyReference">An immutable revision or scoped reference to the policy. Not allowed on an outcome.</param>
    /// <param name="factsReference">An immutable revision or scoped reference to the trusted facts. Not allowed on an outcome.</param>
    /// <param name="engineReference">A reference to the engine version. Not allowed on an outcome.</param>
    /// <param name="packReference">A reference to the rule or registry pack. Not allowed on an outcome.</param>
    /// <param name="findingCodes">Reason codes for what was found. Copied. Unknown codes are kept, never dropped.</param>
    /// <param name="gapCodes">Codes for missing or unavailable evidence. Copied.</param>
    /// <param name="evidenceReferences">References to independently retained evidence. Copied.</param>
    /// <exception cref="ArgumentNullException">A required string is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An enum value is undefined, a required enum is unset, the item ordinal is negative or the time precedes the Unix epoch.</exception>
    /// <exception cref="ArgumentException">A string or list violates its allowlist or bounds, or the fields are not valid for <paramref name="kind"/>.</exception>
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
    {
        RequireDefined(kind, nameof(kind));
        if (kind == Web3AuditEventKind.None)
        {
            throw new ArgumentOutOfRangeException(nameof(kind), "A kind is required.");
        }

        RequireDefined(disposition, nameof(disposition));
        RequireDefined(comparison, nameof(comparison));
        RequireDefined(observedOutcome, nameof(observedOutcome));
        RequireDefined(expectationLink, nameof(expectationLink));
        if (itemOrdinal < 0)
        {
            // Not ThrowIfNegative: it puts the rejected number in the message and in ActualValue.
            throw new ArgumentOutOfRangeException(nameof(itemOrdinal), "The item ordinal must not be negative.");
        }

        long ms = observedAt.ToUnixTimeMilliseconds();
        if (ms < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(observedAt), "The time must not precede 1970-01-01 UTC.");
        }

        Scope = AuditFieldRules.RequiredIdentifier(scope, nameof(scope));
        Producer = AuditFieldRules.RequiredIdentifier(producer, nameof(producer));
        EventId = AuditFieldRules.RequiredIdentifier(eventId, nameof(eventId));
        OperationId = AuditFieldRules.RequiredIdentifier(operationId, nameof(operationId));
        AttemptId = AuditFieldRules.RequiredIdentifier(attemptId, nameof(attemptId));
        ParentEventId = AuditFieldRules.OptionalIdentifier(parentEventId, nameof(parentEventId));
        RequestReference = AuditFieldRules.OptionalIdentifier(requestReference, nameof(requestReference));
        ExpectationReference = AuditFieldRules.OptionalIdentifier(expectationReference, nameof(expectationReference));
        PolicyReference = AuditFieldRules.OptionalIdentifier(policyReference, nameof(policyReference));
        FactsReference = AuditFieldRules.OptionalIdentifier(factsReference, nameof(factsReference));
        EngineReference = AuditFieldRules.OptionalIdentifier(engineReference, nameof(engineReference));
        PackReference = AuditFieldRules.OptionalIdentifier(packReference, nameof(packReference));
        FindingCodes = AuditFieldRules.List(findingCodes, nameof(findingCodes), AuditFieldRules.MaxCodesPerList, asciiCodes: true);
        GapCodes = AuditFieldRules.List(gapCodes, nameof(gapCodes), AuditFieldRules.MaxCodesPerList, asciiCodes: true);
        EvidenceReferences = AuditFieldRules.List(evidenceReferences, nameof(evidenceReferences), AuditFieldRules.MaxEvidenceReferences, asciiCodes: false);

        Kind = kind;
        ItemOrdinal = itemOrdinal;
        _observedAtUnixMilliseconds = ms;
        Disposition = disposition;
        Comparison = comparison;
        ActionWithheld = actionWithheld;
        ObservedOutcome = observedOutcome;
        ExpectationLink = expectationLink;

        if (ParentEventId is not null && string.Equals(ParentEventId, EventId, StringComparison.Ordinal))
        {
            throw new ArgumentException("An event cannot be its own parent.", nameof(parentEventId));
        }

        ValidateKindRules();
    }

    /// <summary>The schema version of this event.</summary>
    public int SchemaVersion { get; } = CurrentSchemaVersion;

    /// <summary>The role of the event.</summary>
    public Web3AuditEventKind Kind { get; }

    /// <summary>The trusted scope. With <see cref="EventId"/> it is the audit key.</summary>
    public string Scope { get; }

    /// <summary>The component that produced the event.</summary>
    public string Producer { get; }

    /// <summary>The host-minted event ID. Never a client-supplied RPC ID.</summary>
    public string EventId { get; }

    /// <summary>The operation the event belongs to.</summary>
    public string OperationId { get; }

    /// <summary>The zero-based position of the item within the operation.</summary>
    public int ItemOrdinal { get; }

    /// <summary>The attempt the event belongs to.</summary>
    public string AttemptId { get; }

    /// <summary>When the host observed the fact, in UTC, to whole milliseconds.</summary>
    public DateTimeOffset ObservedAt => DateTimeOffset.FromUnixTimeMilliseconds(_observedAtUnixMilliseconds);

    internal long ObservedAtUnixMilliseconds => _observedAtUnixMilliseconds;

    /// <summary>The ID of the event this one follows in the same scope, or <see langword="null"/>.</summary>
    public string? ParentEventId { get; }

    /// <summary>The policy decision, or <see cref="AuditDisposition.None"/>.</summary>
    public AuditDisposition Disposition { get; }

    /// <summary>The expectation comparison, or <see cref="AuditComparison.None"/>.</summary>
    public AuditComparison Comparison { get; }

    /// <summary>Whether the host withheld the action. Only a decision can be withheld.</summary>
    public bool ActionWithheld { get; }

    /// <summary>The independently observed outcome, or <see cref="AuditObservedOutcome.None"/>.</summary>
    public AuditObservedOutcome ObservedOutcome { get; }

    /// <summary>How an independent expectation relates to the decision.</summary>
    public AuditExpectationLink ExpectationLink { get; }

    /// <summary>A reference to the request evidence, or <see langword="null"/>.</summary>
    public string? RequestReference { get; }

    /// <summary>A reference to the expectation, or <see langword="null"/>.</summary>
    public string? ExpectationReference { get; }

    /// <summary>An immutable revision or scoped reference to the policy, or <see langword="null"/>.</summary>
    public string? PolicyReference { get; }

    /// <summary>An immutable revision or scoped reference to the trusted facts, or <see langword="null"/>.</summary>
    public string? FactsReference { get; }

    /// <summary>A reference to the engine version, or <see langword="null"/>.</summary>
    public string? EngineReference { get; }

    /// <summary>A reference to the rule or registry pack, or <see langword="null"/>.</summary>
    public string? PackReference { get; }

    /// <summary>The finding (reason) codes, in the order supplied. Never <c>default</c>.</summary>
    public ImmutableArray<string> FindingCodes { get; }

    /// <summary>The evidence gap codes, in the order supplied. Never <c>default</c>.</summary>
    public ImmutableArray<string> GapCodes { get; }

    /// <summary>The references to independently retained evidence, in the order supplied. Never <c>default</c>.</summary>
    public ImmutableArray<string> EvidenceReferences { get; }

    /// <summary>
    /// The size in bytes of the canonical UTF-8 record. It is computed once, in the same single non-allocating pass as
    /// <see cref="ContentFingerprint"/>, and cached; later calls are a field read. Nothing is serialised. It is an encoded size,
    /// not managed memory. The model is specified at https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/main/docs/encoded-size-model.md.
    /// </summary>
    public int GetCanonicalEncodedSize()
    {
        int size = Volatile.Read(ref _encodedSize);
        return size != 0 ? size : ComputeCanonical();
    }

    /// <summary>
    /// A 64-bit fingerprint of the content: the FNV-1a hash (offset basis <c>0xcbf29ce484222325</c>, prime <c>0x100000001b3</c>)
    /// over exactly the canonical UTF-8 record bytes whose length is <see cref="GetCanonicalEncodedSize"/>. It is stable across
    /// processes, runtimes and releases of the same schema, so a durable writer in another package can reproduce it. Equal
    /// events have equal fingerprints. It is a guard against mixing up events and receipts, not tamper evidence: FNV-1a is not
    /// a cryptographic hash and an attacker can construct collisions. Computed once and cached with the size. Use it as an index
    /// key or a quick reject, never as the proof that two events have identical content: to decide that, compare the events
    /// with <see cref="Equals(Web3AuditEvent?)"/> or compare the stored canonical records.
    /// </summary>
    public ulong ContentFingerprint
    {
        get
        {
            if (Volatile.Read(ref _encodedSize) == 0)
            {
                ComputeCanonical();
            }

            return Volatile.Read(ref _contentFingerprint);
        }
    }

    private int ComputeCanonical()
    {
        int size = AuditEncodedSize.Measure(this, out ulong fingerprint);
        Volatile.Write(ref _contentFingerprint, fingerprint);
        Volatile.Write(ref _encodedSize, size);
        return size;
    }

    /// <summary>Content equality over every field. Order of codes and references matters.</summary>
    /// <param name="other">The event to compare with.</param>
    public bool Equals(Web3AuditEvent? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null
            && Kind == other.Kind
            && ItemOrdinal == other.ItemOrdinal
            && _observedAtUnixMilliseconds == other._observedAtUnixMilliseconds
            && Disposition == other.Disposition
            && Comparison == other.Comparison
            && ActionWithheld == other.ActionWithheld
            && ObservedOutcome == other.ObservedOutcome
            && ExpectationLink == other.ExpectationLink
            && string.Equals(Scope, other.Scope, StringComparison.Ordinal)
            && string.Equals(Producer, other.Producer, StringComparison.Ordinal)
            && string.Equals(EventId, other.EventId, StringComparison.Ordinal)
            && string.Equals(OperationId, other.OperationId, StringComparison.Ordinal)
            && string.Equals(AttemptId, other.AttemptId, StringComparison.Ordinal)
            && string.Equals(ParentEventId, other.ParentEventId, StringComparison.Ordinal)
            && string.Equals(RequestReference, other.RequestReference, StringComparison.Ordinal)
            && string.Equals(ExpectationReference, other.ExpectationReference, StringComparison.Ordinal)
            && string.Equals(PolicyReference, other.PolicyReference, StringComparison.Ordinal)
            && string.Equals(FactsReference, other.FactsReference, StringComparison.Ordinal)
            && string.Equals(EngineReference, other.EngineReference, StringComparison.Ordinal)
            && string.Equals(PackReference, other.PackReference, StringComparison.Ordinal)
            && ListEquals(FindingCodes, other.FindingCodes)
            && ListEquals(GapCodes, other.GapCodes)
            && ListEquals(EvidenceReferences, other.EvidenceReferences);
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as Web3AuditEvent);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        HashCode hash = default;
        hash.Add(Kind);
        hash.Add(Scope, StringComparer.Ordinal);
        hash.Add(EventId, StringComparer.Ordinal);
        hash.Add(OperationId, StringComparer.Ordinal);
        hash.Add(ItemOrdinal);
        hash.Add(AttemptId, StringComparer.Ordinal);
        hash.Add(_observedAtUnixMilliseconds);
        hash.Add(Disposition);
        hash.Add(Comparison);
        hash.Add(ObservedOutcome);
        return hash.ToHashCode();
    }

    private static bool ListEquals(ImmutableArray<string> left, ImmutableArray<string> right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }

        for (int i = 0; i < left.Length; i++)
        {
            if (!string.Equals(left[i], right[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static void RequireDefined<TEnum>(TEnum value, string paramName)
        where TEnum : struct, Enum
    {
        if (!Enum.IsDefined(value))
        {
            throw new ArgumentOutOfRangeException(paramName, "Undefined value.");
        }
    }

    private void ValidateKindRules()
    {
        switch (Kind)
        {
            case Web3AuditEventKind.Verification:
                if (Disposition is not (AuditDisposition.None or AuditDisposition.NotRun))
                {
                    throw new ArgumentException("A verification records no policy decision.", "disposition");
                }

                RejectOutcomeFields();
                RejectWithheld();
                break;

            case Web3AuditEventKind.Decision:
                if (Disposition == AuditDisposition.None)
                {
                    throw new ArgumentException("A decision requires a disposition.", "disposition");
                }

                RejectOutcomeFields();
                break;

            case Web3AuditEventKind.Outcome:
                if (ParentEventId is null)
                {
                    throw new ArgumentException("An outcome requires the parent event it follows.", "parentEventId");
                }

                if (ObservedOutcome == AuditObservedOutcome.None)
                {
                    throw new ArgumentException("An outcome requires an observed outcome.", "observedOutcome");
                }

                if (Disposition != AuditDisposition.None
                    || Comparison != AuditComparison.None
                    || ExpectationLink != AuditExpectationLink.Unspecified
                    || ExpectationReference is not null
                    || PolicyReference is not null
                    || FactsReference is not null
                    || EngineReference is not null
                    || PackReference is not null)
                {
                    throw new ArgumentException("An outcome carries no decision inputs or decision result.", "kind");
                }

                RejectWithheld();
                break;
        }
    }

    private void RejectOutcomeFields()
    {
        if (ObservedOutcome != AuditObservedOutcome.None)
        {
            throw new ArgumentException("Only an outcome carries an observed outcome.", "observedOutcome");
        }
    }

    private void RejectWithheld()
    {
        if (ActionWithheld)
        {
            throw new ArgumentException("Only a decision can be withheld.", "actionWithheld");
        }
    }
}
