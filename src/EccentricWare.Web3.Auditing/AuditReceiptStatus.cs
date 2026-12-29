namespace EccentricWare.Web3.Auditing;

/// <summary>What a writer can say about one append.</summary>
public enum AuditReceiptStatus
{
    /// <summary>Ambiguous: the result is not known. This is the value of <c>default(AuditReceiptStatus)</c>, so an unset status never reads as success.</summary>
    Unknown = 0,

    /// <summary>This append stored nothing. An earlier copy of the same event can still be retained: a pre-cancelled retry of an already-retained event returns this status while the original stays.</summary>
    Failed = 1,

    /// <summary>The event is stored or handed on, but not verified durable: a volatile or best-effort destination holds it, a <see cref="AuditWriterDurability.Durable"/> writer stored it and could not verify durability, or <see cref="LogMirrorAuditWriter"/> handed it to a logging pipeline it cannot see, which is not proof that anything is stored. This is not durable evidence.</summary>
    Accepted = 2,

    /// <summary>
    /// The exact event is committed by an authoritative writer that had checked the settings that make a commit durable or, where it
    /// makes no check, took the host's assertion (<see cref="EntityFrameworkCore.EfAuditWriterOptions.AssertDurableCommit"/>).
    /// </summary>
    /// <remarks>
    /// This is a claim bounded by what the writer can check, not proof that the bytes are on the disk: the EF Core writer, for example,
    /// reads SQLite's <c>synchronous</c> and journal mode, whether the database is a file and whether it holds the audit table, and cannot
    /// check the file system or the disk's write cache. Where the EF Core writer makes no check (PostgreSQL without
    /// <see cref="EntityFrameworkCore.EfAuditWriterOptions.StrictDurabilityCheck"/>, which is the default, and any provider other than
    /// SQLite and PostgreSQL), the status rests on the host's assertion alone. Only a writer whose
    /// <see cref="IAuditWriter.Durability"/> is <see cref="AuditWriterDurability.Durable"/> returns this status, and only for an append
    /// whose durability it established in one of these two ways; otherwise it answers <see cref="Accepted"/>. <see cref="MemoryAuditWriter"/>
    /// (<see cref="AuditWriterDurability.Volatile"/>) and <see cref="JsonlAuditWriter"/> (<see cref="AuditWriterDurability.BestEffortPersistent"/>)
    /// never return it. A host still gates an action on <see cref="AuditReceipt.IsCommittedFor"/>, not on this status alone.
    /// </remarks>
    Committed = 3,
}
