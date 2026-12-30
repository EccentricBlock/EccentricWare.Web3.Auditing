namespace EccentricWare.Web3.Auditing;

/// <summary>Why a writer returned a given <see cref="AuditReceiptStatus"/>.</summary>
public enum AuditReceiptReason
{
    /// <summary>No specific reason.</summary>
    None = 0,

    /// <summary>The event was newly retained. <see cref="LogMirrorAuditWriter"/> also answers this when the logger call returned, which is not proof that anything keeps the event.</summary>
    Retained = 1,

    /// <summary>An identical event with the same scope and event ID is already retained. The memory and JSONL writers add nothing. The EF Core writer answers this when its save fails, or reports no row written, and a read then finds the identical row, which can be the row this same call stored before its acknowledgement was lost, so the reason does not show that an earlier call stored the event. Identical means the same object or equal in every field, including <see cref="Web3AuditEvent.ObservedAt"/> to the millisecond: rebuilding an event with a fresh timestamp is different content and returns <see cref="Conflict"/>.</summary>
    DuplicateRetry = 2,

    /// <summary>The cancellation token was already cancelled before any write began, so nothing was retained by this append. A durable writer that sees cancellation after it has dispatched a write cannot know the outcome and should return <see cref="AuditReceiptStatus.Unknown"/> with <see cref="None"/> instead.</summary>
    Cancelled = 3,

    /// <summary>A different event with the same scope and event ID is already retained. The new event was rejected. A rebuilt event whose <see cref="Web3AuditEvent.ObservedAt"/> differs is different content.</summary>
    Conflict = 4,

    /// <summary>The canonical encoded size exceeds the writer's per-event limit. The event was rejected and nothing was evicted.</summary>
    EventTooLarge = 5,

    /// <summary>The writer is at its admission limit (too many appends already running or waiting), so this append was refused before anything was built or touched. Nothing was stored. The caller may retry later with backoff.</summary>
    Saturated = 6,

    /// <summary>The storage could not be used and nothing was stored: a file or connection failed before anything that could leave the event stored was sent. The status is <see cref="AuditReceiptStatus.Failed"/>. A failure after a write may have reached the storage is <see cref="AuditReceiptStatus.Unknown"/> instead. <see cref="LogMirrorAuditWriter"/> answers this when <c>Information</c> is disabled for its category, so that nothing was emitted.</summary>
    StorageUnavailable = 7,
}
