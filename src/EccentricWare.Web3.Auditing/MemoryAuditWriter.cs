using System.Collections.Immutable;

namespace EccentricWare.Web3.Auditing;

/// <summary>
/// A bounded, in-memory audit destination for tests, local inspection and explicit best-effort routes.
/// </summary>
/// <remarks>
/// <para>
/// It returns <see cref="AuditReceiptStatus.Accepted"/> when it retains an event (or recognises an identical retry) and
/// <see cref="AuditReceiptStatus.Failed"/> when this append stored nothing. It never returns <see cref="AuditReceiptStatus.Committed"/>
/// or <see cref="AuditReceiptStatus.Unknown"/>: memory is volatile, so it can never be durable evidence. It reports
/// <see cref="AuditWriterDurability.Volatile"/>. Its failures are only <see cref="AuditReceiptReason.Cancelled"/>,
/// <see cref="AuditReceiptReason.Conflict"/> and <see cref="AuditReceiptReason.EventTooLarge"/>: it has no admission limit and no
/// storage to lose, so it never returns <see cref="AuditReceiptReason.Saturated"/> or <see cref="AuditReceiptReason.StorageUnavailable"/>.
/// </para>
/// <para>
/// Retention is an event count limit and a canonical encoded byte limit, both enforced under one lock. When a new
/// event would break either limit, the oldest events are evicted first. An event larger than the per-event limit is
/// rejected without evicting anything. An identical retry means the same object or equal content in every field including
/// <see cref="Web3AuditEvent.ObservedAt"/>; a rebuilt event with a new timestamp conflicts. Evicting an event ends local deduplication for its scope and event ID: a later
/// retry is retained as new. Eviction is counted, never silent.
/// </para>
/// <para>
/// The writer holds the immutable event itself plus its canonical encoded size, which the event computes once (with its content
/// fingerprint) and caches. It serialises nothing and keeps no byte array. The size is an accounting figure, not managed memory.
/// </para>
/// </remarks>
public sealed class MemoryAuditWriter : IAuditWriter
{
    private readonly Lock _gate = new();
    private readonly Queue<RetainedEntry> _order;
    private readonly HashSet<Web3AuditEvent> _index = new(KeyComparer.Instance);
    private readonly int _maxEventBytes;
    private readonly int _maxEvents;
    private readonly long _maxTotalBytes;

    private long _retainedBytes;
    private long _appendedEvents;
    private long _appendedBytes;
    private long _duplicateRetries;
    private long _evictedEvents;
    private long _evictedBytes;
    private long _rejectedConflicts;
    private long _rejectedOversized;
    private long _cancelledWrites;

    /// <summary>Creates a writer with the trial default limits.</summary>
    public MemoryAuditWriter()
        : this(new MemoryAuditWriterOptions())
    {
    }

    /// <summary>Creates a writer. The options are validated and copied.</summary>
    /// <param name="options">The limits and identity.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A limit is not positive, <see cref="MemoryAuditWriterOptions.MaxEventBytes"/> is below <see cref="MemoryAuditWriterOptions.MinimumEventBytes"/> (no valid event could fit) or exceeds <see cref="MemoryAuditWriterOptions.MaxTotalBytes"/>.</exception>
    /// <exception cref="ArgumentException"><see cref="MemoryAuditWriterOptions.WriterId"/> violates the identifier allowlist.</exception>
    public MemoryAuditWriter(MemoryAuditWriterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        // Read each option once: the values are validated and used from these locals.
        int maxEventBytes = options.MaxEventBytes;
        int maxEvents = options.MaxEvents;
        int maxTotalBytes = options.MaxTotalBytes;
        string? writerId = options.WriterId;
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEventBytes, MemoryAuditWriterOptions.MinimumEventBytes, nameof(options.MaxEventBytes));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEvents, nameof(options.MaxEvents));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTotalBytes, nameof(options.MaxTotalBytes));
        if (maxEventBytes > maxTotalBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxEventBytes must not exceed MaxTotalBytes.");
        }

        _maxEventBytes = maxEventBytes;
        _maxEvents = maxEvents;
        _maxTotalBytes = maxTotalBytes;
        WriterId = writerId is null
            ? string.Concat("memory:", Guid.NewGuid().ToString("N"))
            : AuditFieldRules.RequiredIdentifier(writerId, nameof(options.WriterId));

        // Start small and grow by doubling up to the count limit, so a generous limit costs nothing until it is used.
        _order = new Queue<RetainedEntry>(Math.Min(_maxEvents, 256));
    }

    /// <summary>
    /// The identity stamped on every receipt this writer issues. It also implements <see cref="IAuditWriter.WriterId"/>, so a
    /// host that holds the writer as an <see cref="IAuditWriter"/> reads the same value.
    /// </summary>
    public string WriterId { get; }

    /// <summary>
    /// Always <see cref="AuditWriterDurability.Volatile"/>: the events live in process memory only. This implements
    /// <see cref="IAuditWriter.Durability"/>. A volatile writer never returns <see cref="AuditReceiptStatus.Committed"/>.
    /// </summary>
    public AuditWriterDurability Durability => AuditWriterDurability.Volatile;

    /// <inheritdoc />
    public Task<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);

        AuditReceiptReason reason;
        if (cancellationToken.IsCancellationRequested)
        {
            lock (_gate)
            {
                _cancelledWrites++;
            }

            reason = AuditReceiptReason.Cancelled;
        }
        else
        {
            // The size is computed once per event (with its fingerprint) and cached on it, so a retry or an eviction never
            // measures again. Reading it here, outside the lock, keeps the first computation out of the critical section.
            int size = entry.GetCanonicalEncodedSize();
            lock (_gate)
            {
                reason = Append(entry, size);
            }
        }

        AuditReceiptStatus status = reason is AuditReceiptReason.Retained or AuditReceiptReason.DuplicateRetry
            ? AuditReceiptStatus.Accepted
            : AuditReceiptStatus.Failed;
        return Task.FromResult(AuditReceipt.ForValidated(status, reason, WriterId, entry));
    }

    /// <summary>Returns the retained events, oldest first, as an immutable copy. Events are immutable, so the copy is safe to keep.</summary>
    public ImmutableArray<Web3AuditEvent> GetRetainedEvents()
    {
        lock (_gate)
        {
            ImmutableArray<Web3AuditEvent>.Builder builder = ImmutableArray.CreateBuilder<Web3AuditEvent>(_order.Count);
            foreach (RetainedEntry entry in _order)
            {
                builder.Add(entry.Event);
            }

            return builder.MoveToImmutable();
        }
    }

    /// <summary>Returns a consistent snapshot of the counters.</summary>
    public MemoryAuditWriterStatistics GetStatistics()
    {
        lock (_gate)
        {
            return new MemoryAuditWriterStatistics(
                _order.Count,
                _retainedBytes,
                _appendedEvents,
                _appendedBytes,
                _duplicateRetries,
                _evictedEvents,
                _evictedBytes,
                _rejectedConflicts,
                _rejectedOversized,
                _cancelledWrites);
        }
    }

    // Caller holds _gate.
    private AuditReceiptReason Append(Web3AuditEvent entry, int size)
    {
        if (_index.TryGetValue(entry, out Web3AuditEvent? existing))
        {
            if (existing.Equals(entry))
            {
                _duplicateRetries++;
                return AuditReceiptReason.DuplicateRetry;
            }

            _rejectedConflicts++;
            return AuditReceiptReason.Conflict;
        }

        // Reject before evicting, so an oversized event never costs a valid entry.
        if (size > _maxEventBytes)
        {
            _rejectedOversized++;
            return AuditReceiptReason.EventTooLarge;
        }

        // size <= _maxEventBytes <= _maxTotalBytes, so evicting everything is always enough and this terminates.
        while (_order.Count >= _maxEvents || _retainedBytes + size > _maxTotalBytes)
        {
            RetainedEntry oldest = _order.Dequeue();
            _index.Remove(oldest.Event);
            _retainedBytes -= oldest.EncodedSize;
            _evictedEvents++;
            _evictedBytes += oldest.EncodedSize;
        }

        _order.Enqueue(new RetainedEntry(entry, size));
        _index.Add(entry);
        _retainedBytes += size;
        _appendedEvents++;
        _appendedBytes += size;
        return AuditReceiptReason.Retained;
    }

    private readonly record struct RetainedEntry(Web3AuditEvent Event, int EncodedSize);

    // Identity is the audit key: scope and event ID, ordinal. Content is compared separately.
    private sealed class KeyComparer : IEqualityComparer<Web3AuditEvent>
    {
        internal static readonly KeyComparer Instance = new();

        public bool Equals(Web3AuditEvent? x, Web3AuditEvent? y)
        {
            if (ReferenceEquals(x, y))
            {
                return true;
            }

            return x is not null
                && y is not null
                && string.Equals(x.EventId, y.EventId, StringComparison.Ordinal)
                && string.Equals(x.Scope, y.Scope, StringComparison.Ordinal);
        }

        public int GetHashCode(Web3AuditEvent obj) => HashCode.Combine(obj.Scope, obj.EventId);
    }
}
