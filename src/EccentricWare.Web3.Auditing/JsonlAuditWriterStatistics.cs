namespace EccentricWare.Web3.Auditing;

/// <summary>
/// A snapshot of a <see cref="JsonlAuditWriter"/>'s counters. Counters start at zero when the writer is created and only grow.
/// Byte counts are bytes written to files, that is the canonical encoded size plus one newline per event.
/// </summary>
/// <remarks>
/// <para>
/// Reading it does not wait for a write in progress. Every value except two is from one moment: the end of the last operation that
/// finished (the start, a write or the disposal), so a write still in progress, and the retention it runs, do not show yet.
/// </para>
/// <para>
/// <see cref="SaturatedWrites"/> and <see cref="CancelledWrites"/> are current, because those writes are refused before they reach
/// the file, so they can be ahead of the others. At rest, every write ends in exactly one counted outcome:
/// <c>AppendedEvents + DuplicateRetries + RejectedConflicts + RejectedOversized + SaturatedWrites + CancelledWrites + StorageUnavailableWrites + UnknownWrites</c>.
/// </para>
/// </remarks>
public sealed class JsonlAuditWriterStatistics
{
    internal JsonlAuditWriterStatistics(in JsonlCounters counters, long saturatedWrites, long cancelledWrites)
    {
        AppendedEvents = counters.AppendedEvents;
        AppendedBytes = counters.AppendedBytes;
        DuplicateRetries = counters.DuplicateRetries;
        RejectedConflicts = counters.RejectedConflicts;
        RejectedOversized = counters.RejectedOversized;
        SaturatedWrites = saturatedWrites;
        CancelledWrites = cancelledWrites;
        StorageUnavailableWrites = counters.StorageUnavailableWrites;
        UnknownWrites = counters.UnknownWrites;
        FilesCreated = counters.FilesCreated;
        ExpiredFiles = counters.ExpiredFiles;
        ExpiredBytes = counters.ExpiredBytes;
        QuotaDeletedFiles = counters.QuotaDeletedFiles;
        QuotaDeletedBytes = counters.QuotaDeletedBytes;
        DeletionFailures = counters.DeletionFailures;
        IncompleteTailsFound = counters.IncompleteTailsFound;
        OpenFilesChanged = counters.OpenFilesChanged;
        CurrentFileBytes = counters.CurrentBytes;
        TotalBytesOnDisk = counters.TotalBytes;
        IsDegraded = counters.IsDegraded;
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

    /// <summary>Times the newest existing file that is not empty ended without a newline when the writer started (0 or 1).</summary>
    public long IncompleteTailsFound { get; }

    /// <summary>
    /// Times the writer found, before a write or when it was disposed, that another program had removed, renamed, truncated or
    /// replaced the file it had open. Each may be evidence lost. Always 0 on Windows, where the open file is shared for reading only.
    /// </summary>
    public long OpenFilesChanged { get; }

    /// <summary>Bytes in the file being written now, or 0 when none is open (before the first write, and after a failure abandoned it).</summary>
    public long CurrentFileBytes { get; }

    /// <summary>Bytes of every audit file in the directory as of the last retention pass, plus what has been appended since.</summary>
    public long TotalBytesOnDisk { get; }

    /// <summary>
    /// True once the writer has found or caused damage to its files, or could not tell or tidy them: an incomplete tail or a newest
    /// non-empty file it cannot read at start, a write that failed (the file was abandoned), an open file that another program removed or changed, a close that failed, a deletion that failed or a
    /// retention pass that could not list the directory. It never resets for the life of the writer, because damage in
    /// the files does not go away: create a new writer after you have dealt with the cause.
    /// </summary>
    public bool IsDegraded { get; }
}

// The writer's counters as it keeps them under its lock. A plain struct, so that publishing them for readers is one copy.
internal struct JsonlCounters
{
    public long AppendedEvents;
    public long AppendedBytes;
    public long DuplicateRetries;
    public long RejectedConflicts;
    public long RejectedOversized;
    public long StorageUnavailableWrites;
    public long UnknownWrites;
    public long FilesCreated;
    public long ExpiredFiles;
    public long ExpiredBytes;
    public long QuotaDeletedFiles;
    public long QuotaDeletedBytes;
    public long DeletionFailures;
    public long IncompleteTailsFound;
    public long OpenFilesChanged;
    public long CurrentBytes;
    public long TotalBytes;
    public bool IsDegraded;
}
