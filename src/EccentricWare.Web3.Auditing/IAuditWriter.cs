namespace EccentricWare.Web3.Auditing;

/// <summary>Appends audit events to a destination and says what it can claim about each append.</summary>
/// <remarks>
/// This interface has one method today. A future release is planned to add a writer identity and a durability level as default
/// interface members, which will not break existing implementers, so do not rely on the interface staying one method forever.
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
    Task<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken);
}
