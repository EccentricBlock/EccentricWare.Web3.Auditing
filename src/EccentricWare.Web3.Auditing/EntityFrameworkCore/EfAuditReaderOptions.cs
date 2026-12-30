using Microsoft.Extensions.Logging;

namespace EccentricWare.Web3.Auditing.EntityFrameworkCore;

/// <summary>
/// Settings and limits for an <see cref="EfAuditReader{TContext}"/>. All settings have defaults. The reader reads, validates and
/// copies them when it is created, so later changes to an instance have no effect. The constants also bound the arguments of each read:
/// a number or time range outside its bound is refused with <see cref="ArgumentOutOfRangeException"/> and never adjusted.
/// </summary>
public sealed class EfAuditReaderOptions
{
    /// <summary>The default number of reads that may use the database at once: 8.</summary>
    public const int DefaultMaxConcurrentReads = 8;

    /// <summary>The largest value of <see cref="MaxConcurrentReads"/>: 64.</summary>
    public const int LargestMaxConcurrentReads = 64;

    /// <summary>The default number of reads that may wait behind the running ones: 64.</summary>
    public const int DefaultMaxWaitingReads = 64;

    /// <summary>The largest value of <see cref="MaxWaitingReads"/>: 1,024.</summary>
    public const int LargestMaxWaitingReads = 1024;

    /// <summary>The default read timeout, in seconds: 5.</summary>
    public const int DefaultTimeoutSeconds = 5;

    /// <summary>The largest read timeout, in seconds: 60.</summary>
    public const int LargestTimeoutSeconds = 60;

    /// <summary>The default number of rows in a page of rows: 100.</summary>
    public const int DefaultPageSize = 100;

    /// <summary>The most rows one page of rows can ask for: 1,000.</summary>
    public const int LargestPageSize = 1000;

    /// <summary>The default number of events in a page of validated events: 50.</summary>
    public const int DefaultEventPageSize = 50;

    /// <summary>The most events one page of validated events can ask for: 200.</summary>
    public const int LargestEventPageSize = 200;

    /// <summary>The longest time range one read can ask for, in days: 31.</summary>
    public const int LargestTimeRangeDays = 31;

    /// <summary>The longest cursor, in characters: 128. A longer one is <see cref="AuditReadStatus.InvalidCursor"/>.</summary>
    public const int LargestCursorLength = 128;

    /// <summary>The most reads that use the database at once: 1 to <see cref="LargestMaxConcurrentReads"/>. Keep this plus the writer's concurrent writes below the connection pool's size.</summary>
    public int MaxConcurrentReads { get; init; } = DefaultMaxConcurrentReads;

    /// <summary>The most reads that wait behind the running ones: 0 to <see cref="LargestMaxWaitingReads"/>. A read beyond both limits returns <see cref="AuditReadStatus.Saturated"/>.</summary>
    public int MaxWaitingReads { get; init; } = DefaultMaxWaitingReads;

    /// <summary>
    /// The time one read may take, waiting included: positive and at most <see cref="LargestTimeoutSeconds"/> seconds. It is the
    /// read's cancellation timer and, rounded up to whole seconds, its command timeout. On SQLite it does not interrupt a statement
    /// that is running: the timer is looked at again before each row.
    /// </summary>
    public TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(DefaultTimeoutSeconds);

    /// <summary>
    /// Where the reader logs its warnings, or <see langword="null"/> (the default) for no logging. It warns for a refused read (not
    /// one the caller cancelled), an integrity violation and a read over one second, never with anything of a request, a row, SQL
    /// text or an exception message. Create it under the category <c>EccentricWare.Web3.Auditing</c> to filter the package's warnings
    /// together.
    /// </summary>
    public ILogger? Logger { get; init; }

    // The clock that times reads and spaces the warnings. Tests replace it.
    internal TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}
