using Microsoft.Extensions.Logging;

namespace EccentricWare.Web3.Auditing;

/// <summary>What the JSONL writer found, caused or deleted during one call, gathered under its lock and logged after it.</summary>
internal struct JsonlFaults
{
    public JsonlFault IncompleteTail;
    public JsonlFault WriteFailed;
    public JsonlFault CloseFailed;
    public JsonlFault RetentionFailed;
    public JsonlFault OpenFileChanged; // by another program: it comes with no exception
    public JsonlFault StorageUnavailable;
    public JsonlFault QuotaDeleted; // the quota working, not damage: it comes with no exception
}

/// <summary>How often one kind of fault happened, and the last exception it came with.</summary>
internal struct JsonlFault
{
    public int Count;
    public Exception? Error;

    public void Add(Exception? error)
    {
        Count++;
        Error = error;
    }
}

/// <summary>Why a JSONL writer became or stayed degraded. The names appear in log entries, so they are not renamed.</summary>
internal enum JsonlDamage
{
    IncompleteTail,
    WriteFailed,
    CloseFailed,
    TailUnreadable,
    OpenFileChanged,
}

/// <summary>The JSONL writer's diagnostics. The writers' event IDs are 2000 to 2999: the JSONL writer's start at 2000.</summary>
internal sealed partial class JsonlWriterLog(ILogger logger, TimeProvider time, string writerId)
{
    private readonly LogSignal _incompleteTail = new(time);
    private readonly LogSignal _writeFailed = new(time);
    private readonly LogSignal _closeFailed = new(time);
    private readonly LogSignal _openFileChanged = new(time);
    private readonly LogSignal _retentionFailed = new(time);
    private readonly LogSignal _storageUnavailable = new(time);
    private readonly LogSignal _quotaDeleted = new(time);

    /// <summary>Raises a signal for each kind of fault there is. Call it outside the writer's lock.</summary>
    public void Report(in JsonlFaults faults)
    {
        // A tail that could not be read comes with what stopped it. Only the constructor reports either, so one limit serves both.
        Damaged(_incompleteTail, faults.IncompleteTail.Error is null ? JsonlDamage.IncompleteTail : JsonlDamage.TailUnreadable, faults.IncompleteTail);
        Damaged(_writeFailed, JsonlDamage.WriteFailed, faults.WriteFailed);
        Damaged(_closeFailed, JsonlDamage.CloseFailed, faults.CloseFailed);
        Damaged(_openFileChanged, JsonlDamage.OpenFileChanged, faults.OpenFileChanged);
        if (faults.RetentionFailed.Count > 0)
        {
            _retentionFailed.Raise(
                logger,
                (writerId, faults.RetentionFailed.Error),
                static (log, state, suppressed) => Messages.RetentionFailed(log, state.writerId, LoggedException.Describe(state.Error).Type, suppressed),
                faults.RetentionFailed.Count);
        }

        if (faults.StorageUnavailable.Count > 0)
        {
            _storageUnavailable.Raise(
                logger,
                (writerId, faults.StorageUnavailable.Error),
                static (log, state, suppressed) => Messages.StorageUnavailable(log, state.writerId, LoggedException.Describe(state.Error).Type, suppressed),
                faults.StorageUnavailable.Count);
        }

        if (faults.QuotaDeleted.Count > 0)
        {
            _quotaDeleted.Raise(
                logger,
                writerId,
                static (log, id, suppressed) => Messages.QuotaDeleted(log, id, suppressed),
                faults.QuotaDeleted.Count);
        }
    }

    private void Damaged(LogSignal signal, JsonlDamage cause, in JsonlFault fault)
    {
        if (fault.Count > 0)
        {
            signal.Raise(
                logger,
                (writerId, cause, fault.Error),
                static (log, state, suppressed) => Messages.Degraded(log, state.writerId, state.cause, LoggedException.Describe(state.Error).Type, suppressed),
                fault.Count);
        }
    }

    private static partial class Messages
    {
        [LoggerMessage(
            EventId = 2000,
            EventName = "JsonlWriterDegraded",
            Level = LogLevel.Warning,
            SkipEnabledCheck = true,
            Message = "Audit writer {WriterId} is degraded: {Cause}, exception {ExceptionType}. {Suppressed} more since the last entry.")]
        public static partial void Degraded(ILogger logger, string writerId, JsonlDamage cause, string? exceptionType, long suppressed);

        [LoggerMessage(
            EventId = 2001,
            EventName = "JsonlRetentionFailed",
            Level = LogLevel.Warning,
            SkipEnabledCheck = true,
            Message = "Audit writer {WriterId} could not delete or list its files, exception {ExceptionType}: it is degraded and may exceed its quota. {Suppressed} more since the last entry.")]
        public static partial void RetentionFailed(ILogger logger, string writerId, string? exceptionType, long suppressed);

        [LoggerMessage(
            EventId = 2002,
            EventName = "JsonlWriterUnavailable",
            Level = LogLevel.Warning,
            SkipEnabledCheck = true,
            Message = "Audit writer {WriterId} could not open a new audit file and wrote nothing, exception {ExceptionType}. {Suppressed} more since the last entry.")]
        public static partial void StorageUnavailable(ILogger logger, string writerId, string? exceptionType, long suppressed);

        [LoggerMessage(
            EventId = 2003,
            EventName = "JsonlQuotaDeleted",
            Level = LogLevel.Warning,
            SkipEnabledCheck = true,
            Message = "Audit writer {WriterId} deleted an audit file to stay within its quota, before its age expired it. {Suppressed} more since the last entry.")]
        public static partial void QuotaDeleted(ILogger logger, string writerId, long suppressed);
    }
}
