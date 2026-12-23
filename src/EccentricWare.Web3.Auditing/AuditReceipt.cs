namespace EccentricWare.Web3.Auditing;

/// <summary>
/// The result of one append. A receipt is bound to the writer identity that issued it, the event's scope and the event's ID.
/// Check the binding with <see cref="IsBoundTo"/> before relying on <see cref="Status"/>.
/// </summary>
/// <remarks>
/// A receipt proves nothing about its issuer beyond the <see cref="WriterId"/> string it carries, and anyone can create a
/// receipt with any status. A host must therefore take receipts only from the writer instance it holds and configured as
/// authoritative, and compare <see cref="WriterId"/> with that writer's configured identity. Never trust a receipt that
/// arrived by another route, and never trust the identity printed on a receipt to choose which writer to believe.
/// </remarks>
public sealed class AuditReceipt
{
    /// <summary>
    /// Creates a receipt. Writers call this; a consumer reads receipts and never needs to create one. Creating a receipt
    /// grants nothing: a consumer must still check <see cref="IsBoundTo"/> against the authoritative writer's identity.
    /// </summary>
    /// <param name="status">What the writer can claim.</param>
    /// <param name="reason">Why. Must be coherent with <paramref name="status"/>: <see cref="AuditReceiptStatus.Failed"/> allows
    /// <c>None</c>, <c>Cancelled</c>, <c>Conflict</c> and <c>EventTooLarge</c>; <see cref="AuditReceiptStatus.Accepted"/> and
    /// <see cref="AuditReceiptStatus.Committed"/> allow <c>None</c>, <c>Retained</c> and <c>DuplicateRetry</c>;
    /// <see cref="AuditReceiptStatus.Unknown"/> allows <c>None</c> only.</param>
    /// <param name="writerId">The issuing writer's identity, validated like an event identifier.</param>
    /// <param name="scope">The event's scope.</param>
    /// <param name="eventId">The event's ID.</param>
    /// <exception cref="ArgumentNullException">A string is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An enum value is undefined.</exception>
    /// <exception cref="ArgumentException">A string violates the identifier allowlist, or the status and reason are incoherent.</exception>
    public AuditReceipt(AuditReceiptStatus status, AuditReceiptReason reason, string writerId, string scope, string eventId)
        : this(status, reason, writerId, scope, eventId, validate: true)
    {
    }

    // validate is false only on the memory writer's own path, which copies strings from an already validated event and
    // issues only coherent combinations.
    private AuditReceipt(AuditReceiptStatus status, AuditReceiptReason reason, string writerId, string scope, string eventId, bool validate)
    {
        if (validate)
        {
            Defined(status, nameof(status));
            Defined(reason, nameof(reason));
            if (!IsCoherent(status, reason))
            {
                throw new ArgumentException($"The reason {reason} is not valid for the status {status}.", nameof(reason));
            }

            AuditFieldRules.RequiredIdentifier(writerId, nameof(writerId));
            AuditFieldRules.RequiredIdentifier(scope, nameof(scope));
            AuditFieldRules.RequiredIdentifier(eventId, nameof(eventId));
        }

        Status = status;
        Reason = reason;
        WriterId = writerId;
        Scope = scope;
        EventId = eventId;
    }

    internal static AuditReceipt ForValidated(AuditReceiptStatus status, AuditReceiptReason reason, string writerId, string scope, string eventId) =>
        new(status, reason, writerId, scope, eventId, validate: false);

    private static bool IsCoherent(AuditReceiptStatus status, AuditReceiptReason reason) => status switch
    {
        AuditReceiptStatus.Failed => reason is AuditReceiptReason.None or AuditReceiptReason.Cancelled or AuditReceiptReason.Conflict or AuditReceiptReason.EventTooLarge,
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

    /// <summary>
    /// Returns <see langword="true"/> when this receipt was issued by the writer with <paramref name="writerId"/>
    /// for the scope and event ID of <paramref name="entry"/>. It does not compare event content.
    /// A receipt from a mirror, another item or another scope returns <see langword="false"/>.
    /// </summary>
    /// <param name="writerId">The identity of the authoritative writer.</param>
    /// <param name="entry">The event the caller wrote.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public bool IsBoundTo(string writerId, Web3AuditEvent entry)
    {
        ArgumentNullException.ThrowIfNull(writerId);
        ArgumentNullException.ThrowIfNull(entry);
        return string.Equals(WriterId, writerId, StringComparison.Ordinal)
            && string.Equals(Scope, entry.Scope, StringComparison.Ordinal)
            && string.Equals(EventId, entry.EventId, StringComparison.Ordinal);
    }
}
