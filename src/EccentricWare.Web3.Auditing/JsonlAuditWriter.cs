using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace EccentricWare.Web3.Auditing;

/// <summary>
/// Appends each audit event to a file as one line of JSON (the canonical record, then <c>\n</c>), in a directory that this writer
/// owns. It is the default writer for evidence that should survive the process but does not have to be durable.
/// </summary>
/// <remarks>
/// <para>
/// It reports <see cref="AuditWriterDurability.BestEffortPersistent"/> and <b>never returns</b>
/// <see cref="AuditReceiptStatus.Committed"/>. <see cref="AuditReceiptStatus.Accepted"/> with
/// <see cref="AuditReceiptReason.Retained"/> means the line was written and flushed to the operating system. It does not mean the
/// bytes reached the disk: there is no <c>fsync</c>, so a power loss or an operating-system crash can lose accepted lines. A route
/// that requires durable evidence needs a <see cref="AuditWriterDurability.Durable"/> writer.
/// </para>
/// <para>
/// One writer owns a directory. The constructor takes an exclusive lock on a lock file in it, and the lock is released by
/// <see cref="Dispose"/>, so a second writer on the same directory fails with an <see cref="IOException"/>. The lock is advisory
/// on Unix and does not stop other programs from writing to the files. Never delete the lock file: it is never stale, and on Unix,
/// once it is gone, a second writer starts on the same directory and the two writers' retention deletes each other's files.
/// </para>
/// <para>
/// A write is synchronous. It takes one lock, writes one line and returns an already completed <see cref="ValueTask{TResult}"/>. There is no queue, no
/// timer and no <c>Task.Run</c>. A caller blocks while an earlier write finishes, up to
/// <see cref="JsonlAuditWriterOptions.MaxWaitingWrites"/> callers; beyond that the write returns
/// <see cref="AuditReceiptReason.Saturated"/> before it builds anything. Cancellation is honoured before the write starts.
/// </para>
/// <para>
/// <see cref="AuditReceiptStatus.Failed"/> with <see cref="AuditReceiptReason.StorageUnavailable"/> means a file could not be opened
/// and nothing was written. Any failure during or after the write call is <see cref="AuditReceiptStatus.Unknown"/>: the line may be
/// complete, partial or absent. The writer then abandons that file, so a partial line stays at the end of a closed file (a file
/// that holds no byte is removed), starts a new file for the next write and reports
/// <see cref="JsonlAuditWriterStatistics.IsDegraded"/>.
/// </para>
/// <para>
/// The file is never modified once written. A reader skips an incomplete last line and collapses duplicate lines by scope and
/// event ID, because deduplication covers only a bounded window of recent keys and ends at a restart. A key leaves the window when
/// retention deletes the file that holds its line, so a retry of an event whose only copy was deleted is a new write.
/// Never truncate a file (as logrotate's <c>copytruncate</c> does): the writer writes at its own position, so the next line lands
/// behind a run of NUL bytes and does not parse.
/// </para>
/// <para>
/// With <see cref="JsonlAuditWriterOptions.Logger"/> set, it logs a warning when a write or a close fails or it starts over an
/// incomplete or unreadable tail (each degrades it, and being degraded is not warned about again), when retention fails, when the
/// quota deletes a file (not when a file expires by age) and when a write is refused as
/// <see cref="AuditReceiptReason.StorageUnavailable"/>: at once, then at most once a minute for each, after its lock is released,
/// on the calling thread. A failing logger changes nothing.
/// </para>
/// </remarks>
public sealed partial class JsonlAuditWriter : IAuditWriter, IDisposable
{
    internal const string LockFileName = ".audit.lock";

    // The most bytes any valid canonical record can have, with room to spare (the largest valid event is 3,332; a test holds this
    // ceiling above it). The line buffer is sized by the smaller of this and MaxEventBytes, so a huge option never allocates a huge
    // buffer or overflows, and every event the option admits still fits.
    internal const int LargestRecordBytes = 4096;

    private const string FileNameFormat = "yyyyMMdd'T'HHmmssfff'Z'";

    private static readonly UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly UnixFileMode PrivateDirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly Lock _gate = new();
    private readonly string _directory;
    private readonly int _maxEventBytes;
    private readonly long _maxFileBytes;
    private readonly long _maxTotalBytes;
    private readonly TimeSpan _maxFileAge;
    private readonly int _maxInFlight;
    private readonly int _recentKeyWindow;
    private readonly TimeProvider _time;
    private readonly Func<string, Stream> _openFile;
    private readonly Action<string> _deleteFile;
    private readonly byte[] _line;
    private readonly FileStream _lockFile;
    private readonly Queue<Web3AuditEvent> _windowOrder;
    private readonly Dictionary<Web3AuditEvent, WindowEntry> _windowIndex = new(AuditEventKeyComparer.Instance);

    // Null without a logger, and then no fault is gathered either.
    private readonly JsonlWriterLog? _log;

    private Stream? _current;
    private string? _currentPath;
    private string? _currentName;
    private long _currentBytes;
    private long _totalBytes;
    private string? _lastStamp;
    private long _lastSequence;
    private bool _retentionIsCurrent;
    private DateTime _oldestKeptWriteUtc; // of the files the last pass kept, so the first that can expire
    private bool _disposed;
    private bool _degraded;
    private JsonlFaults _faults;

    // Incremented without the lock: those writes are refused before they need it.
    private int _inFlight;
    private long _saturatedWrites;
    private long _cancelledWrites;

    // Under the lock.
    private long _rejectedOversized;
    private long _appendedEvents;
    private long _appendedBytes;
    private long _duplicateRetries;
    private long _rejectedConflicts;
    private long _storageUnavailableWrites;
    private long _unknownWrites;
    private long _filesCreated;
    private long _expiredFiles;
    private long _expiredBytes;
    private long _quotaDeletedFiles;
    private long _quotaDeletedBytes;
    private long _deletionFailures;
    private long _incompleteTailsFound;

    /// <summary>Creates a writer that owns <see cref="JsonlAuditWriterOptions.DirectoryPath"/>. The options are validated and copied.</summary>
    /// <param name="options">The directory, limits and identity.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A limit is out of range: <see cref="JsonlAuditWriterOptions.MaxEventBytes"/> below <see cref="MemoryAuditWriterOptions.MinimumEventBytes"/>, <see cref="JsonlAuditWriterOptions.MaxFileBytes"/> below <see cref="JsonlAuditWriterOptions.MaxEventBytes"/> plus one, <see cref="JsonlAuditWriterOptions.MaxTotalBytes"/> below <see cref="JsonlAuditWriterOptions.MaxFileBytes"/>, a non-positive <see cref="JsonlAuditWriterOptions.MaxFileAge"/> or <see cref="JsonlAuditWriterOptions.RecentKeyWindow"/>, or a negative <see cref="JsonlAuditWriterOptions.MaxWaitingWrites"/>.</exception>
    /// <exception cref="ArgumentException"><see cref="JsonlAuditWriterOptions.DirectoryPath"/> is empty or white space, or <see cref="JsonlAuditWriterOptions.WriterId"/> violates the identifier allowlist.</exception>
    /// <exception cref="IOException">Another writer owns the directory, or the directory or its lock file could not be created or read, or the lock file, or a link under the newest audit name, is or leads to a named pipe or another file that cannot be sought.</exception>
    /// <exception cref="UnauthorizedAccessException">The process may not use the directory.</exception>
    public JsonlAuditWriter(JsonlAuditWriterOptions options)
        : this(options, TimeProvider.System, null, null)
    {
    }

    // The two delegates are test seams: a test replaces how a file is opened or deleted to make a write fail after it began, which
    // a real file system cannot do on demand. Production passes null and gets FileStream and File.Delete.
    internal JsonlAuditWriter(JsonlAuditWriterOptions options, TimeProvider timeProvider, Func<string, Stream>? openFile, Action<string>? deleteFile)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        // Read each option once: the values are validated and used from these locals.
        string? directoryPath = options.DirectoryPath;
        int maxEventBytes = options.MaxEventBytes;
        long maxFileBytes = options.MaxFileBytes;
        long maxTotalBytes = options.MaxTotalBytes;
        TimeSpan maxFileAge = options.MaxFileAge;
        int maxWaitingWrites = options.MaxWaitingWrites;
        int recentKeyWindow = options.RecentKeyWindow;
        string? writerId = options.WriterId;
        ILogger? logger = options.Logger;

        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath, nameof(options.DirectoryPath));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEventBytes, MemoryAuditWriterOptions.MinimumEventBytes, nameof(options.MaxEventBytes));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFileBytes, (long)maxEventBytes + 1, nameof(options.MaxFileBytes));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxTotalBytes, maxFileBytes, nameof(options.MaxTotalBytes));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxFileAge, TimeSpan.Zero, nameof(options.MaxFileAge));
        ArgumentOutOfRangeException.ThrowIfNegative(maxWaitingWrites, nameof(options.MaxWaitingWrites));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(recentKeyWindow, nameof(options.RecentKeyWindow));
        string resolvedWriterId = writerId is null
            ? string.Concat("jsonl:", Guid.NewGuid().ToString("N"))
            : AuditFieldRules.RequiredIdentifier(writerId, nameof(options.WriterId));

        _directory = Path.GetFullPath(directoryPath);
        _maxEventBytes = maxEventBytes;
        _maxFileBytes = maxFileBytes;
        _maxTotalBytes = maxTotalBytes;
        _maxFileAge = maxFileAge;
        _maxInFlight = (int)Math.Min((long)maxWaitingWrites + 1, int.MaxValue);
        _recentKeyWindow = recentKeyWindow;
        _time = timeProvider;
        _openFile = openFile ?? OpenFileStream;
        _deleteFile = deleteFile ?? File.Delete;
        WriterId = resolvedWriterId;
        _log = logger is null ? null : new JsonlWriterLog(logger, timeProvider, resolvedWriterId);

        // The one buffer every line is built in, allocated once: the largest record an event can have, or MaxEventBytes if that is
        // smaller, plus the newline.
        _line = new byte[Math.Min(maxEventBytes, LargestRecordBytes) + 1];
        _windowOrder = new Queue<Web3AuditEvent>(Math.Min(recentKeyWindow, 256));

        if (!Directory.Exists(_directory))
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(_directory);
            }
            else
            {
                Directory.CreateDirectory(_directory, PrivateDirectoryMode);
            }
        }

        // The exclusive lock for the life of the writer. FileShare.None makes a second open of this file fail with an IOException.
        // Read and write, so that the open returns at once if the name is a pipe: for writing alone it waits for a reader.
        _lockFile = new FileStream(Path.Combine(_directory, LockFileName), PrivateFileOptions(FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 0));

        try
        {
            if (!_lockFile.CanSeek)
            {
                throw NotARegularFile(LockFileName);
            }

            InspectExistingFiles();
        }
        catch
        {
            _lockFile.Dispose();
            throw;
        }

        _log?.Report(TakeFaults());
    }

    /// <summary>
    /// The identity stamped on every receipt this writer issues. It also implements <see cref="IAuditWriter.WriterId"/>, so a host
    /// that holds the writer as an <see cref="IAuditWriter"/> reads the same value.
    /// </summary>
    public string WriterId { get; }

    /// <summary>
    /// Always <see cref="AuditWriterDurability.BestEffortPersistent"/>: lines survive the process once the operating system has
    /// them, but the writer does not establish durable commit. This implements <see cref="IAuditWriter.Durability"/>. The writer
    /// never returns <see cref="AuditReceiptStatus.Committed"/>.
    /// </summary>
    public AuditWriterDurability Durability => AuditWriterDurability.BestEffortPersistent;

    // The number of writes admitted and not finished. Tests read it to know that every waiter has arrived.
    internal int InFlightWrites => Volatile.Read(ref _inFlight);

    /// <summary>
    /// Appends one line for the event, unless an identical event was written recently, and returns one receipt. The call is
    /// synchronous and returns a completed <see cref="ValueTask{TResult}"/>.
    /// </summary>
    /// <param name="entry">The immutable event to append.</param>
    /// <param name="cancellationToken">A token honoured before the write starts. A write cannot be unwritten once its line is in the file.</param>
    /// <returns>
    /// A receipt bound to this writer and the exact event. <see cref="AuditReceiptStatus.Accepted"/> (<c>Retained</c> or
    /// <c>DuplicateRetry</c>); <see cref="AuditReceiptStatus.Failed"/> with <c>Cancelled</c>, <c>Conflict</c>, <c>EventTooLarge</c>,
    /// <c>Saturated</c> or <c>StorageUnavailable</c>, each meaning nothing was written by this append; or
    /// <see cref="AuditReceiptStatus.Unknown"/> when a failure during or after the write means the line may be in the file.
    /// Never <see cref="AuditReceiptStatus.Committed"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> is <see langword="null"/>.</exception>
    /// <exception cref="ObjectDisposedException">The writer has been disposed.</exception>
    public ValueTask<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        AuditReceiptStatus status;
        AuditReceiptReason reason;
        JsonlFaults faults = default;

        // Admission comes first and costs one compare-and-swap: a refused write builds nothing and touches no file.
        if (!TryAdmit())
        {
            Interlocked.Increment(ref _saturatedWrites);
            status = AuditReceiptStatus.Failed;
            reason = AuditReceiptReason.Saturated;
        }
        else
        {
            try
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    Interlocked.Increment(ref _cancelledWrites);
                    status = AuditReceiptStatus.Failed;
                    reason = AuditReceiptReason.Cancelled;
                }
                else
                {
                    // The size is computed once per event (with its fingerprint) and cached on it. Reading it here keeps the first
                    // computation outside the lock.
                    int size = entry.GetCanonicalEncodedSize();
                    lock (_gate)
                    {
                        ObjectDisposedException.ThrowIf(_disposed, this);
                        if (cancellationToken.IsCancellationRequested)
                        {
                            // The token was cancelled while this call waited for the lock, and nothing has been written yet.
                            Interlocked.Increment(ref _cancelledWrites);
                            status = AuditReceiptStatus.Failed;
                            reason = AuditReceiptReason.Cancelled;
                        }
                        else
                        {
                            (status, reason) = Append(entry, size);
                            faults = TakeFaults();
                        }
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        // After the lock and the admission slot are given back, so a slow logger holds up only its own caller.
        _log?.Report(faults);
        return ValueTask.FromResult(AuditReceipt.ForValidated(status, reason, WriterId, entry));
    }

    /// <summary>Returns a snapshot of the counters. It stays available after <see cref="Dispose"/>.</summary>
    public JsonlAuditWriterStatistics GetStatistics()
    {
        lock (_gate)
        {
            return new JsonlAuditWriterStatistics(
                _appendedEvents,
                _appendedBytes,
                _duplicateRetries,
                _rejectedConflicts,
                _rejectedOversized,
                Interlocked.Read(ref _saturatedWrites),
                Interlocked.Read(ref _cancelledWrites),
                _storageUnavailableWrites,
                _unknownWrites,
                _filesCreated,
                _expiredFiles,
                _expiredBytes,
                _quotaDeletedFiles,
                _quotaDeletedBytes,
                _deletionFailures,
                _incompleteTailsFound,
                _currentBytes,
                _totalBytes,
                _degraded);
        }
    }

    /// <summary>
    /// Waits for a write in progress, closes the current file and releases the directory lock. Further writes throw
    /// <see cref="ObjectDisposedException"/>. Calling it again does nothing. It never modifies a file.
    /// </summary>
    public void Dispose()
    {
        JsonlFaults faults;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            Volatile.Write(ref _disposed, true);
            CloseCurrent();
            _lockFile.Dispose();
            faults = TakeFaults();
        }

        _log?.Report(faults);
    }

    // Caller holds _gate (or is the constructor).
    private JsonlFaults TakeFaults()
    {
        JsonlFaults faults = _faults;
        _faults = default;
        return faults;
    }

    // Caller holds _gate (or is the constructor). Marks the writer degraded and notes why, for the log.
    private void Degrade(ref JsonlFault fault, Exception? error)
    {
        _degraded = true;
        if (_log is not null)
        {
            fault.Add(error);
        }
    }

    // True when the write may proceed: at most _maxInFlight writes (the one writing plus the waiting ones) are inside at once.
    private bool TryAdmit()
    {
        int current = Volatile.Read(ref _inFlight);
        while (current < _maxInFlight)
        {
            int seen = Interlocked.CompareExchange(ref _inFlight, current + 1, current);
            if (seen == current)
            {
                return true;
            }

            current = seen;
        }

        return false;
    }

    // Caller holds _gate.
    private (AuditReceiptStatus Status, AuditReceiptReason Reason) Append(Web3AuditEvent entry, int size)
    {
        if (_windowIndex.TryGetValue(entry, out WindowEntry remembered))
        {
            if (remembered.Event.Equals(entry))
            {
                _duplicateRetries++;
                return (AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry);
            }

            _rejectedConflicts++;
            return (AuditReceiptStatus.Failed, AuditReceiptReason.Conflict);
        }

        // The key is looked up first, then the size, as in the memory writer: an oversized event whose key was written is a conflict.
        if (size > _maxEventBytes)
        {
            _rejectedOversized++;
            return (AuditReceiptStatus.Failed, AuditReceiptReason.EventTooLarge);
        }

        int lineLength = size + 1;
        // _currentBytes never exceeds _maxFileBytes, so the subtraction cannot overflow (the sum could, near long.MaxValue).
        if (_current is null || lineLength > _maxFileBytes - _currentBytes)
        {
            if (!TryRotate())
            {
                // The new file could not be opened, so no byte of this line was written.
                _storageUnavailableWrites++;
                return (AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable);
            }
        }

        int length = AuditCanonicalEncoder.Write(entry, _line);
        _line[length] = (byte)'\n';
        try
        {
            _current!.Write(_line.AsSpan(0, length + 1));
            _current.Flush();
        }
#pragma warning disable CA1031 // Any failure once the write has begun is ambiguous: the line may be complete, partial or absent.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // Never retry on the same file and never trust it again: a partial line stays at the end of a closed file.
            AbandonCurrent();
            _unknownWrites++;
            Degrade(ref _faults.WriteFailed, ex);
            return (AuditReceiptStatus.Unknown, AuditReceiptReason.None);
        }

        _currentBytes += lineLength;
        _totalBytes += lineLength;
        _retentionIsCurrent = false; // the file now holds a line, so closing it changes the closed files
        _appendedEvents++;
        _appendedBytes += lineLength;
        Remember(entry);
        return (AuditReceiptStatus.Accepted, AuditReceiptReason.Retained);
    }

    // Caller holds _gate. A key enters the window only after its line was written, and it is remembered with the file that holds the
    // line, so that deleting the file can forget the key. The queue and the index always hold the same keys, one each.
    private void Remember(Web3AuditEvent entry)
    {
        while (_windowOrder.Count >= _recentKeyWindow)
        {
            _windowIndex.Remove(_windowOrder.Dequeue());
        }

        _windowOrder.Enqueue(entry);
        _windowIndex.Add(entry, new WindowEntry(entry, _currentName!));
    }

    // Caller holds _gate. Retention deleted these files, so the lines in them are gone: a key whose line was in one of them may not
    // answer a retry (DuplicateRetry) or a conflict. The survivors keep their order, and a freed place is not refilled by an old key.
    private void ForgetKeysIn(HashSet<string> deletedNames)
    {
        int count = _windowOrder.Count;
        for (int i = 0; i < count; i++)
        {
            Web3AuditEvent key = _windowOrder.Dequeue();
            if (deletedNames.Contains(_windowIndex[key].File))
            {
                _windowIndex.Remove(key);
            }
            else
            {
                _windowOrder.Enqueue(key);
            }
        }
    }

    // Caller holds _gate. Closes the current file, opens a new one, then enforces age and quota. Returns false only when the new file
    // could not be opened (nothing was written). A retention failure never fails the append.
    private bool TryRotate()
    {
        CloseCurrent();

        string path;
        Stream stream;
        try
        {
            path = NextFilePath();
            stream = _openFile(path);
        }
#pragma warning disable CA1031 // Nothing has been written, so every failure to open a file means the same thing: storage is unavailable.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // Not damage, so the writer is not degraded: only noted for the log.
            if (_log is not null)
            {
                _faults.StorageUnavailable.Add(ex);
            }

            return false;
        }

        _current = stream;
        _currentPath = path;
        _currentName = Path.GetFileName(path);
        _currentBytes = 0;
        _filesCreated++;

        // The closed files are as the last complete pass left them when the file before this one held no byte and was removed (a
        // failed write abandons its file, so a persistent failure would otherwise list the directory on every attempt). One of
        // them can still have expired since, because age depends on the time and not on what was written.
        if (!_retentionIsCurrent || _time.GetUtcNow().UtcDateTime - _oldestKeptWriteUtc > _maxFileAge)
        {
            EnforceRetention();
        }

        return true;
    }

    // Caller holds _gate. The current file is never in the list, so it is never deleted. A key whose line was in a deleted file is
    // forgotten, so no retry or conflict is decided from a line that is no longer on disk.
    private void EnforceRetention()
    {
        List<OwnFile> closed;
        try
        {
            closed = ListOwnFiles(_currentPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _deletionFailures++;
            Degrade(ref _faults.RetentionFailed, ex);
            return;
        }

        DateTime now = _time.GetUtcNow().UtcDateTime;
        HashSet<string> gone = new(StringComparer.Ordinal); // no longer on disk, whoever removed them
        List<OwnFile> kept = new(closed.Count);
        long keptBytes = 0;
        bool complete = true;
        foreach (OwnFile file in closed)
        {
            // Age is the last write, so a long-lived file that is still being filled is not expired by when it was created.
            if (now - file.LastWriteUtc > _maxFileAge)
            {
                Deletion deletion = Delete(file.Path);
                if (deletion != Deletion.Failed)
                {
                    gone.Add(file.Name);
                    if (deletion == Deletion.Deleted)
                    {
                        _expiredFiles++;
                        _expiredBytes += file.Length;
                    }

                    continue;
                }

                complete = false;
            }

            kept.Add(file);
            keptBytes += file.Length;
        }

        // The new current file may grow to MaxFileBytes, so the closed files must leave room for it. The constructor guarantees
        // MaxTotalBytes >= MaxFileBytes, so the subtraction cannot go below zero, and unlike keptBytes + MaxFileBytes it cannot
        // overflow. Oldest first, and stop at the first failure so a newer file is never deleted while an older one remains.
        long room = _maxTotalBytes - _maxFileBytes;
        int next = 0;
        while (next < kept.Count && keptBytes > room)
        {
            Deletion deletion = Delete(kept[next].Path);
            if (deletion == Deletion.Failed)
            {
                complete = false;
                break;
            }

            gone.Add(kept[next].Name);
            if (deletion == Deletion.Deleted)
            {
                _quotaDeletedFiles++;
                _quotaDeletedBytes += kept[next].Length;
                if (_log is not null)
                {
                    _faults.QuotaDeleted.Add(null);
                }
            }

            keptBytes -= kept[next].Length;
            next++;
        }

        if (gone.Count > 0)
        {
            ForgetKeysIn(gone);
        }

        _oldestKeptWriteUtc = DateTime.MaxValue; // nothing kept, nothing to expire
        for (int i = next; i < kept.Count; i++)
        {
            if (kept[i].LastWriteUtc < _oldestKeptWriteUtc)
            {
                _oldestKeptWriteUtc = kept[i].LastWriteUtc;
            }
        }

        _totalBytes = keptBytes;
        _retentionIsCurrent = complete;
    }

    // Retention never fails an append: a file that cannot be deleted is counted, marks the writer degraded and stays.
    private Deletion Delete(string path)
    {
        try
        {
            // File.Delete succeeds on a file that is not there, and a file another program removed is not one this writer deleted.
            // shortcut: a removal between this check and the deletion is still counted, upgrade when .NET has a delete that tells.
            _ = File.GetAttributes(path);
            _deleteFile(path);
            return Deletion.Deleted;
        }
        catch (FileNotFoundException)
        {
            return Deletion.AlreadyGone;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _deletionFailures++;
            Degrade(ref _faults.RetentionFailed, ex);
            return Deletion.Failed;
        }
    }

    // Caller holds _gate. Closes the current file for good after a failed write. A file that holds no byte is evidence of nothing, so
    // it is removed: a persistent failure would otherwise leave one empty file per attempt. A file that holds any byte stays, whatever
    // the writer believes it wrote: it may be the only copy of an event or end in a partial line, and it is never touched.
    private void AbandonCurrent()
    {
        string? path = _currentPath;
        CloseCurrent();
        if (path is null)
        {
            return;
        }

        bool removed = false;
        try
        {
            // Read after the close, which flushed what the stream still held: this is what is on disk, not what the writer counted.
            removed = new FileInfo(path).Length == 0 && Delete(path) != Deletion.Failed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The length could not be read, so it cannot be said to be empty: the file stays.
        }

        if (!removed)
        {
            _retentionIsCurrent = false;
        }
    }

    // Caller holds _gate (or is the constructor). Closes without ever failing the caller.
    private void CloseCurrent()
    {
        Stream? stream = _current;
        _current = null;
        _currentPath = null;
        _currentName = null;
        _currentBytes = 0;
        if (stream is null)
        {
            return;
        }

        try
        {
            stream.Dispose();
        }
#pragma warning disable CA1031 // A close that fails leaves the file as it is. It is reported as damage, never thrown.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Degrade(ref _faults.CloseFailed, ex);
        }
    }

    // The constructor: report an incomplete tail on the newest file, never touch it, and count what is on disk.
    private void InspectExistingFiles()
    {
        List<OwnFile> files = ListOwnFiles(null);
        _totalBytes = files.Sum(f => f.Length);
        if (files.Count == 0)
        {
            return;
        }

        // New files at the same timestamp take suffixes above the highest one that exists, so a suffix retention freed is not reused.
        OwnFile newest = files[^1];
        _lastStamp = newest.Stamp;
        _lastSequence = long.TryParse(newest.Sequence, NumberStyles.None, CultureInfo.InvariantCulture, out long sequence) ? sequence : long.MaxValue;
        if (newest.Length == 0)
        {
            return;
        }

        bool? complete = null;
        try
        {
            complete = EndsWithNewline(newest.Path, newest.Length);
            if (complete == false)
            {
                _incompleteTailsFound++;
                Degrade(ref _faults.IncompleteTail, null);
            }
        }
        catch (FileNotFoundException)
        {
            // Removed by another program since it was listed: left out, as the listing leaves such a file out.
            _totalBytes -= newest.Length;
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not being able to read the tail means it cannot be said to be complete.
            Degrade(ref _faults.IncompleteTail, ex);
            return;
        }

        if (complete is null)
        {
            throw NotARegularFile(newest.Name);
        }
    }

    // True when the file ends with a newline, false when it does not and null when it cannot be sought: a pipe or another special
    // file. Opening a pipe for reading waits for a writer, for ever if none comes. A pipe under an audit name is listed with no
    // length and is never opened, but a link is listed with a length of its own and can lead to one, so a link is opened for
    // reading and writing, which does not wait.
    // shortcut: a file swapped for a pipe between these calls, or a device that makes its opener wait, still blocks, upgrade when
    // .NET can open a file without waiting.
    private static bool? EndsWithNewline(string path, long length)
    {
        FileAccess access = new FileInfo(path).LinkTarget is null ? FileAccess.Read : FileAccess.ReadWrite;
        using FileStream stream = new(path, FileMode.Open, access, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
        if (!stream.CanSeek)
        {
            return null;
        }

        Span<byte> last = stackalloc byte[1];
        return RandomAccess.Read(stream.SafeFileHandle, last, length - 1) == 1 && last[0] == (byte)'\n';
    }

    private static IOException NotARegularFile(string name) =>
        new($"'{name}' in the audit directory is, or leads to, a named pipe or another file that cannot be sought, so the writer does not use the directory.");

    // The audit files this writer recognises by name, oldest first: by the UTC creation time in the name, then by the sequence number
    // as a number (so a seven-digit suffix follows a six-digit one).
    private List<OwnFile> ListOwnFiles(string? exclude)
    {
        List<OwnFile> files = [];
        foreach (FileInfo info in new DirectoryInfo(_directory).EnumerateFiles("audit-*.jsonl"))
        {
            Match match = OwnFileName().Match(info.Name);
            if (match.Success && !string.Equals(info.FullName, exclude, StringComparison.Ordinal))
            {
                try
                {
                    files.Add(new OwnFile(info.Name, info.FullName, info.Length, LastWriteUtc(info), match.Groups["stamp"].Value, match.Groups["sequence"].Value));
                }
                catch (FileNotFoundException)
                {
                    // Removed by another program after it was listed: there is nothing to count or delete.
                }
            }
        }

        files.Sort(CompareOwnFiles);
        return files;
    }

    // A file system with 64-bit times can hold one that DateTime cannot, which .NET reports by throwing. Such a time says nothing
    // about age, so the file never expires by it: it is counted, and the quota takes it in name order like any other.
    private static DateTime LastWriteUtc(FileInfo info)
    {
        try
        {
            return info.LastWriteTimeUtc;
        }
        catch (ArgumentOutOfRangeException)
        {
            return DateTime.MaxValue;
        }
    }

    private static int CompareOwnFiles(OwnFile a, OwnFile b)
    {
        int byStamp = string.CompareOrdinal(a.Stamp, b.Stamp);
        if (byStamp != 0)
        {
            return byStamp;
        }

        // The sequences are digits, so compare them as numbers without parsing (any length): fewer digits after the leading zeros is
        // smaller. The same number with different padding falls back to the text, so the order is total.
        ReadOnlySpan<char> x = a.Sequence.AsSpan().TrimStart('0');
        ReadOnlySpan<char> y = b.Sequence.AsSpan().TrimStart('0');
        int byLength = x.Length.CompareTo(y.Length);
        if (byLength != 0)
        {
            return byLength;
        }

        int byValue = x.SequenceCompareTo(y);
        return byValue != 0 ? byValue : string.CompareOrdinal(a.Sequence, b.Sequence);
    }

    // Caller holds _gate. The sequence number keeps files started in the same millisecond apart, and ordered, including those of a
    // later writer: within one timestamp it starts above the highest suffix that exists, so retention deleting the oldest file by name
    // never deletes a newer file first. A different timestamp starts again at zero.
    private string NextFilePath()
    {
        string stamp = _time.GetUtcNow().UtcDateTime.ToString(FileNameFormat, CultureInfo.InvariantCulture);
        long sequence = 0;
        if (string.Equals(stamp, _lastStamp, StringComparison.Ordinal))
        {
            if (_lastSequence == long.MaxValue)
            {
                throw new IOException("No unused audit file name was found.");
            }

            sequence = _lastSequence + 1;
        }

        for (int attempt = 0; attempt < 1000; attempt++)
        {
            string path = Path.Combine(_directory, string.Create(CultureInfo.InvariantCulture, $"audit-{stamp}-{sequence:D6}.jsonl"));
            if (!File.Exists(path))
            {
                _lastStamp = stamp;
                _lastSequence = sequence;
                return path;
            }

            if (sequence == long.MaxValue)
            {
                break;
            }

            sequence++;
        }

        throw new IOException("No unused audit file name was found.");
    }

    private static FileStream OpenFileStream(string path) => new(path, PrivateFileOptions(FileMode.CreateNew, FileAccess.Write, FileShare.Read, bufferSize: 4096));

    // A file this writer creates is readable and writable by its owner only on Unix. On Windows it inherits the directory's ACL.
    private static FileStreamOptions PrivateFileOptions(FileMode mode, FileAccess access, FileShare share, int bufferSize)
    {
        FileStreamOptions options = new() { Mode = mode, Access = access, Share = share, BufferSize = bufferSize };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = PrivateFileMode;
        }

        return options;
    }

    [GeneratedRegex(@"^audit-(?<stamp>[0-9]{8}T[0-9]{9}Z)-(?<sequence>[0-9]{6,})\.jsonl\z", RegexOptions.CultureInvariant)]
    private static partial Regex OwnFileName();

    private enum Deletion
    {
        Deleted,
        AlreadyGone,
        Failed,
    }

    private readonly record struct OwnFile(string Name, string Path, long Length, DateTime LastWriteUtc, string Stamp, string Sequence);

    // A key in the recent-key window, with the event (for the content check) and the name of the file that holds its line.
    private readonly record struct WindowEntry(Web3AuditEvent Event, string File);
}
