namespace EccentricWare.Web3.Auditing.EntityFrameworkCore;

/// <summary>
/// Settings for an <see cref="EfAuditWriter{TContext}"/>. All have defaults. The defaults (4 KiB per event, one write at a time, 32
/// waiting, 5 seconds) are trial starting values, not measured requirements. The writer reads, validates and copies the options when it
/// is created, so later changes to an instance have no effect.
/// </summary>
public sealed class EfAuditWriterOptions
{
    /// <summary>The default per-event limit: 4 KiB of canonical encoded size.</summary>
    public const int DefaultMaxEventBytes = 4 * 1024;

    /// <summary>The default number of writes that may use the database at once: 1, because SQLite is a serial writer.</summary>
    public const int DefaultMaxConcurrentWrites = 1;

    /// <summary>The default number of writes that may wait behind the running ones: 32.</summary>
    public const int DefaultMaxWaitingWrites = 32;

    /// <summary>The default command timeout and resolution timeout, in seconds: 5.</summary>
    public const int DefaultTimeoutSeconds = 5;

    /// <summary>The writer identity stamped on receipts, validated like an event identifier. <see langword="null"/> generates <c>ef:</c> plus a new GUID for each writer instance.</summary>
    public string? WriterId { get; init; }

    /// <summary>
    /// The most canonical encoded bytes one event may have. Must be at least <see cref="MemoryAuditWriterOptions.MinimumEventBytes"/>
    /// (the smallest valid event). A larger event returns <see cref="AuditReceiptReason.EventTooLarge"/> before the database is touched.
    /// </summary>
    public int MaxEventBytes { get; init; } = DefaultMaxEventBytes;

    /// <summary>The most writes that use the database at once. Must be positive. Leave it at 1 for SQLite, which writes one transaction at a time.</summary>
    public int MaxConcurrentWrites { get; init; } = DefaultMaxConcurrentWrites;

    /// <summary>
    /// How many writes may wait behind the running ones. A write that would exceed <see cref="MaxConcurrentWrites"/> plus this number
    /// returns <see cref="AuditReceiptStatus.Failed"/> with <see cref="AuditReceiptReason.Saturated"/> before the database is touched.
    /// Zero means no write waits. Must not be negative.
    /// </summary>
    public int MaxWaitingWrites { get; init; } = DefaultMaxWaitingWrites;

    /// <summary>
    /// The command timeout applied to the writer's contexts (<c>Database.SetCommandTimeout</c>), rounded up to whole seconds by EF Core.
    /// For SQLite it also bounds how long a command waits for a database lock. Must be positive. The default is
    /// <see cref="DefaultTimeoutSeconds"/> seconds.
    /// </summary>
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(DefaultTimeoutSeconds);

    /// <summary>
    /// The time allowed for the one resolution read that follows an uncertain write. It is the timeout of its own cancellation token and
    /// its command timeout, and it never uses the caller's token. Must be positive. The default is <see cref="DefaultTimeoutSeconds"/> seconds.
    /// </summary>
    public TimeSpan ResolutionTimeout { get; init; } = TimeSpan.FromSeconds(DefaultTimeoutSeconds);

    /// <summary>
    /// For a provider other than SQLite: <see langword="true"/> says the host has verified that a successful save is a durable commit
    /// (for example PostgreSQL <c>synchronous_commit</c> and <c>fsync</c>), so the writer may return
    /// <see cref="AuditReceiptStatus.Committed"/>. The writer cannot check it. The default <see langword="false"/> returns
    /// <see cref="AuditReceiptStatus.Accepted"/>. SQLite ignores this setting: the writer verifies its own settings.
    /// </summary>
    public bool AssertDurableCommit { get; init; }
}
