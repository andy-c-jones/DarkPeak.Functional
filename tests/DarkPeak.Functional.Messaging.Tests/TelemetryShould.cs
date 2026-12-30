using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using DarkPeak.Functional.Messaging.InMemory;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Messaging.Tests;

// The activity source and the meter are process-wide, so every assertion is scoped to a queue that only its own test uses.
[NotInParallel]
public sealed class TelemetryShould
{
    private sealed record Measurement(string Instrument, double Value, IReadOnlyDictionary<string, object?> Tags);

    private sealed class Capture : IDisposable
    {
        private readonly ActivityListener _activities;
        private readonly MeterListener _meters = new();
        private readonly ConcurrentQueue<Activity> _stopped = new();
        private readonly ConcurrentQueue<Measurement> _measurements = new();

        public Capture()
        {
            _activities = new ActivityListener
            {
                ShouldListenTo = source => source.Name == FunctionalTelemetry.ActivitySourceName,
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = _stopped.Enqueue,
            };
            ActivitySource.AddActivityListener(_activities);

            _meters.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == FunctionalTelemetry.MeterName)
                    listener.EnableMeasurementEvents(instrument);
            };
            _meters.SetMeasurementEventCallback<double>(Record);
            _meters.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags, null));
            _meters.Start();
        }

        public IReadOnlyList<Activity> Activities => [.. _stopped];

        public IReadOnlyList<Measurement> Measurements => [.. _measurements];

        public IEnumerable<Measurement> Of(string instrument, string key, object? value) =>
            Measurements.Where(m => m.Instrument == instrument && m.Tags.TryGetValue(key, out var tag) && Equals(tag, value));

        public void Dispose()
        {
            _activities.Dispose();
            _meters.Dispose();
        }

        private void Record<T>(Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
            where T : struct
        {
            _measurements.Enqueue(new Measurement(instrument.Name, Convert.ToDouble(value), tags.ToArray().ToDictionary(t => t.Key, t => t.Value)));
        }
    }

    private static async Task<T> EventuallyAsync<T>(Func<T?> probe) where T : class
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (probe() is not { } found)
            await Task.Delay(10, timeout.Token);

        return probe()!;
    }

    private static ConsumerOptions Fast(ConsumerOptions options, string queue) =>
        options with { Queue = queue, RedeliveryBackoff = _ => TimeSpan.FromMilliseconds(5), ShutdownGracePeriod = TimeSpan.FromSeconds(1) };

    [Test]
    public async Task Continue_the_trace_of_the_publisher_in_the_consumer_through_the_traceparent_header()
    {
        using var capture = new Capture();
        var recorder = new Recorder();
        var headers = new TaskCompletionSource<IReadOnlyDictionary<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var script = new Script<OrderPlaced>
        {
            Handle = (_, context, _) =>
            {
                headers.TrySetResult(context.Headers);
                return Task.FromResult(Script<OrderPlaced>.Ok);
            },
        };
        await using var host = await MessagingTestHost.StartAsync(
            builder => builder
                .MapPublisher<OrderPlaced>("telemetry-trace")
                .AddConsumer<OrderPlaced, ScriptedHandler<OrderPlaced>>(o => Fast(o, "telemetry-trace")),
            services => services.AddSingleton(script).AddSingleton(recorder));

        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        var received = await headers.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var publish = await EventuallyAsync(() => capture.Activities.FirstOrDefault(a => a.OperationName == "publish telemetry-trace"));
        var process = await EventuallyAsync(() => capture.Activities.FirstOrDefault(a => a.OperationName == "process telemetry-trace"));

        await Assert.That(received.ContainsKey("traceparent")).IsTrue();
        await Assert.That(process.TraceId).IsEqualTo(publish.TraceId);
        await Assert.That(process.ParentSpanId).IsEqualTo(publish.SpanId);
        await Assert.That(publish.Kind).IsEqualTo(ActivityKind.Producer);
        await Assert.That(process.Kind).IsEqualTo(ActivityKind.Consumer);
        await Assert.That(process.GetTagItem("messaging.system")).IsEqualTo("in_memory");
        await Assert.That(process.GetTagItem("messaging.destination.name")).IsEqualTo("telemetry-trace");
        await Assert.That(process.GetTagItem("messaging.operation.type")).IsEqualTo("process");
        await Assert.That(process.GetTagItem(MessagingTelemetryNames.Disposition)).IsEqualTo("acknowledge");
    }

    [Test]
    public async Task Mark_the_process_span_as_failed_with_the_error_type_and_never_the_message()
    {
        using var capture = new Capture();
        var script = new Script<OrderPlaced>
        {
            Handle = (_, _, _) => Task.FromResult(Script<OrderPlaced>.Fail(new ValidationError { Message = "card 4111 1111 1111 1111 is invalid" })),
        };
        await using var host = await MessagingTestHost.StartAsync(
            builder => builder
                .MapPublisher<OrderPlaced>("telemetry-fail")
                .AddConsumer<OrderPlaced, ScriptedHandler<OrderPlaced>>(o => Fast(o, "telemetry-fail")),
            services => services.AddSingleton(script).AddSingleton(new Recorder()));

        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        var process = await EventuallyAsync(() => capture.Activities.FirstOrDefault(a => a.OperationName == "process telemetry-fail"));

        await Assert.That(process.Status).IsEqualTo(ActivityStatusCode.Error);
        await Assert.That(process.GetTagItem("error.type")).IsEqualTo("ValidationError");
        await Assert.That(process.StatusDescription ?? "").DoesNotContain("4111");
        await Assert.That(process.GetTagItem(MessagingTelemetryNames.Disposition)).IsEqualTo("dead_letter");
    }

    [Test]
    public async Task Record_publish_and_process_durations_and_dead_letters()
    {
        using var capture = new Capture();
        var script = new Script<OrderPlaced>
        {
            Handle = (message, _, _) => Task.FromResult(message.Id == "bad"
                ? Script<OrderPlaced>.Fail(new ValidationError { Message = "no" })
                : Script<OrderPlaced>.Ok),
        };
        await using var host = await MessagingTestHost.StartAsync(
            builder => builder
                .MapPublisher<OrderPlaced>("telemetry-metrics")
                .AddConsumer<OrderPlaced, ScriptedHandler<OrderPlaced>>(o => Fast(o, "telemetry-metrics")),
            services => services.AddSingleton(script).AddSingleton(new Recorder()));

        await host.Publisher.PublishAsync(new OrderPlaced("ok"));
        await host.Publisher.PublishAsync(new OrderPlaced("bad"));
        await EventuallyAsync(() => capture.Of("darkpeak.functional.messaging.dead_letters", "messaging.destination.name", "telemetry-metrics").FirstOrDefault());

        var published = capture.Of("darkpeak.functional.messaging.publish.duration", "messaging.destination.name", "telemetry-metrics").ToList();
        var processed = capture.Of("darkpeak.functional.messaging.process.duration", "messaging.destination.name", "telemetry-metrics").ToList();
        var dead = capture.Of("darkpeak.functional.messaging.dead_letters", "messaging.destination.name", "telemetry-metrics").Single();

        await Assert.That(published.Count).IsEqualTo(2);
        await Assert.That(processed.Select(m => (string)m.Tags[MessagingTelemetryNames.Disposition]!).Order()).IsEquivalentTo(["acknowledge", "dead_letter"]);
        await Assert.That(dead.Tags[MessagingTelemetryNames.DeadLetterReason]).IsEqualTo("permanent");
    }

    [Test]
    public async Task Count_a_pause_with_its_reason()
    {
        using var capture = new Capture();
        await using var host = await MessagingTestHost.StartAsync(
            builder => builder.AddConsumer<OrderPlaced, ScriptedHandler<OrderPlaced>>(o => Fast(o, "telemetry-pause")),
            services => services.AddSingleton(new Script<OrderPlaced>()).AddSingleton(new Recorder()));

        await host.Control.PauseAsync("telemetry-pause");
        var pause = await EventuallyAsync(() => capture.Of("darkpeak.functional.messaging.consumer.pauses", MessagingTelemetryNames.PauseReason, "manual").FirstOrDefault());

        await Assert.That(pause.Value).IsEqualTo(1);
    }

    [Test]
    public async Task Link_a_batch_span_to_the_trace_of_every_message_in_it()
    {
        using var capture = new Capture();
        var recorder = new Recorder();
        await using var host = await MessagingTestHost.StartAsync(
            builder => builder
                .MapPublisher<OrderPlaced>("telemetry-batch")
                .AddBatchConsumer<OrderPlaced, ScriptedBatchHandler>(o => Fast(o, "telemetry-batch") with
                {
                    MaxBatchSize = 2,
                    MaxBatchWait = TimeSpan.FromMilliseconds(500),
                }),
            services => services.AddSingleton(new Batches { Sorted = true }).AddSingleton(recorder));

        await host.Publisher.PublishAsync(new OrderPlaced("a"));
        await host.Publisher.PublishAsync(new OrderPlaced("b"));
        await recorder.WaitForAsync(1);
        var batch = await EventuallyAsync(() => capture.Activities.FirstOrDefault(a => a.OperationName == "process telemetry-batch"));
        var publishes = capture.Activities.Where(a => a.OperationName == "publish telemetry-batch").Select(a => a.SpanId).ToList();

        await Assert.That(batch.Links.Select(link => link.Context.SpanId)).IsEquivalentTo(publishes);
        await Assert.That(batch.GetTagItem("messaging.batch.message_count")).IsEqualTo(2);
        await Assert.That(batch.ParentId).IsNull();
    }

    [Test]
    public async Task Carry_the_trace_context_of_the_code_that_staged_an_outbox_entry_to_the_consumer()
    {
        using var source = new ActivitySource("outbox-trace-test");
        using var listener = new ActivityListener
        {
            ShouldListenTo = candidate => candidate.Name == "outbox-trace-test",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        var headers = new TaskCompletionSource<IReadOnlyDictionary<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var script = new Script<OrderPlaced>
        {
            Handle = (_, context, _) =>
            {
                headers.TrySetResult(context.Headers);
                return Task.FromResult(Script<OrderPlaced>.Ok);
            },
        };
        await using var host = await MessagingTestHost.StartAsync(
            builder => builder
                .UseInMemoryOutbox()
                .MapPublisher<OrderPlaced>("telemetry-outbox")
                .AddOutboxDispatcher(o => o with { PollInterval = TimeSpan.FromMilliseconds(10) })
                .AddConsumer<OrderPlaced, ScriptedHandler<OrderPlaced>>(o => Fast(o, "telemetry-outbox")),
            services => services.AddSingleton(script).AddSingleton(new Recorder()));

        string traceId;
        OutboxEntry entry;
        using (var outer = source.StartActivity("business transaction"))
        {
            traceId = outer!.TraceId.ToString();
            entry = host.Services.GetRequiredService<IOutbox>().Stage(new OrderPlaced("a")).GetValueOrThrow();
        }

        host.Services.GetRequiredService<InMemoryOutboxStore>().Add(entry);
        var received = await headers.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(entry.Headers["traceparent"]).Contains(traceId);
        await Assert.That(received["traceparent"]).Contains(traceId);
        await Assert.That(entry.CorrelationId).IsEqualTo(traceId);
    }
}

// The tag names are public contract (they are in docs/articles/messaging.md), so the tests spell them out instead of reading the constants.
internal static class MessagingTelemetryNames
{
    internal const string Disposition = "darkpeak.functional.messaging.disposition";
    internal const string DeadLetterReason = "darkpeak.functional.messaging.dead_letter.reason";
    internal const string PauseReason = "darkpeak.functional.messaging.pause.reason";
}
