using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace DarkPeak.Functional.Messaging;

/// <summary>
/// The activity source and meter of the messaging runtime. They carry the same names as the ones in the core package, so an application
/// subscribes to one name for everything. Spans follow the OpenTelemetry messaging conventions (<c>publish {destination}</c> and
/// <c>process {queue}</c>, <c>messaging.*</c> attributes, links for batches); the trace context travels in the <c>traceparent</c> header.
/// </summary>
internal static class MessagingTelemetry
{
    internal const string LoggerCategory = "DarkPeak.Functional.Messaging";
    internal const string DispositionTag = "darkpeak.functional.messaging.disposition";
    internal const string MessageTypeTag = "darkpeak.functional.messaging.message.type";
    internal const string DeadLetterReasonTag = "darkpeak.functional.messaging.dead_letter.reason";
    internal const string PauseReasonTag = "darkpeak.functional.messaging.pause.reason";
    internal const string ResultTag = "darkpeak.functional.messaging.result";
    internal const string ErrorTypeTag = "error.type";

    private static readonly string? Version = typeof(MessagingTelemetry).Assembly.GetName().Version?.ToString();

    internal static readonly ActivitySource Source = new(FunctionalTelemetry.ActivitySourceName, Version);

    private static readonly Meter Meter = new(FunctionalTelemetry.MeterName, Version);

    private static readonly InstrumentAdvice<double> DurationAdvice = new()
    {
        HistogramBucketBoundaries = [0.001, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30],
    };

    internal static readonly Histogram<double> PublishDuration = Meter.CreateHistogram(
        "darkpeak.functional.messaging.publish.duration", unit: "s", description: "Duration of publishing a message.", advice: DurationAdvice);

    internal static readonly Histogram<double> ProcessDuration = Meter.CreateHistogram(
        "darkpeak.functional.messaging.process.duration", unit: "s", description: "Duration of handling one delivery or one batch.", advice: DurationAdvice);

    internal static readonly Histogram<double> RequestDuration = Meter.CreateHistogram(
        "darkpeak.functional.messaging.request.duration", unit: "s", description: "Duration of a request until its reply, failure or timeout.", advice: DurationAdvice);

    internal static readonly Counter<long> DeadLetters = Meter.CreateCounter<long>(
        "darkpeak.functional.messaging.dead_letters", unit: "{message}", description: "Messages the runtime dead-lettered.");

    internal static readonly Counter<long> ConsumerPauses = Meter.CreateCounter<long>(
        "darkpeak.functional.messaging.consumer.pauses", unit: "{pause}", description: "Times a consumer was paused.");

    internal static readonly Histogram<long> BatchSize = Meter.CreateHistogram<long>(
        "darkpeak.functional.messaging.batch.size", unit: "{message}", description: "Number of messages handled together by a batch consumer.");

    internal static readonly Counter<long> OutboxDispatch = Meter.CreateCounter<long>(
        "darkpeak.functional.messaging.outbox.dispatch", unit: "{message}", description: "Outbox entries by dispatch result.");

    internal static readonly Counter<long> Operations = Meter.CreateCounter<long>(
        "darkpeak.functional.messaging.operations", unit: "{operation}", description: "Operator actions on consumers and dead letters.");

    internal static bool IsObserved => Source.HasListeners();

    internal static string NameOf(Disposition disposition) => disposition switch
    {
        Acknowledge => "acknowledge",
        Redeliver => "redeliver",
        DeadLetter => "dead_letter",
    };

    internal static void RecordProcess(string system, string queue, Disposition disposition, TimeSpan elapsed)
    {
        if (!ProcessDuration.Enabled)
            return;

        ProcessDuration.Record(
            elapsed.TotalSeconds,
            new TagList { { "messaging.system", system }, { "messaging.destination.name", queue }, { DispositionTag, NameOf(disposition) } });
    }

    internal static void RecordRequest(string system, string destination, TimeSpan elapsed, Error? error)
    {
        if (!RequestDuration.Enabled)
            return;

        var tags = new TagList { { "messaging.system", system }, { "messaging.destination.name", destination } };
        if (error is not null)
            tags.Add(ErrorTypeTag, error.GetType().Name);

        RequestDuration.Record(elapsed.TotalSeconds, tags);
    }

    internal static void RecordBatch(string system, string queue, TimeSpan elapsed, int size, int failed)
    {
        if (BatchSize.Enabled)
            BatchSize.Record(size, new TagList { { "messaging.system", system }, { "messaging.destination.name", queue } });

        if (!ProcessDuration.Enabled)
            return;

        ProcessDuration.Record(
            elapsed.TotalSeconds,
            new TagList { { "messaging.system", system }, { "messaging.destination.name", queue }, { ResultTag, failed == 0 ? "success" : "failure" } });
    }

    internal static void RecordDeadLetter(string system, string queue, string reason)
    {
        if (!DeadLetters.Enabled)
            return;

        DeadLetters.Add(
            1,
            new TagList { { "messaging.system", system }, { "messaging.destination.name", queue }, { DeadLetterReasonTag, DeadLetterReasonCategory(reason) } });
    }

    internal static void RecordPublish(string system, string destination, TimeSpan elapsed, Error? error)
    {
        if (!PublishDuration.Enabled)
            return;

        var tags = new TagList { { "messaging.system", system }, { "messaging.destination.name", destination } };
        if (error is not null)
            tags.Add(ErrorTypeTag, error.GetType().Name);

        PublishDuration.Record(elapsed.TotalSeconds, tags);
    }

    internal static Activity? StartPublish(string system, string destination, string messageId)
    {
        var activity = Source.StartActivity($"publish {destination}", ActivityKind.Producer);
        if (activity is null)
            return null;

        activity.SetTag("messaging.system", system);
        activity.SetTag("messaging.destination.name", destination);
        activity.SetTag("messaging.operation.type", "send");
        activity.SetTag("messaging.message.id", messageId);
        return activity;
    }

    internal static Activity? StartProcess(string system, Delivery delivery)
    {
        var (traceId, traceState) = Extract(delivery.Headers);
        var activity = Source.StartActivity($"process {delivery.Source}", ActivityKind.Consumer, traceId);
        if (activity is null)
            return null;

        activity.TraceStateString = traceState;
        activity.SetTag("messaging.system", system);
        activity.SetTag("messaging.destination.name", delivery.Source);
        activity.SetTag("messaging.operation.type", "process");
        activity.SetTag("messaging.message.id", delivery.MessageId);
        return activity;
    }

    // A batch is one span with a link to the trace context of every message in it.
    internal static Activity? StartBatch(string system, string queue, IEnumerable<Delivery> deliveries)
    {
        if (!Source.HasListeners())
            return null;

        var links = new List<ActivityLink>();
        foreach (var delivery in deliveries)
        {
            var (traceId, traceState) = Extract(delivery.Headers);
            if (ActivityContext.TryParse(traceId, traceState, out var context))
                links.Add(new ActivityLink(context));
        }

        // A batch span is a root with links, never the child of whatever span the transport's thread happens to carry (the in-memory transport
        // delivers on the publisher's flow). The batch runs on its own task, so clearing the ambient activity here affects nobody else.
        Activity.Current = null;
        var activity = Source.StartActivity($"process {queue}", ActivityKind.Consumer, parentContext: default, links: links);
        activity?.SetTag("messaging.system", system);
        activity?.SetTag("messaging.destination.name", queue);
        activity?.SetTag("messaging.operation.type", "process");
        return activity;
    }

    internal static Dictionary<string, string> Inject(Activity? activity)
    {
        var headers = new Dictionary<string, string>();
        DistributedContextPropagator.Current.Inject(
            activity,
            headers,
            static (carrier, name, value) => ((Dictionary<string, string>)carrier!)[name] = value);
        return headers;
    }

    internal static string DeadLetterReasonCategory(string reason) => reason switch
    {
        _ when reason.StartsWith("Permanent", StringComparison.Ordinal) => "permanent",
        "MaxDeliveryAttemptsExceeded" => "max_delivery_attempts",
        _ => "other",
    };

    private static (string? TraceId, string? TraceState) Extract(IReadOnlyDictionary<string, string> headers)
    {
        DistributedContextPropagator.Current.ExtractTraceIdAndState(
            headers,
            static (object? carrier, string name, out string? value, out IEnumerable<string>? values) =>
            {
                values = null;
                ((IReadOnlyDictionary<string, string>)carrier!).TryGetValue(name, out value);
            },
            out var traceId,
            out var traceState);

        return (traceId, traceState);
    }
}
