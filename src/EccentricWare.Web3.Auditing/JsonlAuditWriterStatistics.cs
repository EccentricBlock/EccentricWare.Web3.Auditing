namespace EccentricWare.Web3.Auditing;

/// <summary>
/// A snapshot of a <see cref="JsonlAuditWriter"/>'s counters. Counters start at zero when the writer is created and only grow.
/// Byte counts are bytes written to files, that is the canonical encoded size plus one newline per event.
/// </summary>
/// <remarks>
/// Most values are read under the lock that every write holds, so they are consistent with each other. Two counters
/// (<see cref="SaturatedWrites"/> and <see cref="CancelledWrites"/>) are incremented without that lock, because those writes are
/// refused before they need it, so a snapshot taken while writes are in progress can lag by the writes in flight. At rest, every
/// write ends in exactly one counted outcome:
/// <c>AppendedEvents + DuplicateRetries + RejectedConflicts + RejectedOversized + SaturatedWrites + CancelledWrites + StorageUnavailableWrites + UnknownWrites</c>.
/// </remarks>
public sealed class JsonlAuditWriterStatistics
{
    internal JsonlAuditWriterStatistics(
        long appendedEvents,
        long appendedBytes,
        long duplicateRetries,
        long rejectedConflicts,
        long rejectedOversized,
        long saturatedWrites,
        long cancelledWrites,
        long storageUnavailableWrites,
        long unknownWrites,
        long filesCreated,
        long expiredFiles,
        long expiredBytes,
        long quotaDeletedFiles,
        long quotaDeletedBytes,
        long deletionFailures,
        long incompleteTailsFound,
        long currentFileBytes,
        long totalBytesOnDisk,
        bool isDegraded)
    {
        AppendedEvents = appendedEvents;
        AppendedBytes = appendedBytes;
        DuplicateRetries = duplicateRetries;
        RejectedConflicts = rejectedConflicts;
        RejectedOversized = rejectedOversized;
        SaturatedWrites = saturatedWrites;
        CancelledWrites = cancelledWrites;
        StorageUnavailableWrites = storageUnavailableWrites;
        UnknownWrites = unknownWrites;
        FilesCreated = filesCreated;
        ExpiredFiles = expiredFiles;
        ExpiredBytes = expiredBytes;
        QuotaDeletedFiles = quotaDeletedFiles;
        QuotaDeletedBytes = quotaDeletedBytes;
        DeletionFailures = deletionFailures;
        IncompleteTailsFound = incompleteTailsFound;
        CurrentFileBytes = currentFileBytes;
        TotalBytesOnDisk = totalBytesOnDisk;
        IsDegraded = isDegraded;
    }

    /// <summary>Lines written and flushed to the operating system since the writer was created: the number of <c>Retained</c> receipts. A <c>DuplicateRetry</c> is not counted.</summary>
    public long AppendedEvents { get; }

    /// <summary>Bytes of the lines counted by <see cref="AppendedEvents"/>, including each newline.</summary>
    public long AppendedBytes { get; }

    /// <summary>Identical retries recognised inside the recent-key window and answered without writing a line.</summary>
    public long DuplicateRetries { get; }

    /// <summary>Events rejected because a different event with the same scope and event ID is in the recent-key window.</summary>
    public long RejectedConflicts { get; }

    /// <summary>Events rejected because their canonical encoded size exceeds the per-event limit.</summary>
    public long RejectedOversized { get; }

    /// <summary>Writes refused because the admission limit was reached (<see cref="AuditReceiptReason.Saturated"/>).</summary>
    public long SaturatedWrites { get; }

    /// <summary>Writes abandoned because the cancellation token was cancelled before the write started.</summary>
    public long CancelledWrites { get; }

    /// <summary>Writes refused because a file could not be opened, so nothing was written (<see cref="AuditReceiptReason.StorageUnavailable"/>).</summary>
    public long StorageUnavailableWrites { get; }

    /// <summary>Writes that failed during or after the write call and may have reached the file (<see cref="AuditReceiptStatus.Unknown"/>).</summary>
    public long UnknownWrites { get; }

    /// <summary>Files this writer started.</summary>
    public long FilesCreated { get; }

    /// <summary>Closed files deleted because their last write was older than the maximum age. Each is evidence lost by policy.</summary>
    public long ExpiredFiles { get; }

    /// <summary>Bytes of the files counted by <see cref="ExpiredFiles"/>.</summary>
    public long ExpiredBytes { get; }

    /// <summary>Closed files deleted, oldest first, to stay within the storage quota. Each is evidence lost before its age was reached.</summary>
    public long QuotaDeletedFiles { get; }

    /// <summary>Bytes of the files counted by <see cref="QuotaDeletedFiles"/>.</summary>
    public long QuotaDeletedBytes { get; }

    /// <summary>Deletions that failed, and retention passes that could not list the directory. The files stay and the append is not failed.</summary>
    public long DeletionFailures { get; }

    /// <summary>Times the newest existing file ended without a newline when the writer started (0 or 1).</summary>
    public long IncompleteTailsFound { get; }

    /// <summary>Bytes in the file being written now, or 0 when none is open (before the first write, and after a failure abandoned it).</summary>
    public long CurrentFileBytes { get; }

    /// <summary>Bytes of every audit file in the directory as of the last retention pass, plus what has been appended since.</summary>
    public long TotalBytesOnDisk { get; }

    /// <summary>
    /// True once the writer has found or caused damage to its files, or could not tell or tidy them: an incomplete tail or a newest
    /// file it cannot read at start, a write that failed (the file was abandoned), a close that failed, a deletion that failed or a
    /// retention pass that could not list the directory. It never resets for the life of the writer, because damage in
    /// the files does not go away: create a new writer after you have dealt with the cause.
    /// </summary>
    public bool IsDegraded { get; }
}
