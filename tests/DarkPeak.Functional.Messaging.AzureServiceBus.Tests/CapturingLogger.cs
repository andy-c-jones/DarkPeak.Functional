using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging.AzureServiceBus.Tests;

/// <summary>One line a logger received.</summary>
internal sealed record LogEntry(
    LogLevel Level, EventId Id, string Message, IReadOnlyList<KeyValuePair<string, object?>> Properties, Exception? Exception)
{
    /// <summary>Gets the value of a structured property, or <c>null</c>.</summary>
    /// <param name="name">The property name as the log message template spells it.</param>
    /// <returns>The value.</returns>
    public object? Property(string name) => Properties.FirstOrDefault(p => p.Key == name).Value;
}

/// <summary>An <see cref="ILogger"/> that keeps everything it is given, structured properties included, so that tests can inspect it.</summary>
internal sealed class CapturingLogger : ILogger
{
    private readonly ConcurrentQueue<LogEntry> _entries = new();

    /// <summary>Gets everything logged so far, in order.</summary>
    public IReadOnlyList<LogEntry> Entries => [.. _entries];

    /// <summary>Gets what was logged with an event id.</summary>
    /// <param name="id">The event id.</param>
    /// <returns>The matching entries.</returns>
    public LogEntry[] With(int id) => [.. _entries.Where(entry => entry.Id.Id == id)];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var properties = state is IEnumerable<KeyValuePair<string, object?>> pairs ? [.. pairs] : new List<KeyValuePair<string, object?>>();
        _entries.Enqueue(new LogEntry(logLevel, eventId, formatter(state, exception), properties, exception));
    }
}
