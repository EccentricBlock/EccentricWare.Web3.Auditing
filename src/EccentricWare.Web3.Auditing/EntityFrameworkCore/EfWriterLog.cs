using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EccentricWare.Web3.Auditing.EntityFrameworkCore;

/// <summary>
/// The EF writer's diagnostics. The writers' event IDs are 2000 to 2999: the EF writer's start at 2100. It takes primitives and
/// exceptions, of which only the type name and database codes are logged.
/// </summary>
internal sealed partial class EfWriterLog(ILogger logger, TimeProvider time, string writerId)
{
    private readonly LogSignal _unknown = new(time);
    private readonly LogSignal _notVerified = new(time);
    private readonly LogSignal _saturated = new(time);
    private readonly LogSignal _storageUnavailable = new(time);

    // The UNKNOWN writes that are still to be logged, one for each, filled only while warnings are wanted.
    private readonly ConcurrentQueue<(Exception? Save, Exception? Resolution)> _unknowns = new();

    // The same for the writes that are still to be logged as StorageUnavailable.
    private readonly ConcurrentQueue<Exception> _unavailable = new();

    public bool Enabled() => LogSignal.Enabled(logger);

    /// <summary>
    /// Keeps what an UNKNOWN write threw, so that it can be logged once the write has given back its place and its connections:
    /// a logger that is stuck then holds up its caller and no other write. Each call is followed by one of <see cref="Unknown"/>.
    /// </summary>
    public void Note(Exception? saveError, Exception? resolutionError)
    {
        if (Enabled())
        {
            _unknowns.Enqueue((saveError, resolutionError));
        }
    }

    /// <summary>Logs one noted UNKNOWN write. Writes that finish together may log each other's: they are one writer's.</summary>
    public void Unknown()
    {
        if (!_unknowns.TryDequeue(out (Exception? Save, Exception? Resolution) failure))
        {
            return;
        }

        _unknown.Raise(logger, (writerId, failure.Save, failure.Resolution), static (log, state, suppressed) =>
        {
            // EF Core wraps what a save throws, and the wrapper's type would say nothing.
            Exception? thrown = state.Save is DbUpdateException { InnerException: { } cause } ? cause : state.Save;
            (string? type, int? errorCode, string? sqlState) = LoggedException.Describe(thrown);
            Messages.Unknown(log, state.writerId, type, errorCode, sqlState, LoggedException.Describe(state.Resolution).Type, suppressed);
        });
    }

    /// <summary>
    /// Keeps what stopped a write before its save began, to be logged once the write has given back its place and its connections.
    /// Each call is followed by one of <see cref="StorageUnavailable"/>.
    /// </summary>
    public void NoteUnavailable(Exception error)
    {
        if (Enabled())
        {
            _unavailable.Enqueue(error);
        }
    }

    /// <summary>Logs one noted StorageUnavailable write. As with <see cref="Unknown"/>, writes may log each other's.</summary>
    public void StorageUnavailable()
    {
        if (!_unavailable.TryDequeue(out Exception? error))
        {
            return;
        }

        _storageUnavailable.Raise(logger, (writerId, error), static (log, state, suppressed) =>
        {
            (string? type, int? errorCode, string? sqlState) = LoggedException.Describe(state.error);
            Messages.StorageUnavailable(log, state.writerId, type, errorCode, sqlState, suppressed);
        });
    }

    public void DurabilityNotVerified(string? providerName) =>
        _notVerified.Raise(logger, (writerId, providerName), static (log, state, suppressed) => Messages.DurabilityNotVerified(log, state.writerId, state.providerName, suppressed));

    public void Saturated() =>
        _saturated.Raise(logger, writerId, static (log, id, suppressed) => Messages.Saturated(log, id, suppressed));

    private static partial class Messages
    {
        [LoggerMessage(
            EventId = 2100,
            EventName = "EfWriterUnknown",
            Level = LogLevel.Warning,
            SkipEnabledCheck = true,
            Message = "Audit writer {WriterId} cannot tell whether a write was stored. The save threw {ExceptionType} (error code {ErrorCode}, SQL state {SqlState}; null: it returned and reported no row written) and the resolution read with {ResolutionExceptionType} (null: it found no row). {Suppressed} more since the last entry.")]
        public static partial void Unknown(ILogger logger, string writerId, string? exceptionType, int? errorCode, string? sqlState, string? resolutionExceptionType, long suppressed);

        [LoggerMessage(
            EventId = 2101,
            EventName = "EfWriterNotVerified",
            Level = LogLevel.Warning,
            SkipEnabledCheck = true,
            Message = "Audit writer {WriterId} answered ACCEPTED: the row is stored, by this write or an earlier one, and its durability is not verified, on provider {ProviderName}. {Suppressed} more since the last entry.")]
        public static partial void DurabilityNotVerified(ILogger logger, string writerId, string? providerName, long suppressed);

        [LoggerMessage(
            EventId = 2102,
            EventName = "EfWriterSaturated",
            Level = LogLevel.Warning,
            SkipEnabledCheck = true,
            Message = "Audit writer {WriterId} is saturated and refused a write. {Suppressed} more since the last entry.")]
        public static partial void Saturated(ILogger logger, string writerId, long suppressed);

        [LoggerMessage(
            EventId = 2103,
            EventName = "EfWriterUnavailable",
            Level = LogLevel.Warning,
            SkipEnabledCheck = true,
            Message = "Audit writer {WriterId} could not use the database before the save and stored nothing: exception {ExceptionType} (error code {ErrorCode}, SQL state {SqlState}). {Suppressed} more since the last entry.")]
        public static partial void StorageUnavailable(ILogger logger, string writerId, string? exceptionType, int? errorCode, string? sqlState, long suppressed);
    }
}
