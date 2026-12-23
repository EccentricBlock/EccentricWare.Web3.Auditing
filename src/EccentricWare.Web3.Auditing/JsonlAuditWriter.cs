using System.Globalization;
using System.Text.RegularExpressions;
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
/// on Unix and does not stop other programs from writing to the files.
/// </para>
/// <para>
/// A write is synchronous. It takes one lock, writes one line and returns an already completed task. There is no queue, no
/// timer and no <c>Task.Run</c>. A caller blocks while an earlier write finishes, up to
/// <see cref="JsonlAuditWriterOptions.MaxWaitingWrites"/> callers; beyond that the write returns
/// <see cref="AuditReceiptReason.Saturated"/> before it builds anything. Cancellation is honoured before the write starts.
/// </para>
/// <para>
/// <see cref="AuditReceiptStatus.Failed"/> with <see cref="AuditReceiptReason.StorageUnavailable"/> means a file could not be opened
/// and nothing was written. Any failure during or after the write call is <see cref="AuditReceiptStatus.Unknown"/>: the line may be
/// complete, partial or absent. The writer then abandons that file, so a partial line stays at the end of a closed file, starts a
/// new file for the next write and reports <see cref="JsonlAuditWriterStatistics.IsDegraded"/>.
/// </para>
/// <para>
/// The file is never modified once written. A reader skips an incomplete last line and collapses duplicate lines by scope and
/// event ID, because deduplication covers only a bounded window of recent keys and ends at a restart.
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
    private readonly HashSet<Web3AuditEvent> _windowIndex = new(AuditEventKeyComparer.Instance);

    private Stream? _current;
    private string? _currentPath;
    private long _currentBytes;
    private long _totalBytes;
    private int _sequence;
    private bool _disposed;
    private bool _degraded;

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
    /// <exception cref="IOException">Another writer owns the directory, or the directory or its lock file could not be created or read.</exception>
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
        _lockFile = new FileStream(Path.Combine(_directory, LockFileName), PrivateFileOptions(FileMode.OpenOrCreate, FileShare.None, bufferSize: 0));

        try
        {
            InspectExistingFiles();
        }
        catch
        {
            _lockFile.Dispose();
            throw;
        }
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
    /// synchronous and returns a completed task.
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
    public Task<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        AuditReceiptStatus status;
        AuditReceiptReason reason;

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
                        }
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        return Task.FromResult(AuditReceipt.ForValidated(status, reason, WriterId, entry));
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
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            Volatile.Write(ref _disposed, true);
            CloseCurrent();
            _lockFile.Dispose();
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
        if (_windowIndex.TryGetValue(entry, out Web3AuditEvent? existing))
        {
            if (existing.Equals(entry))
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
        if (_current is null || _currentBytes + lineLength > _maxFileBytes)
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
        catch (Exception)
#pragma warning restore CA1031
        {
            // Never retry on the same file and never trust it again: a partial line stays at the end of a closed file.
            CloseCurrent();
            _unknownWrites++;
            _degraded = true;
            return (AuditReceiptStatus.Unknown, AuditReceiptReason.None);
        }

        _currentBytes += lineLength;
        _totalBytes += lineLength;
        _appendedEvents++;
        _appendedBytes += lineLength;
        Remember(entry);
        return (AuditReceiptStatus.Accepted, AuditReceiptReason.Retained);
    }

    // Caller holds _gate. A key enters the window only after its line was written.
    private void Remember(Web3AuditEvent entry)
    {
        while (_windowOrder.Count >= _recentKeyWindow)
        {
            _windowIndex.Remove(_windowOrder.Dequeue());
        }

        _windowOrder.Enqueue(entry);
        _windowIndex.Add(entry);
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
        catch (Exception)
#pragma warning restore CA1031
        {
            return false;
        }

        _current = stream;
        _currentPath = path;
        _currentBytes = 0;
        _filesCreated++;
        EnforceRetention();
        return true;
    }

    // Caller holds _gate. The current file is never in the list, so it is never deleted.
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
            _degraded = true;
            return;
        }

        DateTime now = _time.GetUtcNow().UtcDateTime;
        List<OwnFile> kept = new(closed.Count);
        long keptBytes = 0;
        foreach (OwnFile file in closed)
        {
            // Age is the last write, so a long-lived file that is still being filled is not expired by when it was created.
            if (now - file.LastWriteUtc > _maxFileAge && TryDelete(file))
            {
                _expiredFiles++;
                _expiredBytes += file.Length;
            }
            else
            {
                kept.Add(file);
                keptBytes += file.Length;
            }
        }

        // The new current file may grow to MaxFileBytes, so the closed files must leave room for it. Oldest first, and stop at the
        // first failure so a newer file is never deleted while an older one remains.
        int next = 0;
        while (next < kept.Count && keptBytes + _maxFileBytes > _maxTotalBytes && TryDelete(kept[next]))
        {
            _quotaDeletedFiles++;
            _quotaDeletedBytes += kept[next].Length;
            keptBytes -= kept[next].Length;
            next++;
        }

        _totalBytes = keptBytes;
    }

    private bool TryDelete(OwnFile file)
    {
        try
        {
            _deleteFile(file.Path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _deletionFailures++;
            _degraded = true;
            return false;
        }
    }

    // Caller holds _gate (or is the constructor). Closes without ever failing the caller.
    private void CloseCurrent()
    {
        Stream? stream = _current;
        _current = null;
        _currentPath = null;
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
        catch (Exception)
#pragma warning restore CA1031
        {
            _degraded = true;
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

        OwnFile newest = files[^1];
        if (newest.Length == 0)
        {
            return;
        }

        try
        {
            if (!EndsWithNewline(newest.Path, newest.Length))
            {
                _incompleteTailsFound++;
                _degraded = true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not being able to read the tail means it cannot be said to be complete.
            _degraded = true;
        }
    }

    private static bool EndsWithNewline(string path, long length)
    {
        using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> last = stackalloc byte[1];
        return RandomAccess.Read(handle, last, length - 1) == 1 && last[0] == (byte)'\n';
    }

    // The audit files this writer recognises by name, oldest first (the name starts with its UTC creation time).
    private List<OwnFile> ListOwnFiles(string? exclude)
    {
        List<OwnFile> files = [];
        foreach (FileInfo info in new DirectoryInfo(_directory).EnumerateFiles("audit-*.jsonl"))
        {
            if (OwnFileName().IsMatch(info.Name) && !string.Equals(info.FullName, exclude, StringComparison.Ordinal))
            {
                files.Add(new OwnFile(info.Name, info.FullName, info.Length, info.LastWriteTimeUtc));
            }
        }

        files.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return files;
    }

    // Caller holds _gate. The sequence number keeps two files started in the same millisecond apart, including by a later writer.
    private string NextFilePath()
    {
        string stamp = _time.GetUtcNow().UtcDateTime.ToString(FileNameFormat, CultureInfo.InvariantCulture);
        for (int attempt = 0; attempt < 1000; attempt++)
        {
            string path = Path.Combine(_directory, string.Create(CultureInfo.InvariantCulture, $"audit-{stamp}-{_sequence++:D6}.jsonl"));
            if (!File.Exists(path))
            {
                return path;
            }
        }

        throw new IOException("No unused audit file name was found.");
    }

    private static FileStream OpenFileStream(string path) => new(path, PrivateFileOptions(FileMode.CreateNew, FileShare.Read, bufferSize: 4096));

    // A file this writer creates is readable and writable by its owner only on Unix. On Windows it inherits the directory's ACL.
    private static FileStreamOptions PrivateFileOptions(FileMode mode, FileShare share, int bufferSize)
    {
        FileStreamOptions options = new() { Mode = mode, Access = FileAccess.Write, Share = share, BufferSize = bufferSize };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = PrivateFileMode;
        }

        return options;
    }

    [GeneratedRegex(@"^audit-[0-9]{8}T[0-9]{9}Z-[0-9]{6,}\.jsonl\z", RegexOptions.CultureInvariant)]
    private static partial Regex OwnFileName();

    private readonly record struct OwnFile(string Name, string Path, long Length, DateTime LastWriteUtc);
}
