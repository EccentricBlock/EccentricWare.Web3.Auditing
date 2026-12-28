namespace EccentricWare.Web3.Auditing;

/// <summary>Appends audit events to a destination and says what it can claim about each append.</summary>
/// <remarks>
/// <para>
/// <see cref="WriteAsync"/> is the one member an implementer must write. <see cref="WriterId"/> and <see cref="Durability"/> are
/// default interface members, so a writer written against the one-method interface keeps compiling and running unchanged and
/// reports <see langword="null"/> and <see cref="AuditWriterDurability.Unspecified"/>. A writer that wants a host to accept it for a
/// durable route overrides both.
/// </para>
/// <para>
/// A default member is reachable only through an <see cref="IAuditWriter"/> reference, not through an implementing class that
/// does not declare the member itself. A same-named member on an existing class is not picked up until the class is recompiled
/// against this interface, and then only if its name and type match exactly (<c>string?</c> for <see cref="WriterId"/>,
/// <see cref="AuditWriterDurability"/> for <see cref="Durability"/>): a same-named member of another type silently leaves the
/// default in force. An explicit implementation must name the interface. Test that a writer reports what you intend through an
/// <see cref="IAuditWriter"/> reference.
/// </para>
/// <para>
/// The members describe the writer so a host can reject an unsuitable one at configuration time. They are not proof. A writer
/// can report any identity or level, so the host gates each action on <see cref="AuditReceipt.IsCommittedFor"/>.
/// </para>
/// <para>
/// <see cref="WriteAsync"/> returns a <see cref="ValueTask{TResult}"/>, so a writer that answers synchronously allocates no task.
/// A caller awaits it exactly once. To keep it, combine it with other work or await it more than once, call
/// <see cref="ValueTask{TResult}.AsTask"/> once and use the task.
/// </para>
/// </remarks>
public interface IAuditWriter
{
    /// <summary>Appends one event and returns one receipt for it.</summary>
    /// <param name="entry">The immutable event to append.</param>
    /// <param name="cancellationToken">
    /// A token that can abandon the append before it is retained. A writer reports cancellation through
    /// the receipt, not an exception, so the caller can tell that nothing was stored.
    /// </param>
    /// <returns>
    /// A receipt bound to this writer's identity and to the exact event: its scope, event ID, kind, operation ID, item ordinal,
    /// attempt ID and content fingerprint.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> is <see langword="null"/>.</exception>
    ValueTask<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken);

    /// <summary>
    /// The identity this writer stamps on its receipts, or <see langword="null"/> when the writer does not say (the default). A
    /// host compares it with the identity it configured for the authoritative writer. It is a claim by the writer, so it guards
    /// against misconfiguration and does not authenticate anything.
    /// </summary>
    string? WriterId => null;

    /// <summary>
    /// What the writer says it can promise (the default is <see cref="AuditWriterDurability.Unspecified"/>). A host that requires
    /// durable evidence rejects every level other than <see cref="AuditWriterDurability.Durable"/> at configuration time, and
    /// still checks each receipt with <see cref="AuditReceipt.IsCommittedFor"/>.
    /// </summary>
    AuditWriterDurability Durability => AuditWriterDurability.Unspecified;
}
