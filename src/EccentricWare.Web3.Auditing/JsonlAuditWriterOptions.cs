using Microsoft.Extensions.Logging;

namespace EccentricWare.Web3.Auditing;

/// <summary>
/// Settings for a <see cref="JsonlAuditWriter"/>. Only <see cref="DirectoryPath"/> is required. The defaults (4 KiB per record,
/// 16 MiB per file, 256 MiB in total, 30 days, 32 waiting writes, a window of 256 recent keys) are trial starting values, not
/// measured requirements. The writer reads, validates and copies the options when it is created, so later changes to an instance
/// have no effect.
/// </summary>
public sealed class JsonlAuditWriterOptions
{
    /// <summary>The default per-event limit: 4 KiB of canonical encoded size, not counting the newline that ends the line.</summary>
    public const int DefaultMaxEventBytes = 4 * 1024;

    /// <summary>The default size at which the writer starts a new file: 16 MiB.</summary>
    public const long DefaultMaxFileBytes = 16L * 1024 * 1024;

    /// <summary>The default storage quota for all audit files in the directory: 256 MiB.</summary>
    public const long DefaultMaxTotalBytes = 256L * 1024 * 1024;

    /// <summary>The default age, in days, after which a closed file is expired at the next rotation: 30 days.</summary>
    public const int DefaultMaxFileAgeDays = 30;

    /// <summary>The default number of writes that may wait behind the one being written: 32.</summary>
    public const int DefaultMaxWaitingWrites = 32;

    /// <summary>The default number of recently written event keys kept for deduplication: 256.</summary>
    public const int DefaultRecentKeyWindow = 256;

    /// <summary>
    /// The directory that holds the audit files. Required. It is created if it does not exist (with Unix mode 0700 on Unix). A
    /// relative path is resolved against the current directory once, when the writer is created. One writer owns the directory.
    /// On Unix a directory that its group or others may write to is refused with an <see cref="IOException"/> that says why and
    /// what to do (<see cref="AllowGroupWritableDirectory"/> allows the group's permission).
    /// </summary>
    public required string DirectoryPath { get; init; }

    /// <summary>
    /// On Unix, whether the writer uses a directory that its group may write to. The default is <see langword="false"/>. Whoever
    /// may write to the directory may remove, replace or add audit files, whatever the files' own modes, so set it only when every
    /// member of the group may be trusted with them. A directory that others may write to is refused whatever this says. Where the
    /// directory has a POSIX access control list, its group bits are the list's mask, so the refusal and this setting cover every
    /// user and group that the list lets write. It has no effect on Windows.
    /// </summary>
    public bool AllowGroupWritableDirectory { get; init; }

    /// <summary>
    /// The writer identity stamped on receipts, validated like an event identifier. <see langword="null"/> generates
    /// <c>jsonl:</c> plus a new GUID for each writer instance.
    /// </summary>
    public string? WriterId { get; init; }

    /// <summary>
    /// The most canonical encoded bytes one event may have, not counting the newline. Must be at least
    /// <see cref="MemoryAuditWriterOptions.MinimumEventBytes"/> (the smallest valid event) and less than <see cref="MaxFileBytes"/>.
    /// A value above the size of the largest valid event admits every event and costs nothing extra: the line buffer is never
    /// larger than that.
    /// </summary>
    public int MaxEventBytes { get; init; } = DefaultMaxEventBytes;

    /// <summary>
    /// The size, in bytes including newlines, that a file may reach. The writer starts a new file before a line would push the
    /// current one past it. Must be at least <see cref="MaxEventBytes"/> plus one, so every admitted line fits in an empty file.
    /// </summary>
    public long MaxFileBytes { get; init; } = DefaultMaxFileBytes;

    /// <summary>
    /// The storage quota for every audit file in the directory. On each rotation the writer deletes the oldest closed files until
    /// the closed files plus <see cref="MaxFileBytes"/> (room for the new current file to fill) fit. Must be at least
    /// <see cref="MaxFileBytes"/>. Deleting evidence is counted, never silent.
    /// </summary>
    public long MaxTotalBytes { get; init; } = DefaultMaxTotalBytes;

    /// <summary>
    /// A closed file whose last write is older than this is deleted at the next rotation (there is no timer). Must be positive.
    /// The default is <see cref="DefaultMaxFileAgeDays"/> days.
    /// </summary>
    public TimeSpan MaxFileAge { get; init; } = TimeSpan.FromDays(DefaultMaxFileAgeDays);

    /// <summary>
    /// How many writes may wait behind the one being written. A write that would exceed this returns
    /// <see cref="AuditReceiptStatus.Failed"/> with <see cref="AuditReceiptReason.Saturated"/> before building or touching anything.
    /// Zero means no write waits. Must not be negative.
    /// </summary>
    public int MaxWaitingWrites { get; init; } = DefaultMaxWaitingWrites;

    /// <summary>
    /// How many of the most recently written event keys the writer remembers to recognise an identical retry and reject a
    /// conflicting one. Outside this window the file can contain duplicates. The constructor reads the window back from the newest
    /// files, so it also bounds that work: at most this many files, and at most 4,097 bytes for each key. Must be positive.
    /// </summary>
    public int RecentKeyWindow { get; init; } = DefaultRecentKeyWindow;

    /// <summary>
    /// Where the writer logs its warnings, or <see langword="null"/> (the default) for no logging. It warns when something
    /// degrades it, when retention fails, when the quota deletes a file and when it cannot open a file, never once per write, and
    /// never with anything of an event, a path or an exception message. Create it under the category
    /// <c>EccentricWare.Web3.Auditing</c> to filter the package's warnings together.
    /// </summary>
    public ILogger? Logger { get; init; }
}
