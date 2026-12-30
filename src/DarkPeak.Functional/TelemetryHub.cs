using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace DarkPeak.Functional;

/// <summary>
/// The single <see cref="ActivitySource"/> and <see cref="Meter"/> shared by every instrumented feature in
/// this assembly, so applications subscribe to one name.
/// </summary>
internal static class TelemetryHub
{
    private static readonly string? Version = typeof(TelemetryHub).Assembly.GetName().Version?.ToString();

    internal static readonly ActivitySource Source = new(FunctionalTelemetry.ActivitySourceName, Version);

    internal static readonly Meter Meter = new(FunctionalTelemetry.MeterName, Version);
}
