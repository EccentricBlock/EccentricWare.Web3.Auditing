using Microsoft.Extensions.Logging;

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
    /// The command timeout applied to the writer's contexts (<c>Database.SetCommandTimeout</c>). The writer rounds it up to whole
    /// seconds before it calls EF Core, which would truncate it (200 ms would become 0, which providers read as no timeout). With
    /// <see cref="StrictDurabilityCheck"/> on PostgreSQL it also bounds the settings read and the COMMIT, which the provider would
    /// otherwise time by the connection string. For SQLite it also bounds how long each command waits for a database lock (each durability PRAGMA and the save), and because SQLite runs synchronously the calling thread is blocked
    /// for that time. It does not bound the wait for a connection, which the provider's connection timeout and the caller's token do.
    /// Nor does it bound the transaction that EF Core starts when a host's interceptor or <c>SaveChangesAsync</c> override adds rows to
    /// the save: the connection string's timeout does (<c>Default Timeout</c> for SQLite, <c>Command Timeout</c> for Npgsql), except
    /// for the COMMIT under <see cref="StrictDurabilityCheck"/>.
    /// Must be positive. The default is <see cref="DefaultTimeoutSeconds"/> seconds.
    /// </summary>
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(DefaultTimeoutSeconds);

    /// <summary>
    /// The time allowed for the one resolution read that follows an uncertain write. It is the timeout of its own cancellation token and
    /// its command timeout (rounded up to whole seconds), and it never uses the caller's token. It is not a hard bound on SQLite: the
    /// token fires at this value but cannot interrupt a SQLite command that has started, the command timeout is a whole number of
    /// seconds, and SQLite runs synchronously, so a 200 ms value can block the calling thread for up to 1 second. Must be positive. The default is <see cref="DefaultTimeoutSeconds"/> seconds.
    /// </summary>
    public TimeSpan ResolutionTimeout { get; init; } = TimeSpan.FromSeconds(DefaultTimeoutSeconds);

    /// <summary>
    /// For a provider other than SQLite: <see langword="true"/> says the host has verified that a successful save is a durable commit
    /// (for example PostgreSQL <c>synchronous_commit</c> and <c>fsync</c>), so the writer may return
    /// <see cref="AuditReceiptStatus.Committed"/>. The writer then takes the host's word. The default <see langword="false"/> returns
    /// <see cref="AuditReceiptStatus.Accepted"/>. SQLite ignores this setting: the writer verifies its own settings. So does
    /// PostgreSQL (<c>Npgsql.EntityFrameworkCore.PostgreSQL</c>) when <see cref="StrictDurabilityCheck"/> is set.
    /// </summary>
    public bool AssertDurableCommit { get; init; }

    /// <summary>
    /// For PostgreSQL (<c>Npgsql.EntityFrameworkCore.PostgreSQL</c>): <see langword="true"/> makes the writer save in an explicit
    /// transaction, read <c>synchronous_commit</c>, <c>fsync</c> and <c>full_page_writes</c> in it at every write, and return
    /// <see cref="AuditReceiptStatus.Committed"/> only when they are durable, whatever <see cref="AssertDurableCommit"/> says. A write
    /// then takes three round trips to the server instead of one. The default <see langword="false"/> reads no setting and saves with
    /// no explicit transaction, so COMMITTED rests on <see cref="AssertDurableCommit"/> alone. It changes nothing for SQLite or any
    /// other provider.
    /// </summary>
    public bool StrictDurabilityCheck { get; init; }

    /// <summary>
    /// Where the writer logs its warnings, or <see langword="null"/> (the default) for no logging. It warns for an UNKNOWN receipt,
    /// for a write stored without verified durability, for a saturated refusal and for a database it cannot use before the save,
    /// never once per write, and never with anything of
    /// an event, SQL text, a connection string or an exception message. Create it under the category
    /// <c>EccentricWare.Web3.Auditing</c> to filter the package's warnings together.
    /// </summary>
    public ILogger? Logger { get; init; }

    // The clock that spaces the warnings. Tests replace it.
    internal TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}
