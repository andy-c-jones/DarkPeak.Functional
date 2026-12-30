using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace DarkPeak.Functional.Mediator;

/// <summary>
/// The activity source and meter used by <see cref="ResultTelemetryBehavior{TMessage, TResponse}"/>. They carry the same
/// names as the ones in the core package, so an application subscribes to one name for everything.
/// </summary>
internal static class MediatorTelemetry
{
    internal const string LoggerCategory = "DarkPeak.Functional.Mediator";
    internal const string MessageTypeTag = "darkpeak.functional.mediator.message.type";
    internal const string ErrorTypeTag = "error.type";

    private static readonly string? Version = typeof(MediatorTelemetry).Assembly.GetName().Version?.ToString();

    internal static readonly ActivitySource Source = new(FunctionalTelemetry.ActivitySourceName, Version);

    private static readonly Meter Meter = new(FunctionalTelemetry.MeterName, Version);

    internal static readonly Histogram<double> RequestDuration = Meter.CreateHistogram<double>(
        "darkpeak.functional.mediator.request.duration",
        unit: "s",
        description: "Duration of Mediator requests that return a Result.",
        advice: new InstrumentAdvice<double>
        {
            HistogramBucketBoundaries = [0.001, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10],
        });
}
