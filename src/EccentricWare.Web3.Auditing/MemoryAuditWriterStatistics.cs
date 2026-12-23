namespace EccentricWare.Web3.Auditing;

/// <summary>
/// A consistent snapshot of a <see cref="MemoryAuditWriter"/>'s counters, taken under one lock. Counters start at zero
/// when the writer is created and only grow. Sizes are canonical encoded bytes, not managed memory.
/// </summary>
public sealed class MemoryAuditWriterStatistics
{
    internal MemoryAuditWriterStatistics(
        int retainedEvents,
        long retainedEncodedBytes,
        long acceptedEvents,
        long acceptedEncodedBytes,
        long duplicateRetries,
        long evictedEvents,
        long evictedEncodedBytes,
        long rejectedConflicts,
        long rejectedOversized,
        long cancelledWrites)
    {
        RetainedEvents = retainedEvents;
        RetainedEncodedBytes = retainedEncodedBytes;
        AcceptedEvents = acceptedEvents;
        AcceptedEncodedBytes = acceptedEncodedBytes;
        DuplicateRetries = duplicateRetries;
        EvictedEvents = evictedEvents;
        EvictedEncodedBytes = evictedEncodedBytes;
        RejectedConflicts = rejectedConflicts;
        RejectedOversized = rejectedOversized;
        CancelledWrites = cancelledWrites;
    }

    /// <summary>Events retained now.</summary>
    public int RetainedEvents { get; }

    /// <summary>Canonical encoded bytes retained now.</summary>
    public long RetainedEncodedBytes { get; }

    /// <summary>Events ever newly retained, including those since evicted. Always <c>AcceptedEvents - EvictedEvents == RetainedEvents</c>.</summary>
    public long AcceptedEvents { get; }

    /// <summary>Canonical encoded bytes ever newly retained. Always <c>AcceptedEncodedBytes - EvictedEncodedBytes == RetainedEncodedBytes</c>.</summary>
    public long AcceptedEncodedBytes { get; }

    /// <summary>Identical retries answered without adding a record.</summary>
    public long DuplicateRetries { get; }

    /// <summary>Events dropped to make room, oldest first. Each is evidence lost to this writer, and local deduplication for it ends.</summary>
    public long EvictedEvents { get; }

    /// <summary>Canonical encoded bytes of the evicted events.</summary>
    public long EvictedEncodedBytes { get; }

    /// <summary>Events rejected because a different event with the same scope and event ID is retained.</summary>
    public long RejectedConflicts { get; }

    /// <summary>Events rejected because their encoded size exceeds the per-event limit.</summary>
    public long RejectedOversized { get; }

    /// <summary>Writes abandoned because the cancellation token was already cancelled.</summary>
    public long CancelledWrites { get; }
}
