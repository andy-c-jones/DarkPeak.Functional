using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Mediator.Tests;

/// <summary>
/// Subscribes to the DarkPeak.Functional meter and activity source and records what they emit.
/// </summary>
internal sealed class TelemetryCapture : IDisposable
{
    private readonly MeterListener _meterListener = new();
    private readonly ActivityListener _activityListener;
    private readonly List<DoubleMeasurement> _measurements = [];
    private readonly List<Activity> _activities = [];
    private readonly Lock _lock = new();

    public TelemetryCapture()
    {
        _meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == FunctionalTelemetry.MeterName)
                listener.EnableMeasurementEvents(instrument);
        };
        _meterListener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            var tagMap = new Dictionary<string, object?>();
            foreach (var tag in tags)
                tagMap[tag.Key] = tag.Value;

            lock (_lock)
                _measurements.Add(new DoubleMeasurement(instrument.Name, instrument.Unit, value, tagMap));
        });
        _meterListener.Start();

        _activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == FunctionalTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (_lock)
                    _activities.Add(activity);
            },
        };
        ActivitySource.AddActivityListener(_activityListener);
    }

    public IReadOnlyList<Activity> Activities
    {
        get
        {
            lock (_lock)
                return [.. _activities];
        }
    }

    public IReadOnlyList<DoubleMeasurement> For(string instrument)
    {
        lock (_lock)
            return [.. _measurements.Where(measurement => measurement.Instrument == instrument)];
    }

    public Activity Span(string name) => Activities.Single(activity => activity.OperationName == name);

    public void Dispose()
    {
        _meterListener.Dispose();
        _activityListener.Dispose();
    }
}

internal sealed record DoubleMeasurement(
    string Instrument, string? Unit, double Value, IReadOnlyDictionary<string, object?> Tags);

/// <summary>
/// An in-memory logger factory whose loggers record every entry.
/// </summary>
internal sealed class TestLoggerFactory : ILoggerFactory
{
    private readonly TestLogger _logger = new();

    public IReadOnlyList<LogEntry> Entries => _logger.Entries;

    public string? Category => _logger.Category;

    public ILogger CreateLogger(string categoryName)
    {
        _logger.Category = categoryName;
        return _logger;
    }

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
    }
}

internal sealed class TestLogger : ILogger
{
    private readonly List<LogEntry> _entries = [];
    private readonly Lock _lock = new();

    public string? Category { get; set; }

    public IReadOnlyList<LogEntry> Entries
    {
        get
        {
            lock (_lock)
                return [.. _entries];
        }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var properties = new Dictionary<string, object?>();
        if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
        {
            foreach (var pair in pairs)
                properties[pair.Key] = pair.Value;
        }

        lock (_lock)
            _entries.Add(new LogEntry(logLevel, eventId, formatter(state, exception), exception, properties));
    }
}

internal sealed record LogEntry(
    LogLevel Level, EventId EventId, string Message, Exception? Exception, IReadOnlyDictionary<string, object?> Properties);
