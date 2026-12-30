namespace EccentricWare.Web3.Auditing;

/// <summary>
/// The result of one append. A receipt is bound to the writer identity that issued it and to the exact event it is for: the
/// event's scope, event ID, kind, operation ID, item ordinal, attempt ID and <see cref="Web3AuditEvent.ContentFingerprint"/>.
/// Check the binding with <see cref="IsBoundTo"/>, or use <see cref="IsCommittedFor"/> to gate an action on durable evidence.
/// </summary>
/// <remarks>
/// <para>
/// A receipt proves nothing about its issuer beyond the <see cref="WriterId"/> string it carries, and anyone in the process can
/// create a receipt with any status. Two writers configured with the same <see cref="WriterId"/> bind each other's receipts. A
/// host must therefore take receipts only from the writer instance it holds and configured as authoritative, give each writer a
/// unique identity, and compare <see cref="WriterId"/> with that writer's configured identity. Never trust the identity printed
/// on a receipt to choose which writer to believe.
/// </para>
/// <para>
/// The fingerprint is a guard against mixing up events and receipts. It is not tamper evidence and not proof of identical content:
/// a writer that must decide whether an event equals a stored one compares the stored canonical record or uses
/// <see cref="Web3AuditEvent.Equals(Web3AuditEvent?)"/>.
/// </para>
/// </remarks>
public sealed class AuditReceipt
{
    /// <summary>
    /// Creates a receipt for <paramref name="entry"/>. Writers call this; a consumer reads receipts and never needs to create
    /// one. The receipt copies the identity and content fingerprint of the event, so it binds only to an event with the same identity and fingerprint. A deliberately constructed collision of the 64-bit FNV-1a fingerprint is the one case it cannot exclude.
    /// </summary>
    /// <param name="status">What the writer can claim.</param>
    /// <param name="reason">Why. Must be coherent with <paramref name="status"/>: <see cref="AuditReceiptStatus.Failed"/> allows
    /// <c>None</c>, <c>Cancelled</c>, <c>Conflict</c>, <c>EventTooLarge</c>, <c>Saturated</c> and <c>StorageUnavailable</c>
    /// (every reason that means this append stored nothing); <see cref="AuditReceiptStatus.Accepted"/> and
    /// <see cref="AuditReceiptStatus.Committed"/> allow <c>None</c>, <c>Retained</c> and <c>DuplicateRetry</c>;
    /// <see cref="AuditReceiptStatus.Unknown"/> allows <c>None</c> only.</param>
    /// <param name="writerId">The issuing writer's identity, validated like an event identifier.</param>
    /// <param name="entry">The event the receipt is for.</param>
    /// <exception cref="ArgumentNullException"><paramref name="writerId"/> or <paramref name="entry"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An enum value is undefined.</exception>
    /// <exception cref="ArgumentException"><paramref name="writerId"/> violates the identifier allowlist, or the status and reason are incoherent.</exception>
    public AuditReceipt(AuditReceiptStatus status, AuditReceiptReason reason, string writerId, Web3AuditEvent entry)
        : this(status, reason, writerId, entry, validate: true)
    {
    }

    // validate is false only through ForValidated, for the package's own writers, which pass their own validated identity and
    // issue only coherent combinations.
    private AuditReceipt(AuditReceiptStatus status, AuditReceiptReason reason, string writerId, Web3AuditEvent entry, bool validate)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (validate)
        {
            Defined(status, nameof(status));
            Defined(reason, nameof(reason));
            if (!IsCoherent(status, reason))
            {
                throw new ArgumentException($"The reason {reason} is not valid for the status {status}.", nameof(reason));
            }

            AuditFieldRules.RequiredIdentifier(writerId, nameof(writerId));
        }

        Status = status;
        Reason = reason;
        WriterId = writerId;
        Scope = entry.Scope;
        EventId = entry.EventId;
        Kind = entry.Kind;
        OperationId = entry.OperationId;
        ItemOrdinal = entry.ItemOrdinal;
        AttemptId = entry.AttemptId;
        ContentFingerprint = entry.ContentFingerprint;
    }

    internal static AuditReceipt ForValidated(AuditReceiptStatus status, AuditReceiptReason reason, string writerId, Web3AuditEvent entry) =>
        new(status, reason, writerId, entry, validate: false);

    private static bool IsCoherent(AuditReceiptStatus status, AuditReceiptReason reason) => status switch
    {
        AuditReceiptStatus.Failed => reason is AuditReceiptReason.None or AuditReceiptReason.Cancelled or AuditReceiptReason.Conflict or AuditReceiptReason.EventTooLarge
            or AuditReceiptReason.Saturated or AuditReceiptReason.StorageUnavailable,
        AuditReceiptStatus.Accepted or AuditReceiptStatus.Committed => reason is AuditReceiptReason.None or AuditReceiptReason.Retained or AuditReceiptReason.DuplicateRetry,
        _ => reason == AuditReceiptReason.None,
    };

    private static void Defined<TEnum>(TEnum value, string paramName)
        where TEnum : struct, Enum
    {
        if (!Enum.IsDefined(value))
        {
            throw new ArgumentOutOfRangeException(paramName, "Undefined value.");
        }
    }

    /// <summary>What the writer can claim about the append.</summary>
    public AuditReceiptStatus Status { get; }

    /// <summary>Why the writer returned <see cref="Status"/>.</summary>
    public AuditReceiptReason Reason { get; }

    /// <summary>The identity of the writer that issued the receipt.</summary>
    public string WriterId { get; }

    /// <summary>The scope of the event the receipt is for.</summary>
    public string Scope { get; }

    /// <summary>The ID of the event the receipt is for.</summary>
    public string EventId { get; }

    /// <summary>The kind of the event the receipt is for.</summary>
    public Web3AuditEventKind Kind { get; }

    /// <summary>The operation ID of the event the receipt is for.</summary>
    public string OperationId { get; }

    /// <summary>The item ordinal of the event the receipt is for.</summary>
    public int ItemOrdinal { get; }

    /// <summary>The attempt ID of the event the receipt is for.</summary>
    public string AttemptId { get; }

    /// <summary>The <see cref="Web3AuditEvent.ContentFingerprint"/> of the event the receipt is for.</summary>
    public ulong ContentFingerprint { get; }

    /// <summary>
    /// Returns <see langword="true"/> when this receipt was issued under the writer identity <paramref name="writerId"/> for
    /// <paramref name="entry"/>: the same scope, event ID, kind, operation ID, item ordinal, attempt ID and content
    /// fingerprint. It does not look at <see cref="Status"/>, so it is <b>not</b> proof that anything was committed. To gate an
    /// action on durable evidence use <see cref="IsCommittedFor"/>. Because the fingerprint is not collision-resistant, a deliberately constructed collision would also match. A receipt for an event with the same key but different
    /// content, a different attempt, a different item or another scope returns <see langword="false"/>. Two writers that share
    /// an identity bind each other's receipts, and a receipt can be created by any code in the process.
    /// </summary>
    /// <param name="writerId">The identity of the authoritative writer.</param>
    /// <param name="entry">The event the caller wrote.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public bool IsBoundTo(string writerId, Web3AuditEvent entry)
    {
        ArgumentNullException.ThrowIfNull(writerId);
        ArgumentNullException.ThrowIfNull(entry);
        return Kind == entry.Kind
            && ItemOrdinal == entry.ItemOrdinal
            && ContentFingerprint == entry.ContentFingerprint
            && string.Equals(WriterId, writerId, StringComparison.Ordinal)
            && string.Equals(Scope, entry.Scope, StringComparison.Ordinal)
            && string.Equals(EventId, entry.EventId, StringComparison.Ordinal)
            && string.Equals(OperationId, entry.OperationId, StringComparison.Ordinal)
            && string.Equals(AttemptId, entry.AttemptId, StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <see cref="Status"/> is <see cref="AuditReceiptStatus.Committed"/> and the receipt
    /// <see cref="IsBoundTo"/> the writer identity and event. This is the check a host must use before it acts on a route that
    /// requires durable evidence. It still trusts the receipt's source: see the remarks on this type.
    /// </summary>
    /// <param name="writerId">The identity of the authoritative writer.</param>
    /// <param name="entry">The event the caller wrote.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/> and <see cref="Status"/> is <see cref="AuditReceiptStatus.Committed"/>. For any other status the method returns <see langword="false"/> without looking at its arguments.</exception>
    public bool IsCommittedFor(string writerId, Web3AuditEvent entry) =>
        Status == AuditReceiptStatus.Committed && IsBoundTo(writerId, entry);
}
