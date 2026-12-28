using Microsoft.Extensions.Logging;

namespace EccentricWare.Web3.Auditing;

/// <summary>
/// One diagnostic signal of a writer or reader: it logs at once, then at most once a minute, with the number of occurrences it did
/// not log since its last entry. It runs on the caller's thread and uses no timer. Whatever the logger throws stays here, so
/// that logging never changes a receipt or a read outcome. Every diagnostic is a <see cref="LogLevel.Warning"/>.
/// </summary>
internal sealed class LogSignal(TimeProvider time)
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private const long Never = long.MinValue;

    private long _lastEntry = Never;
    private long _unlogged;

    /// <summary>
    /// Whether warnings are wanted now, for a caller that would otherwise have to keep or measure something for one. A logger that
    /// cannot be asked wants none.
    /// </summary>
    public static bool Enabled(ILogger logger)
    {
        try
        {
            return logger.IsEnabled(LogLevel.Warning);
        }
#pragma warning disable CA1031 // As below: the logger's failure is not the write's or the read's.
        catch (Exception)
#pragma warning restore CA1031
        {
            return false;
        }
    }

    /// <summary>
    /// Counts the occurrences and logs one entry for them if the level is enabled and the signal's minute has passed. With the
    /// level disabled nothing is counted and nothing else is done. A logger that throws from <c>Log</c> loses that entry and the
    /// occurrences it would have reported: they are not counted again.
    /// </summary>
    public void Raise<TState>(ILogger logger, TState state, Action<ILogger, TState, long> log, int occurrences = 1)
    {
        try
        {
            if (logger.IsEnabled(LogLevel.Warning) && TryTake(occurrences, out long suppressed))
            {
                log(logger, state, suppressed);
            }
        }
#pragma warning disable CA1031 // The logger is the host's code: a failure to log is not a failure of the write or read.
        catch (Exception)
#pragma warning restore CA1031
        {
            // Deliberately ignored: see above.
        }
    }

    private bool TryTake(int occurrences, out long suppressed)
    {
        suppressed = 0;
        Interlocked.Add(ref _unlogged, occurrences);
        long now = time.GetTimestamp();
        long last = Interlocked.Read(ref _lastEntry);
        if (last != Never && time.GetElapsedTime(last, now) < Interval)
        {
            return false;
        }

        // One caller wins the entry. The others have already counted their occurrences.
        if (Interlocked.CompareExchange(ref _lastEntry, now, last) != last)
        {
            return false;
        }

        suppressed = Math.Max(0, Interlocked.Exchange(ref _unlogged, 0) - 1);
        return true;
    }
}
