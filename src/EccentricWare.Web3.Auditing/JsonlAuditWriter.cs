using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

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
/// On Unix a directory that its group or others may write to is refused, because they could remove or replace the files;
/// <see cref="JsonlAuditWriterOptions.AllowGroupWritableDirectory"/> allows the group's permission. Ownership, access control lists
/// and the directories above it are not checked, and neither are Windows permissions.
/// </para>
/// <para>
/// The number that ends a file name, not the timestamp before it, orders the files: each new file gets one above the greatest that
/// the writer found at start or has used, so the quota deletes and the start-up check reads by the order of writing even when the
/// system clock has stepped backwards. Age expiry compares file modification times with the clock, and so relies on it.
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
/// <see cref="JsonlAuditWriterStatistics.IsDegraded"/>. An empty file that cannot be removed is written to by the next write
/// instead, if it is still as it was left, so that failing deletions do not leave one file for each attempt. There is no
/// back-off.
/// </para>
/// <para>
/// A written line is never modified. A reader skips an incomplete last line and collapses duplicate lines by scope and event
/// ID, because deduplication covers only a bounded window of recent keys. A key leaves the window when retention deletes the file
/// that holds its line, so a retry of an event whose only copy was deleted is a new write.
/// </para>
/// <para>
/// The constructor rebuilds the window from the newest files, so a retry after a restart is still recognised. It takes at most
/// <see cref="JsonlAuditWriterOptions.RecentKeyWindow"/> keys, the newest line of a key winning, and reads from at most as many
/// files, from their ends, at most 4,097 bytes for each key of the window and never more than
/// <see cref="JsonlAuditWriterOptions.MaxTotalBytes"/> in all. It takes only a complete line that is exactly what this version
/// writes for a valid event, and skips every other line, a link and a file it cannot read, without reporting them.
/// </para>
/// <para>
/// On Unix each write first checks that the open file is still at its name, with the length the writer gave it. If another program
/// has removed, renamed, truncated or replaced it, the writer closes it, leaves it as it is, forgets the keys of its lines, reports
/// <see cref="JsonlAuditWriterStatistics.IsDegraded"/> and <see cref="JsonlAuditWriterStatistics.OpenFilesChanged"/>, and writes
/// to a new file. The lines of the old file may be lost, and a change made while a write is in progress can lose that write's line.
/// A truncation that lands between the check and the write is never detected: the write extends the file back to the length
/// expected, so the line sits behind NUL bytes, the earlier lines are lost, their keys are kept and nothing is reported.
/// Keep rotation and clean-up tools away from the files all the same. On Windows the writer shares the open file for reading only
/// and makes no such check.
/// </para>
/// <para>
/// With <see cref="JsonlAuditWriterOptions.Logger"/> set, it logs a warning when a write or a close fails or it starts over an
/// incomplete or unreadable tail (each degrades it, and being degraded is not warned about again), when retention fails, when the
/// quota deletes a file (not when a file expires by age), when it finds its open file changed and when a write is refused as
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

    // How much of a file is held at once while the recent-key window is rebuilt. More than the longest line there is.
    private const int RebuildReadBytes = 64 * 1024;

    private static readonly UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly UnixFileMode PrivateDirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly Lock _gate = new();

    // Guards _published alone, and no I/O happens under it, so statistics can be read while a write is stuck under _gate.
    private readonly Lock _publishedGate = new();
    private readonly string _directory;
    private readonly int _maxEventBytes;
    private readonly long _maxFileBytes;
    private readonly long _maxTotalBytes;
    private readonly TimeSpan _maxFileAge;
    private readonly int _recentKeyWindow;
    private readonly TimeProvider _time;
    private readonly Func<string, FileMode, (Stream Stream, SafeFileHandle Handle)> _openFile;
    private readonly Action<string> _deleteFile;
    private readonly byte[] _line;
    private readonly FileStream _lockFile;
    private readonly Queue<Web3AuditEvent> _windowOrder;
    private readonly Dictionary<Web3AuditEvent, WindowEntry> _windowIndex = new(AuditEventKeyComparer.Instance);

    // Null without a logger, and then no fault is gathered either.
    private readonly JsonlWriterLog? _log;

    private Stream? _current;
    private FileInfo? _currentFile; // the open file's name, asked about it before each write
    private SafeFileHandle? _currentHandle; // and the open file itself
    private string? _currentPath;
    private string? _currentName;
    private string? _emptyPath; // an abandoned file that holds no byte and could not be removed: the next one to write to
    private UnixFileMode _emptyMode; // and the mode it had while the writer held it, which some mounts fix for every file
    private long _lastSequence = -1; // the greatest number in a file name, found at start or used since
    private bool _retentionIsCurrent;
    private DateTime _oldestKeptWriteUtc; // of the files the last pass kept, so the first that can expire
    private bool _disposed;
    private JsonlFaults _faults;

    // Used without the lock, as are the next two counters: those writes are refused before they need it. It holds the one write
    // that is writing and the ones that wait for it.
    private AdmissionGate _admission;
    private long _saturatedWrites;
    private long _cancelledWrites;

    private JsonlCounters _counters; // under _gate
    private JsonlCounters _published; // under _publishedGate: _counters as the last operation that finished left them

    /// <summary>Creates a writer that owns <see cref="JsonlAuditWriterOptions.DirectoryPath"/>. The options are validated and copied.</summary>
    /// <param name="options">The directory, limits and identity.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A limit is out of range: <see cref="JsonlAuditWriterOptions.MaxEventBytes"/> below <see cref="MemoryAuditWriterOptions.MinimumEventBytes"/>, <see cref="JsonlAuditWriterOptions.MaxFileBytes"/> below <see cref="JsonlAuditWriterOptions.MaxEventBytes"/> plus one, <see cref="JsonlAuditWriterOptions.MaxTotalBytes"/> below <see cref="JsonlAuditWriterOptions.MaxFileBytes"/>, a non-positive <see cref="JsonlAuditWriterOptions.MaxFileAge"/> or <see cref="JsonlAuditWriterOptions.RecentKeyWindow"/>, or a negative <see cref="JsonlAuditWriterOptions.MaxWaitingWrites"/>.</exception>
    /// <exception cref="ArgumentException"><see cref="JsonlAuditWriterOptions.DirectoryPath"/> is empty or white space, or <see cref="JsonlAuditWriterOptions.WriterId"/> violates the identifier allowlist.</exception>
    /// <exception cref="IOException">Another writer owns the directory, or the directory or its lock file could not be created or read (on a read-only file system, for one), or on Unix others may write to the directory, or its group may and <see cref="JsonlAuditWriterOptions.AllowGroupWritableDirectory"/> is <see langword="false"/>, or the lock file, or a link under the newest audit name that is not empty, is or leads to a named pipe or another file that cannot be sought.</exception>
    /// <exception cref="UnauthorizedAccessException">The process may not reach, create, use or list the directory, or may not both read and write an existing lock file, or a named pipe or a link to one at its name.</exception>
    /// <remarks>On Unix, the message of an exception for a permission, a read-only file system or a pipe holds the full path concerned and says what to do.</remarks>
    public JsonlAuditWriter(JsonlAuditWriterOptions options)
        : this(options, TimeProvider.System, null, null)
    {
    }

    // The two delegates are test seams: a test replaces how a file is opened or deleted to make a write fail after it began, which
    // a real file system cannot do on demand. Production passes null and gets FileStream and File.Delete.
    internal JsonlAuditWriter(JsonlAuditWriterOptions options, TimeProvider timeProvider, Func<string, FileMode, (Stream Stream, SafeFileHandle Handle)>? openFile, Action<string>? deleteFile)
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
        bool allowGroupWritable = options.AllowGroupWritableDirectory;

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
        _admission = new AdmissionGate((int)Math.Min((long)maxWaitingWrites + 1, int.MaxValue));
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
            CreateDirectory();
        }

        // Whoever may write to the directory may remove or replace the files in it, whatever the files' own modes.
        if (!OperatingSystem.IsWindows())
        {
            UnixFileMode mode = File.GetUnixFileMode(_directory);
            UnixFileMode refused = allowGroupWritable ? UnixFileMode.OtherWrite : UnixFileMode.OtherWrite | UnixFileMode.GroupWrite;
            if ((mode & refused) != 0)
            {
                throw JsonlRefusals.WritableDirectory(_directory, mode, options.AllowGroupWritableDirectory);
            }
        }

        _lockFile = OpenLockFile();

        try
        {
            if (!_lockFile.CanSeek)
            {
                throw JsonlRefusals.NotARegularFile(Path.Combine(_directory, LockFileName));
            }

            InspectExistingFiles();
            Publish();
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
    internal int InFlightWrites => _admission.Inside;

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
        if (!_admission.TryEnter())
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
                            Publish();
                            faults = TakeFaults();
                        }
                    }
                }
            }
            finally
            {
                _admission.Leave();
            }
        }

        // After the lock and the admission slot are given back, so a slow logger holds up only its own caller.
        _log?.Report(faults);
        return ValueTask.FromResult(AuditReceipt.ForValidated(status, reason, WriterId, entry));
    }

    /// <summary>
    /// Returns a snapshot of the counters. It does not wait for a write or a retention pass, however long its file I/O takes: the
    /// values are those the last operation that finished left, all of one moment, except <see cref="JsonlAuditWriterStatistics.SaturatedWrites"/>
    /// and <see cref="JsonlAuditWriterStatistics.CancelledWrites"/>, which are current. It reads no file, and it stays available
    /// after <see cref="Dispose"/>.
    /// </summary>
    public JsonlAuditWriterStatistics GetStatistics()
    {
        JsonlCounters counters;
        lock (_publishedGate)
        {
            counters = _published;
        }

        return new JsonlAuditWriterStatistics(counters, Interlocked.Read(ref _saturatedWrites), Interlocked.Read(ref _cancelledWrites));
    }

    /// <summary>
    /// Waits for a write in progress, closes the current file and releases the directory lock. Further writes throw
    /// <see cref="ObjectDisposedException"/>. Calling it again does nothing. It never modifies a file. On Unix it first checks
    /// the open file as a write does, so a file that another program removed or changed after the last write is still reported.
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
            if (_current is not null && !OpenFileIsInPlace())
            {
                LeaveChangedFile();
            }

            CloseCurrent();
            _lockFile.Dispose();
            Publish();
            faults = TakeFaults();
        }

        _log?.Report(faults);
    }

    // Caller holds _gate (or is the constructor). A copy, and nothing that can block.
    private void Publish()
    {
        lock (_publishedGate)
        {
            _published = _counters;
        }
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
        _counters.IsDegraded = true;
        if (_log is not null)
        {
            fault.Add(error);
        }
    }

    // Caller holds _gate.
    private (AuditReceiptStatus Status, AuditReceiptReason Reason) Append(Web3AuditEvent entry, int size)
    {
        // Before anything is answered from the recent-key window: a key whose line was in a file that is gone is forgotten first.
        if (_current is not null && !OpenFileIsInPlace())
        {
            LeaveChangedFile();
        }

        if (_windowIndex.TryGetValue(entry, out WindowEntry remembered))
        {
            if (remembered.Event.Equals(entry))
            {
                _counters.DuplicateRetries++;
                return (AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry);
            }

            _counters.RejectedConflicts++;
            return (AuditReceiptStatus.Failed, AuditReceiptReason.Conflict);
        }

        // The key is looked up first, then the size, as in the memory writer: an oversized event whose key was written is a conflict.
        if (size > _maxEventBytes)
        {
            _counters.RejectedOversized++;
            return (AuditReceiptStatus.Failed, AuditReceiptReason.EventTooLarge);
        }

        int lineLength = size + 1;
        // CurrentBytes never exceeds _maxFileBytes, so the subtraction cannot overflow (the sum could, near long.MaxValue).
        if (_current is null || lineLength > _maxFileBytes - _counters.CurrentBytes)
        {
            if (!TryRotate())
            {
                // The new file could not be opened, so no byte of this line was written.
                _counters.StorageUnavailableWrites++;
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
            _counters.UnknownWrites++;
            Degrade(ref _faults.WriteFailed, ex);
            return (AuditReceiptStatus.Unknown, AuditReceiptReason.None);
        }

        _counters.CurrentBytes += lineLength;
        _counters.TotalBytes += lineLength;
        _retentionIsCurrent = false; // the file now holds a line, so closing it changes the closed files
        _counters.AppendedEvents++;
        _counters.AppendedBytes += lineLength;
        Remember(entry);
        return (AuditReceiptStatus.Accepted, AuditReceiptReason.Retained);
    }

    // Caller holds _gate (the file is open). False when the name no longer leads to the file this writer has open, with the bytes
    // it wrote there: another program removed, renamed, truncated, extended or replaced it, or that cannot be told. One look at the
    // name and one at the handle, and no allocation. On Windows the handle shares neither deletion nor writing.
    // shortcut: a file put at the name with the same length and modification time (a copy that kept the time) passes for the open
    // one, upgrade when .NET can tell whether a name and a handle are one file.
    // shortcut: a truncation between this look and the write is never seen, because the write extends the file back to the length
    // expected, upgrade when a host needs truncation by another program reported.
    private bool OpenFileIsInPlace()
    {
        if (OperatingSystem.IsWindows())
        {
            return true;
        }

        try
        {
            _currentFile!.Refresh();
            return _currentFile.Exists
                && _currentFile.Length == _counters.CurrentBytes
                && _currentFile.LastWriteTimeUtc == File.GetLastWriteTimeUtc(_currentHandle!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    // Caller holds _gate. The file is not written to again and is left as it is. Its lines may be gone, so their keys are forgotten
    // and a retry writes them again. It holds a line, so the next rotation reads the directory again.
    private void LeaveChangedFile()
    {
        HashSet<string> name = new(StringComparer.Ordinal) { _currentName! };
        CloseCurrent();
        ForgetKeysIn(name);
        _counters.OpenFilesChanged++;
        Degrade(ref _faults.OpenFileChanged, null);
    }

    // Caller holds _gate. A key enters the window only after its line was written (or, at start, was read from a file), and it is
    // remembered with the file that holds the line, so that deleting the file can forget the key. The queue and the index always
    // hold the same keys, one each.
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

        string? path = _emptyPath;
        if (path is null || !TryReopenEmptyFile(path, out Stream? stream, out SafeFileHandle? handle))
        {
            try
            {
                path = NextFilePath();
                (stream, handle) = _openFile(path, FileMode.CreateNew);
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

            _counters.FilesCreated++;
            if (_emptyPath is not null)
            {
                _retentionIsCurrent = false; // the file left behind is not what was left, so look at the directory again
            }
        }

        _emptyPath = null;
        _current = stream;
        _currentHandle = handle;
        _currentFile = new FileInfo(path);
        _currentPath = path;
        _currentName = Path.GetFileName(path);
        _counters.CurrentBytes = 0;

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
            _counters.DeletionFailures++;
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
                        _counters.ExpiredFiles++;
                        _counters.ExpiredBytes += file.Length;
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
                _counters.QuotaDeletedFiles++;
                _counters.QuotaDeletedBytes += kept[next].Length;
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

        _counters.TotalBytes = keptBytes;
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
            _counters.DeletionFailures++;
            Degrade(ref _faults.RetentionFailed, ex);
            return Deletion.Failed;
        }
    }

    // Caller holds _gate. Closes the current file after a failed write. A file that holds no byte is evidence of nothing, so it is
    // removed: a persistent failure would otherwise leave one empty file per attempt. One that cannot be removed is written to next,
    // for the same reason. A file that holds any byte stays, whatever the writer believes it wrote: it may be the only copy of an
    // event or end in a partial line, and it is never touched again.
    private void AbandonCurrent()
    {
        string? path = _currentPath;
        if (path is null)
        {
            return;
        }

        UnixFileMode mode = CurrentFileMode();
        CloseCurrent();

        try
        {
            // Read after the close, which flushed what the stream still held: this is what is on disk, not what the writer counted.
            if (new FileInfo(path).Length == 0)
            {
                if (Delete(path) == Deletion.Failed)
                {
                    _emptyPath = path;
                    _emptyMode = mode;
                }

                return; // no closed file is any different
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The length could not be read, so it cannot be said to be empty: the file stays.
        }

        _retentionIsCurrent = false;
    }

    // Caller holds _gate (the file is open). Where it cannot be told, or on Windows, nothing beyond the writer's own mode.
    private UnixFileMode CurrentFileMode()
    {
        try
        {
            return OperatingSystem.IsWindows() ? PrivateFileMode : File.GetUnixFileMode(_currentHandle!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return PrivateFileMode;
        }
    }

    // Caller holds _gate. Opens the empty file that could not be removed, only if it still holds no byte, is no link (a line
    // written through one would not be in this directory) and, on Unix, lets no one else do more with it than the writer's own
    // files do. It is opened for reading and writing, which does not wait for a pipe.
    private bool TryReopenEmptyFile(string path, [NotNullWhen(true)] out Stream? stream, [NotNullWhen(true)] out SafeFileHandle? handle)
    {
        stream = null;
        handle = null;
        try
        {
            if (new FileInfo(path).LinkTarget is not null)
            {
                return false;
            }

            (stream, handle) = _openFile(path, FileMode.Open);
            if (RandomAccess.GetLength(handle) == 0 && (OperatingSystem.IsWindows() || (File.GetUnixFileMode(handle) & ~(PrivateFileMode | _emptyMode)) == 0))
            {
                return true;
            }
        }
#pragma warning disable CA1031 // Whatever stops it, another file is opened instead.
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        try
        {
            stream?.Dispose();
        }
#pragma warning disable CA1031 // Nothing was written through it.
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        stream = null;
        handle = null;
        return false;
    }

    // Caller holds _gate (or is the constructor). Closes without ever failing the caller.
    private void CloseCurrent()
    {
        Stream? stream = _current;
        _current = null;
        _currentFile = null;
        _currentHandle = null;
        _currentPath = null;
        _currentName = null;
        _counters.CurrentBytes = 0;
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

    // The constructor. A missing parent is created with the system default mode; only the directory itself is restricted.
    private void CreateDirectory()
    {
        try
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
        catch (UnauthorizedAccessException ex) when (!OperatingSystem.IsWindows())
        {
            throw JsonlRefusals.DirectoryNotReached(_directory, ex);
        }
        catch (IOException ex) when (JsonlRefusals.IsReadOnlyFileSystem(ex))
        {
            throw JsonlRefusals.ReadOnlyDirectory(_directory, ex);
        }
    }

    // The constructor: the exclusive lock for the life of the writer. FileShare.None makes a second open of this file fail with an
    // IOException. Read and write, so that the open returns at once if the name is a pipe: for writing alone it waits for a reader.
    private FileStream OpenLockFile()
    {
        string path = Path.Combine(_directory, LockFileName);
        try
        {
            return new FileStream(path, PrivateFileOptions(FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 0));
        }
        catch (UnauthorizedAccessException ex) when (!OperatingSystem.IsWindows())
        {
            throw JsonlRefusals.LockFileDenied(_directory, path, ex);
        }
        catch (IOException ex) when (JsonlRefusals.IsReadOnlyFileSystem(ex))
        {
            throw JsonlRefusals.ReadOnlyLockFile(_directory, path, ex);
        }
    }

    // The constructor: count what is on disk, report an incomplete tail and rebuild the recent-key window. Nothing is modified.
    private void InspectExistingFiles()
    {
        List<OwnFile> files;
        try
        {
            files = ListOwnFiles(null);
        }
        catch (UnauthorizedAccessException ex) when (!OperatingSystem.IsWindows())
        {
            throw JsonlRefusals.NotListed(_directory, ex);
        }

        _counters.TotalBytes = files.Sum(f => f.Length);

        // New files take numbers above the greatest one that exists, whatever its timestamp.
        _lastSequence = GreatestSequence(files);
        CheckNewestTail(files);
        RebuildWindow(files);
    }

    // The newest file that holds a byte. An empty one (left by a crash, or by a deletion that failed) says nothing about the file
    // written before it, and neither does a link that leads to nothing.
    private void CheckNewestTail(List<OwnFile> files)
    {
        for (int i = files.Count - 1; i >= 0; i--)
        {
            OwnFile file = files[i];
            if (file.Length == 0)
            {
                continue;
            }

            Tail tail;
            try
            {
                tail = ReadTail(file.Path);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Removed by another program since it was listed: left out, as the listing leaves such a file out. A link that
                // leads nowhere is still there and holds nothing, so like an empty file it says nothing about the one before it.
                _counters.TotalBytes -= file.Length;
                if (new FileInfo(file.Path).LinkTarget is null)
                {
                    return;
                }

                continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not being able to read the tail means it cannot be said to be complete.
                Degrade(ref _faults.IncompleteTail, ex);
                return;
            }

            switch (tail)
            {
                case Tail.NotSeekable:
                    throw JsonlRefusals.NotARegularFile(file.Path);
                case Tail.Empty: // a link to an empty file: it is listed with the length of the link
                    continue;
                case Tail.Incomplete:
                    _counters.IncompleteTailsFound++;
                    Degrade(ref _faults.IncompleteTail, null);
                    return;
                default:
                    return;
            }
        }
    }

    // The constructor. Fills the recent-key window with the newest keys on disk, so that a retry after a restart is recognised. The
    // files are read newest first and each from its end, so the newest line of a key is the one remembered, which is what the writer
    // that wrote them held. Whatever the files hold, the options bound the work: the files opened and the keys kept by the window,
    // and the bytes read by the window's longest lines and by the quota. A file that cannot be read is left out: its keys are
    // unknown, as all were before the window was rebuilt.
    private void RebuildWindow(List<OwnFile> files)
    {
        long bytesLeft = Math.Min((long)_recentKeyWindow * (LargestRecordBytes + 1), _maxTotalBytes);
        int filesLeft = _recentKeyWindow;
        List<Web3AuditEvent> newestFirst = [];
        byte[]? buffer = null;
        for (int i = files.Count - 1; i >= 0 && filesLeft > 0 && bytesLeft > 0 && _windowIndex.Count < _recentKeyWindow; i--)
        {
            if (files[i].Length == 0)
            {
                continue;
            }

            filesLeft--;
            try
            {
                ReadKeys(files[i], buffer ??= new byte[RebuildReadBytes], ref bytesLeft, newestFirst);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Unreadable, gone or shorter than it was: what was taken from it before this was read from the file.
            }
        }

        for (int i = newestFirst.Count - 1; i >= 0; i--)
        {
            _windowOrder.Enqueue(newestFirst[i]); // oldest first out
        }
    }

    // Takes the keys of one file's complete lines, last line first. A line is what lies between two newlines, or before the first
    // one; what follows the last newline is an incomplete line.
    private void ReadKeys(OwnFile file, byte[] buffer, ref long bytesLeft, List<Web3AuditEvent> newestFirst)
    {
        // The writer makes no link, so a line behind one is not in a file of this directory.
        if (new FileInfo(file.Path).LinkTarget is not null)
        {
            return;
        }

        using FileStream stream = new(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
        if (!stream.CanSeek)
        {
            return;
        }

        long start = stream.Length; // the offset in the file of buffer[0]
        int held = 0; // bytes at the start of the buffer whose line is not taken yet
        bool ended = false; // those bytes are followed by a newline
        bool tooLong = false; // they are the start of a line longer than any the writer writes
        while (start > 0 && bytesLeft > 0 && _windowIndex.Count < _recentKeyWindow)
        {
            int count = (int)Math.Min(Math.Min(buffer.Length - held, start), bytesLeft);
            start -= count;
            bytesLeft -= count;
            buffer.AsSpan(0, held).CopyTo(buffer.AsSpan(count));
            stream.Position = start;
            stream.ReadExactly(buffer, 0, count);
            held += count;

            int newline;
            while ((newline = buffer.AsSpan(0, held).LastIndexOf((byte)'\n')) >= 0)
            {
                if (ended && !tooLong)
                {
                    TakeKey(buffer.AsSpan(newline + 1, held - newline - 1), file.Name, newestFirst);
                }

                ended = true;
                tooLong = false;
                held = newline;
            }

            if (tooLong || held > LargestRecordBytes)
            {
                tooLong = true;
                held = 0;
            }
        }

        if (start == 0 && ended && !tooLong)
        {
            TakeKey(buffer.AsSpan(0, held), file.Name, newestFirst);
        }
    }

    // The parser accepts only the bytes this writer writes for a valid event.
    private void TakeKey(ReadOnlySpan<byte> line, string file, List<Web3AuditEvent> newestFirst)
    {
        if (_windowIndex.Count < _recentKeyWindow
            && AuditCanonicalParser.Parse(line, out Web3AuditEvent? entry) == AuditRecordParseResult.Parsed
            && _windowIndex.TryAdd(entry!, new WindowEntry(entry!, file)))
        {
            newestFirst.Add(entry!);
        }
    }

    // Of files in the order ListOwnFiles gives. long.MaxValue also stands for a number too great to count past, and -1 for none.
    private static long GreatestSequence(List<OwnFile> files) =>
        files.Count == 0 ? -1
        : long.TryParse(files[^1].Sequence, NumberStyles.None, CultureInfo.InvariantCulture, out long sequence) ? sequence
        : long.MaxValue;

    // How the file ends. Opening a pipe for reading waits for a writer, for ever if none comes. A pipe under an audit name is listed
    // with no length and is never opened, but a link is listed with a length of its own and can lead to one, so a link is opened for
    // reading and writing, which does not wait. The length is the open file's, not the listed one, which for a link is the link's.
    // shortcut: a file swapped for a pipe between the listing and an open, here or while the window is rebuilt, or a device that
    // makes its opener wait, still blocks, upgrade when .NET can open a file without waiting.
    private static Tail ReadTail(string path)
    {
        FileAccess access = new FileInfo(path).LinkTarget is null ? FileAccess.Read : FileAccess.ReadWrite;
        using FileStream stream = new(path, FileMode.Open, access, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
        if (!stream.CanSeek)
        {
            return Tail.NotSeekable;
        }

        long length = stream.Length;
        if (length == 0)
        {
            return Tail.Empty;
        }

        Span<byte> last = stackalloc byte[1];
        return RandomAccess.Read(stream.SafeFileHandle, last, length - 1) == 1 && last[0] == (byte)'\n' ? Tail.Complete : Tail.Incomplete;
    }

    // The audit files this writer recognises by name, oldest first: by the sequence number as a number (so a seven-digit suffix
    // follows a six-digit one), then by the UTC creation time in the name. The clock can step backwards; the sequence does not.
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
        if (byValue != 0)
        {
            return byValue;
        }

        // One number twice: files of version 0.1.0, which started at zero for every timestamp.
        int byStamp = string.CompareOrdinal(a.Stamp, b.Stamp);
        return byStamp != 0 ? byStamp : string.CompareOrdinal(a.Sequence, b.Sequence);
    }

    // Caller holds _gate. The number is one above the greatest found at start or used since, so it orders the files whatever the
    // clock does: retention deleting the oldest file by name never deletes a newer one first.
    private string NextFilePath()
    {
        string stamp = _time.GetUtcNow().UtcDateTime.ToString(FileNameFormat, CultureInfo.InvariantCulture);

        // No number can follow this one. The file that had it may have been removed since, so look again.
        if (_lastSequence == long.MaxValue)
        {
            _lastSequence = GreatestSequence(ListOwnFiles(null));
        }

        long sequence = _lastSequence;
        for (int attempt = 0; attempt < 1000 && sequence < long.MaxValue; attempt++)
        {
            sequence++;
            string path = Path.Combine(_directory, string.Create(CultureInfo.InvariantCulture, $"audit-{stamp}-{sequence:D6}.jsonl"));
            if (!File.Exists(path))
            {
                _lastSequence = sequence;
                return path;
            }
        }

        throw new IOException("No unused audit file name was found.");
    }

    // A new file, or (FileMode.Open) the empty one that could not be removed.
    internal static (Stream Stream, SafeFileHandle Handle) OpenFileStream(string path, FileMode mode)
    {
        FileAccess access = mode == FileMode.CreateNew ? FileAccess.Write : FileAccess.ReadWrite;
        FileStreamOptions options = PrivateFileOptions(mode, access, FileShare.Read, bufferSize: 4096);
        if (mode != FileMode.CreateNew && !OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = null; // .NET refuses a create mode for an open that creates nothing
        }

        FileStream stream = new(path, options);
        return (stream, stream.SafeFileHandle);
    }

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

    private enum Tail
    {
        Complete,
        Incomplete,
        Empty,
        NotSeekable,
    }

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
