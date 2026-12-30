using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace DarkPeak.Functional.Storage.S3;

/// <summary>
/// Reports what the store cannot return to the caller: a multipart upload that could not be aborted. It uses the same
/// names as the core package, so one subscription covers everything, and it never carries an object name, a bucket,
/// an upload id, a request id or an error message.
/// </summary>
internal static class S3Telemetry
{
    internal const string AbortFailedEvent = "storage.multipart_abort_failed";
    internal const string ProviderTag = "darkpeak.functional.storage.provider";
    internal const string ErrorTypeTag = "error.type";
    internal const string StatusCodeTag = "http.response.status_code";
    internal const string ProviderCodeTag = "darkpeak.functional.storage.provider_code";

    private static readonly string? Version = typeof(S3Telemetry).Assembly.GetName().Version?.ToString();

    private static readonly Meter Meter = new(FunctionalTelemetry.MeterName, Version);

    internal static readonly Counter<long> AbortFailures = Meter.CreateCounter<long>(
        "darkpeak.functional.storage.multipart.abort.failures",
        unit: "{upload}",
        description: "Multipart uploads that failed and then could not be aborted, so their parts stay billed until another abort or a lifecycle rule removes them.");

    // Counts the failed abort and, when a DarkPeak.Functional span is current (the one WithTelemetry starts for the
    // write), adds an event to it. Everything recorded is a type name or a protocol value, never text from the service.
    internal static void RecordAbortFailure(string errorType, int? status, string? providerCode)
    {
        if (AbortFailures.Enabled)
        {
            AbortFailures.Add(
                1,
                new KeyValuePair<string, object?>(ProviderTag, S3ObjectStore.ProviderName),
                new KeyValuePair<string, object?>(ErrorTypeTag, errorType));
        }

        if (Activity.Current is { IsAllDataRequested: true, Source.Name: FunctionalTelemetry.ActivitySourceName } activity)
        {
            var tags = new ActivityTagsCollection
            {
                { ProviderTag, S3ObjectStore.ProviderName },
                { ErrorTypeTag, errorType },
            };
            if (status is { } statusCode)
            {
                tags[StatusCodeTag] = statusCode;
            }

            if (!string.IsNullOrEmpty(providerCode))
            {
                tags[ProviderCodeTag] = providerCode;
            }

            activity.AddEvent(new ActivityEvent(AbortFailedEvent, tags: tags));
        }
    }
}
