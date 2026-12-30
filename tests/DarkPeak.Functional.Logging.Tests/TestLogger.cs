using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Logging.Tests;

/// <summary>
/// An in-memory <see cref="ILogger"/> that records every entry, including its structured properties.
/// </summary>
internal sealed class TestLogger : ILogger
{
    private readonly List<LogEntry> _entries = [];
    private readonly Lock _lock = new();

    public LogLevel MinimumLevel { get; init; } = LogLevel.Trace;

    public IReadOnlyList<LogEntry> Entries
    {
        get
        {
            lock (_lock)
                return [.. _entries];
        }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= MinimumLevel;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
            return;

        var properties = state is IEnumerable<KeyValuePair<string, object?>> pairs
            ? pairs.ToDictionary(pair => pair.Key, pair => pair.Value)
            : [];

        lock (_lock)
            _entries.Add(new LogEntry(logLevel, eventId, formatter(state, exception), properties));
    }
}

internal sealed record LogEntry(
    LogLevel Level,
    EventId EventId,
    string Message,
    IReadOnlyDictionary<string, object?> Properties);
