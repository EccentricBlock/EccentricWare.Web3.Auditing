using Microsoft.Extensions.Logging;

namespace EccentricWare.Web3.Auditing.EntityFrameworkCore;

/// <summary>
/// The reader's diagnostics, event IDs 3000 to 3999: a refused read (one signal for each status), a row the database matched and
/// the bytes did not, and a slow read. Nothing of the request or of a row is logged.
/// </summary>
internal sealed partial class EfReaderLog(ILogger logger, TimeProvider time)
{
    /// <summary>A read that takes longer than this is logged as slow.</summary>
    internal static readonly TimeSpan SlowRead = TimeSpan.FromSeconds(1);

    private readonly LogSignal[] _refused = [.. Enum.GetValues<AuditReadStatus>().Select(_ => new LogSignal(time))];
    private readonly LogSignal _integrity = new(time);
    private readonly LogSignal _slow = new(time);

    /// <summary>
    /// What a read that starts now keeps for its warnings, or null when none are wanted: only such a read is timed and keeps what it
    /// threw.
    /// </summary>
    /// <param name="query">The kind of query, a constant.</param>
    public LoggedRead? Begin(string query) => LogSignal.Enabled(logger) ? new LoggedRead(this, query, time.GetTimestamp()) : null;

    /// <summary>Logs how a read ended, unless it succeeded or the caller cancelled it.</summary>
    /// <param name="query">The kind of query, a constant.</param>
    /// <param name="status">How it ended.</param>
    /// <param name="error">What it threw, if it threw.</param>
    /// <param name="providerName">The provider, a constant, for a read that reached the database.</param>
    public void Ended(string query, AuditReadStatus status, Exception? error, string? providerName = null)
    {
        if (status is AuditReadStatus.Success or AuditReadStatus.Cancelled)
        {
            return;
        }

        if (status == AuditReadStatus.IntegrityViolation)
        {
            _integrity.Raise(logger, (query, providerName), static (log, state, suppressed) => Messages.IntegrityViolation(log, state.query, state.providerName, suppressed));
            return;
        }

        _refused[(int)status].Raise(logger, (query, status, error), static (log, state, suppressed) =>
        {
            (string? type, int? errorCode, string? sqlState) = LoggedException.Describe(state.error);
            Messages.Refused(log, state.query, state.status, type, errorCode, sqlState, suppressed);
        });
    }

    /// <summary>Logs a read that took more than <see cref="SlowRead"/>.</summary>
    public void Timed(string query, AuditReadStatus status, TimeSpan elapsed)
    {
        if (elapsed > SlowRead)
        {
            _slow.Raise(logger, (query, status, elapsed), static (log, state, suppressed) => Messages.Slow(log, state.query, (long)state.elapsed.TotalMilliseconds, state.status, suppressed));
        }
    }

    /// <summary>
    /// One read's warnings. The read says how it ended, and disposing this logs it: the reader disposes it when the read holds no
    /// slot or connection. A read that threw never said it had ended, and is not logged.
    /// </summary>
    internal sealed class LoggedRead(EfReaderLog log, string query, long started) : IDisposable
    {
        private AuditReadStatus? _status;
        private Exception? _error;
        private string? _providerName;

        /// <summary>Keeps how the read ended.</summary>
        /// <param name="status">Its status.</param>
        /// <param name="error">What it threw, if it threw.</param>
        /// <param name="providerName">The provider, a constant, for a read that reached the database.</param>
        public void Ends(AuditReadStatus status, Exception? error, string? providerName) =>
            (_status, _error, _providerName) = (status, error, providerName);

        public void Dispose()
        {
            if (_status is not { } status)
            {
                return;
            }

            // Measured before anything is logged, so that the logger's own time is not the read's.
            TimeSpan elapsed = log.Since(started);
            log.Ended(query, status, _error, _providerName);
            log.Timed(query, status, elapsed);
        }
    }

    private TimeSpan Since(long started) => time.GetElapsedTime(started);

    private static partial class Messages
    {
        [LoggerMessage(
            EventId = 3000,
            EventName = "EfReaderRefused",
            Level = LogLevel.Warning,
            SkipEnabledCheck = true,
            Message = "An audit read ({Query}) returned nothing: {Status}, exception {ExceptionType} (error code {ErrorCode}, SQL state {SqlState}). {Suppressed} more since the last entry.")]
        public static partial void Refused(ILogger logger, string query, AuditReadStatus status, string? exceptionType, int? errorCode, string? sqlState, long suppressed);

        [LoggerMessage(
            EventId = 3001,
            EventName = "EfReaderIntegrity",
            Level = LogLevel.Warning,
            SkipEnabledCheck = true,
            Message = "The database returned a row that does not match an audit read ({Query}) exactly, so the read returned nothing. Check the collation of the columns the reads filter on, and the rows, on provider {ProviderName}. {Suppressed} more since the last entry.")]
        public static partial void IntegrityViolation(ILogger logger, string query, string? providerName, long suppressed);

        [LoggerMessage(
            EventId = 3002,
            EventName = "EfReaderSlowRead",
            Level = LogLevel.Warning,
            SkipEnabledCheck = true,
            Message = "An audit read ({Query}) took {ElapsedMilliseconds} ms and ended as {Status}. {Suppressed} more since the last entry.")]
        public static partial void Slow(ILogger logger, string query, long elapsedMilliseconds, AuditReadStatus status, long suppressed);
    }
}
