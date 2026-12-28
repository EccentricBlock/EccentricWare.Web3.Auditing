namespace EccentricWare.Web3.Auditing;

/// <summary>
/// What a writer says it can promise about the events it appends. It is a capability a host reads at configuration time, to
/// reject a writer that cannot satisfy a route. It is not proof: a writer can report any level, so a host still gates every
/// action on <see cref="AuditReceipt.IsCommittedFor"/>.
/// </summary>
/// <remarks>
/// The invariant <c>only-durable-writers-commit</c>: a writer whose level is not <see cref="Durable"/> never returns
/// <see cref="AuditReceiptStatus.Committed"/>. The numeric values are part of the public contract.
/// </remarks>
public enum AuditWriterDurability
{
    /// <summary>
    /// The writer does not say. This is what a writer written against the one-method interface reports, because it does not
    /// override <see cref="IAuditWriter.Durability"/>. A host treats it as not durable.
    /// </summary>
    Unspecified = 0,

    /// <summary>
    /// The events are held in process memory only, or handed to a pipeline whose persistence the writer cannot see: nothing is
    /// promised to survive the process. Never returns <see cref="AuditReceiptStatus.Committed"/>.
    /// </summary>
    Volatile = 1,

    /// <summary>
    /// The events are written somewhere that normally survives the process exiting (for example a file handed to the operating
    /// system), but the writer does not establish durable commit. It never returns <see cref="AuditReceiptStatus.Committed"/>.
    /// Suitable for evidence on routes that accept best effort, never for a route that requires durable evidence.
    /// </summary>
    BestEffortPersistent = 2,

    /// <summary>
    /// The writer may return <see cref="AuditReceiptStatus.Committed"/>, and does so only for an append whose durability it has
    /// established: it checked the settings that make a commit durable or, where it makes no check, the host asserted them
    /// (<see cref="EntityFrameworkCore.EfAuditWriterOptions.AssertDurableCommit"/>). Otherwise it returns
    /// <see cref="AuditReceiptStatus.Accepted"/>. Reporting this level does not make a receipt trustworthy: the host still checks
    /// <see cref="AuditReceipt.IsCommittedFor"/>.
    /// </summary>
    Durable = 3,
}
