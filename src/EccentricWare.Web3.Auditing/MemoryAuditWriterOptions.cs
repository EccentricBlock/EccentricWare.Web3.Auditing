namespace EccentricWare.Web3.Auditing;

/// <summary>
/// Limits and identity for a <see cref="MemoryAuditWriter"/>. The defaults (4 KiB per encoded event, 256 events, 1 MiB in total)
/// are trial starting limits, not measured requirements. Smaller values are allowed for tests, down to
/// <see cref="MinimumEventBytes"/> per event. The writer validates and copies the options when it is created, so later changes to
/// an instance have no effect.
/// </summary>
public sealed class MemoryAuditWriterOptions
{
    /// <summary>The default per-event limit: 4 KiB of canonical encoded size.</summary>
    public const int DefaultMaxEventBytes = 4 * 1024;

    /// <summary>The default event count limit.</summary>
    public const int DefaultMaxEvents = 256;

    /// <summary>The default total limit: 1 MiB of canonical encoded size.</summary>
    public const int DefaultMaxTotalBytes = 1024 * 1024;

    /// <summary>
    /// The smallest per-event limit a writer accepts: the canonical encoded size of the smallest valid event (a verification
    /// with one-character identifiers and nothing optional). A lower limit could never admit any event, so it is rejected.
    /// </summary>
    public const int MinimumEventBytes = 128;

    /// <summary>The most canonical encoded bytes one event may have. Must be at least <see cref="MinimumEventBytes"/> and not exceed <see cref="MaxTotalBytes"/>.</summary>
    public int MaxEventBytes { get; init; } = DefaultMaxEventBytes;

    /// <summary>The most events retained at once. Must be positive.</summary>
    public int MaxEvents { get; init; } = DefaultMaxEvents;

    /// <summary>The most canonical encoded bytes retained at once, summed over all events. Must be positive and at least <see cref="MaxEventBytes"/>.</summary>
    public int MaxTotalBytes { get; init; } = DefaultMaxTotalBytes;

    /// <summary>
    /// The writer identity stamped on receipts, validated like an event identifier.
    /// <see langword="null"/> generates a unique identity for each writer instance.
    /// </summary>
    public string? WriterId { get; init; }
}
