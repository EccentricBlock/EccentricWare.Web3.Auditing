using System.Collections;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>One log entry as a provider would see it: the structured state, the rendered message and whatever came with them.</summary>
internal sealed record CapturedEntry(
    string Category,
    LogLevel Level,
    EventId Id,
    IReadOnlyList<KeyValuePair<string, object?>> State,
    string Message,
    Exception? Exception,
    IReadOnlyList<string> Scopes)
{
    /// <summary>The structured keys, without the template entry.</summary>
    public string[] Fields => [.. State.Select(pair => pair.Key).Where(key => key != "{OriginalFormat}")];

    public object? this[string key] => State.Single(pair => pair.Key == key).Value;

    public string Template => (string)this["{OriginalFormat}"]!;

    /// <summary>
    /// Every piece of text a sink could keep: the category, the event name, the message, each key and value (each item of a list
    /// value too), the scopes and the whole of an exception. A sentinel test searches this.
    /// </summary>
    public string Everything()
    {
        List<string> parts = [Category, Id.Name ?? string.Empty, Message, .. Scopes, Exception?.ToString() ?? string.Empty];
        foreach ((string key, object? value) in State)
        {
            parts.Add(key);
            parts.Add(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
            if (value is IEnumerable items and not string)
            {
                parts.AddRange(items.Cast<object?>().Select(item => Convert.ToString(item, CultureInfo.InvariantCulture) ?? string.Empty));
            }
        }

        return string.Join('\n', parts);
    }
}

/// <summary>
/// A logger that keeps every entry, is enabled from <see cref="MinimumLevel"/> up, and can be made to throw. It is the logger of
/// its own factory, so it also serves a writer that asks a factory for its logger. Thread safe.
/// </summary>
internal sealed class CapturingLogger(string category = "test") : ILogger, ILoggerFactory
{
    private readonly Lock _gate = new();
    private readonly List<CapturedEntry> _entries = [];
    private readonly List<string> _scopes = [];
    private readonly List<string> _categories = [];
    private readonly List<LogLevel> _asked = [];
    private string _category = category;

    public LogLevel MinimumLevel { get; set; } = LogLevel.Trace;

    public Exception? ThrowOnIsEnabled { get; set; }

    public Exception? ThrowOnLog { get; set; }

    /// <summary>Runs inside <c>Log</c>, after the entry is kept.</summary>
    public Action? OnLog { get; set; }

    public IReadOnlyList<CapturedEntry> Entries
    {
        get
        {
            lock (_gate)
            {
                return [.. _entries];
            }
        }
    }

    /// <summary>The categories the factory was asked for, in order.</summary>
    public IReadOnlyList<string> Categories => [.. _categories];

    /// <summary>The levels <c>IsEnabled</c> was asked about, in order.</summary>
    public IReadOnlyList<LogLevel> LevelsAsked => [.. _asked];

    public bool IsEnabled(LogLevel logLevel)
    {
        lock (_gate)
        {
            _asked.Add(logLevel);
        }

        return ThrowOnIsEnabled is { } failure ? throw failure : logLevel != LogLevel.None && logLevel >= MinimumLevel;
    }

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        IReadOnlyList<KeyValuePair<string, object?>> pairs = state is IReadOnlyList<KeyValuePair<string, object?>> list ? [.. list] : [];
        lock (_gate)
        {
            _entries.Add(new CapturedEntry(_category, logLevel, eventId, pairs, formatter(state, exception), exception, [.. _scopes]));
        }

        OnLog?.Invoke();
        if (ThrowOnLog is { } failure)
        {
            throw failure;
        }
    }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull
    {
        lock (_gate)
        {
            _scopes.Add(state.ToString() ?? string.Empty);
        }

        return null;
    }

    public ILogger CreateLogger(string categoryName)
    {
        _categories.Add(categoryName);
        _category = categoryName;
        return this;
    }

    public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();

    public void Dispose()
    {
    }
}

/// <summary>A logger that is always enabled, keeps nothing and allocates nothing, for allocation measurements.</summary>
internal sealed class DiscardingLogger(bool enabled = true) : ILogger, ILoggerFactory
{
    public long Entries { get; private set; }

    public bool IsEnabled(LogLevel logLevel) => enabled;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Entries++;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public ILogger CreateLogger(string categoryName) => this;

    public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();

    public void Dispose()
    {
    }
}

/// <summary>A provider whose logger throws from the chosen member, for a real <see cref="LoggerFactory"/> over it.</summary>
internal sealed class ThrowingLoggerProvider(bool fromIsEnabled) : ILoggerProvider, ILogger
{
    public ILogger CreateLogger(string categoryName) => this;

    public bool IsEnabled(LogLevel logLevel) => fromIsEnabled ? throw new InvalidOperationException("provider: IsEnabled failed") : true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        throw new InvalidOperationException("provider: Log failed");

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public void Dispose()
    {
    }
}

/// <summary>A provider that hands its entries to a <see cref="CapturingLogger"/>, for a real <see cref="LoggerFactory"/> over it.</summary>
internal sealed class CapturingLoggerProvider(CapturingLogger sink) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName)
    {
        _ = sink.CreateLogger(categoryName);
        return sink;
    }

    public void Dispose()
    {
    }
}
