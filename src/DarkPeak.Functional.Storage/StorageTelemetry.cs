using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace DarkPeak.Functional.Storage;

/// <summary>
/// The activity source and meter used by the storage telemetry. They carry the same names as the ones in the core
/// package, so an application subscribes to one name for everything.
/// </summary>
internal static class StorageTelemetry
{
    internal const string OperationTag = "darkpeak.functional.storage.operation";
    internal const string ProviderTag = "darkpeak.functional.storage.provider";
    internal const string ErrorTypeTag = "error.type";

    private static readonly string? Version = typeof(StorageTelemetry).Assembly.GetName().Version?.ToString();

    internal static readonly ActivitySource Source = new(FunctionalTelemetry.ActivitySourceName, Version);

    private static readonly Meter Meter = new(FunctionalTelemetry.MeterName, Version);

    internal static readonly Histogram<double> OperationDuration = Meter.CreateHistogram<double>(
        "darkpeak.functional.storage.operation.duration",
        unit: "s",
        description: "Duration of object store operations. For reads it covers opening the object, not consuming it.",
        advice: new InstrumentAdvice<double>
        {
            HistogramBucketBoundaries = [0.001, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60],
        });

    internal static readonly Counter<long> Transferred = Meter.CreateCounter<long>(
        "darkpeak.functional.storage.transferred",
        unit: "By",
        description: "Bytes written to and read from object stores.");

    internal static readonly Counter<long> ListIgnored = Meter.CreateCounter<long>(
        "darkpeak.functional.storage.list.ignored",
        unit: "{entry}",
        description: "Folder markers that a listing skipped because the store was told to ignore them.");

    internal static bool IsObserved => Source.HasListeners() || OperationDuration.Enabled || Transferred.Enabled;

    internal static void RecordIgnoredFolderMarker(string provider)
    {
        if (ListIgnored.Enabled)
        {
            ListIgnored.Add(1, new KeyValuePair<string, object?>(ProviderTag, provider));
        }
    }
}
