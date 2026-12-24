namespace EccentricWare.Web3.Auditing;

/// <summary>What a writer can say about one append.</summary>
public enum AuditReceiptStatus
{
    /// <summary>Ambiguous: the result is not known. This is the value of <c>default(AuditReceiptStatus)</c>, so an unset status never reads as success.</summary>
    Unknown = 0,

    /// <summary>This append stored nothing. An earlier copy of the same event can still be retained: a pre-cancelled retry of an already-retained event returns this status while the original stays.</summary>
    Failed = 1,

    /// <summary>The event is retained by a volatile or best-effort destination. This is not durable evidence.</summary>
    Accepted = 2,

    /// <summary>The exact event is durably committed by an authoritative writer.</summary>
    /// <remarks>
    /// Only a writer whose <see cref="IAuditWriter.Durability"/> is <see cref="AuditWriterDurability.Durable"/> returns this status, and
    /// only for an append whose durability it has established; otherwise it answers <see cref="Accepted"/>. <see cref="MemoryAuditWriter"/>
    /// (<see cref="AuditWriterDurability.Volatile"/>) and <see cref="JsonlAuditWriter"/> (<see cref="AuditWriterDurability.BestEffortPersistent"/>)
    /// never return it. A host still gates an action on <see cref="AuditReceipt.IsCommittedFor"/>, not on this status alone.
    /// </remarks>
    Committed = 3,
}
