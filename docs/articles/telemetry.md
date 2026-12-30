# OpenTelemetry & Telemetry

DarkPeak.Functional emits metrics and traces for its resilience policies, pipelines, memoized function caches and, with `DarkPeak.Functional.Mediator` and `DarkPeak.Functional.Messaging`, Mediator requests and [messages](messaging.md), and records failed results on the current trace. The instrumentation is OpenTelemetry-compatible but has **no dependency on the OpenTelemetry SDK**: it uses the `System.Diagnostics.Metrics` and `System.Diagnostics` APIs that ship with .NET, and your application decides whether anything listens.

The instrumentation lives in core `DarkPeak.Functional` (the Mediator behavior and the messaging runtime live in their own packages and use the same names), so nothing extra is needed to produce it. The optional [`DarkPeak.Functional.OpenTelemetry`](#with-the-opentelemetry-package) package is a thin set of OpenTelemetry builder extensions that subscribes to it for you. Without the package, you call `AddMeter` and `AddSource` with the names yourself.

| Signal | How it reaches OpenTelemetry |
|--------|------------------------------|
| **Metrics** | Core `DarkPeak.Functional` emits them from a `Meter`. Subscribe with `AddDarkPeakFunctional()` from the OpenTelemetry package, or `AddMeter`. |
| **Traces** | Core `DarkPeak.Functional` emits them from an `ActivitySource`. Subscribe with `AddDarkPeakFunctional()` from the OpenTelemetry package, or `AddSource`. |
| **Logs** | Through `ILogger`, using [`DarkPeak.Functional.Logging`](logging.md). The OpenTelemetry logging provider exports them, correlated with the active span. Nothing to subscribe to. |

Metrics and traces do not depend on the Logging package, and the Logging package does not depend on them. Use either, or both.

## Enabling

### With the OpenTelemetry package

```bash
dotnet add package DarkPeak.Functional.OpenTelemetry
dotnet add package OpenTelemetry.Extensions.Hosting
dotnet add package OpenTelemetry.Exporter.OpenTelemetryProtocol
```

```csharp
using DarkPeak.Functional.OpenTelemetry;
using OpenTelemetry;
using OpenTelemetry.Resources;

builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService("orders-api"))
    .WithDarkPeakFunctional()
    .UseOtlpExporter();   // reads the standard OTEL_EXPORTER_OTLP_* environment variables
```

The package adds no instrumentation of its own. It has three extension methods in the `DarkPeak.Functional.OpenTelemetry` namespace:

| Method | Subscribes |
|--------|------------|
| `IOpenTelemetryBuilder.WithDarkPeakFunctional()` | The metrics and the tracing pipeline of the builder returned by `AddOpenTelemetry()`. It works before or after `WithMetrics` and `WithTracing`. |
| `MeterProviderBuilder.AddDarkPeakFunctional()` | The meter, for a metrics pipeline you configure on its own, such as inside `WithMetrics` or `Sdk.CreateMeterProviderBuilder()`. |
| `TracerProviderBuilder.AddDarkPeakFunctional()` | The activity source, for a tracing pipeline you configure on its own. |

Because the meter and the activity source are shared by the resilience policies, pipelines, memoized caches and the Mediator behavior, one call turns all of them on, including instrumentation added in later releases.

The package depends on core `DarkPeak.Functional` and `OpenTelemetry.Api.ProviderBuilderExtensions`, which brings in `OpenTelemetry.Api` but not the SDK. It needs version 1.15.3 or later, the first release without the known vulnerability [GHSA-g94r-2vxg-569j](https://github.com/advisories/GHSA-g94r-2vxg-569j) in `OpenTelemetry.Api`. `OpenTelemetry.Api` is backward compatible with older SDKs, so an application on an OpenTelemetry SDK from 1.8.0 (the first release with `IOpenTelemetryBuilder`) keeps its SDK and only the API package moves forward. The package's tests use the real SDK with an in-memory exporter. The test project takes the latest 1.x SDK by default, which is what CI runs, and accepts `-p:OpenTelemetryVersion=` to pin another; the helpers were also verified by hand against SDK 1.8.0, 1.9.0, 1.12.0 and 1.15.3, each with `OpenTelemetry.Api` 1.15.3.

### By name

Without the package, reference the names exposed by `FunctionalTelemetry` when you configure the OpenTelemetry .NET SDK in your application:

```bash
dotnet add package OpenTelemetry.Extensions.Hosting
dotnet add package OpenTelemetry.Exporter.OpenTelemetryProtocol
```

```csharp
using DarkPeak.Functional;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService("orders-api"))
    .WithMetrics(metrics => metrics.AddMeter(FunctionalTelemetry.MeterName))
    .WithTracing(tracing => tracing.AddSource(FunctionalTelemetry.ActivitySourceName))
    .UseOtlpExporter();   // reads the standard OTEL_EXPORTER_OTLP_* environment variables
```

`UseOtlpExporter()` configures one OTLP exporter for every signal. To configure each signal separately instead, call `AddOtlpExporter()` inside `WithMetrics` and `WithTracing`:

```csharp
builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics
        .AddMeter(FunctionalTelemetry.MeterName)
        .AddOtlpExporter())
    .WithTracing(tracing => tracing
        .AddSource(FunctionalTelemetry.ActivitySourceName)
        .AddOtlpExporter());
```

To export logs from the Logging package as well, add `.WithLogging()` to the same OpenTelemetry builder (before `UseOtlpExporter()` so the shared exporter covers it) and call `WithLogging(logger)` on your policies. See [Logging](logging.md).

Both names are `"DarkPeak.Functional"`. Anything that understands `System.Diagnostics.Metrics` and `ActivitySource` can subscribe to the same names; for a quick look without an exporter, `dotnet-counters monitor --counters DarkPeak.Functional` shows the metrics.

## Metrics

Meter `DarkPeak.Functional`.

| Instrument | Type | Unit | Description | Tags |
|------------|------|------|-------------|------|
| `darkpeak.functional.retry.attempts` | Counter | `{attempt}` | Retries started after a failed attempt | `error.type` |
| `darkpeak.functional.circuit_breaker.state_transitions` | Counter | `{transition}` | Circuit breaker state changes | `darkpeak.functional.circuit_breaker.state.from`, `darkpeak.functional.circuit_breaker.state.to` (`closed`, `open`, `half_open`) |
| `darkpeak.functional.bulkhead.rejections` | Counter | `{rejection}` | Requests rejected because the bulkhead was full (a call its caller cancels is not counted) | none |
| `darkpeak.functional.rate_limit.acquisitions` | Counter | `{attempt}` | Every attempt to acquire a permit | `darkpeak.functional.rate_limit.strategy`, `darkpeak.functional.rate_limit.outcome` |
| `darkpeak.functional.rate_limit.queue.duration` | Histogram | `s` | Pending waits only, excluding operation time | `darkpeak.functional.rate_limit.strategy`, `darkpeak.functional.rate_limit.outcome` |
| `darkpeak.functional.timeout.expirations` | Counter | `{timeout}` | Operations that exceeded their timeout | none |
| `darkpeak.functional.pipeline.step.duration` | Histogram | `s` | Duration of pipeline steps | `darkpeak.functional.pipeline.step.name`, `darkpeak.functional.pipeline.name` (named pipelines only), `error.type` (failed steps only) |
| `darkpeak.functional.cache.requests` | Counter | `{request}` | Lookups in a memoized function, split into hits and misses | `darkpeak.functional.cache.result` (`hit`, `miss`), `darkpeak.functional.cache.layer` (`memory`, `provider`; hits only), `darkpeak.functional.cache.name` (named caches only) |
| `darkpeak.functional.cache.evictions` | Counter | `{eviction}` | Entries dropped from an in-memory cache | `darkpeak.functional.cache.eviction.reason` (`size`, `expired`), `darkpeak.functional.cache.name` (named caches only) |
| `darkpeak.functional.mediator.request.duration` | Histogram | `s` | Duration of [Mediator](mediator.md#telemetry-and-logging) requests with a `Result` response type | `darkpeak.functional.mediator.message.type`, `error.type` (failed results, exceptions and cancellations) |
| `darkpeak.functional.messaging.publish.duration` | Histogram | `s` | Duration of publishing a [message](messaging.md#telemetry-and-logging) | `messaging.system`, `messaging.destination.name`, `error.type` (failed publishes only) |
| `darkpeak.functional.messaging.process.duration` | Histogram | `s` | Duration of handling one delivery, or one batch | `messaging.system`, `messaging.destination.name`, `darkpeak.functional.messaging.disposition` (`acknowledge`, `redeliver`, `dead_letter`; single deliveries) or `darkpeak.functional.messaging.result` (`success`, `failure`; batches) |
| `darkpeak.functional.messaging.request.duration` | Histogram | `s` | Duration of a [request](messaging-request-reply.md) until its reply, failure or timeout | `messaging.system`, `messaging.destination.name`, `error.type` (failed requests only) |
| `darkpeak.functional.messaging.batch.size` | Histogram | `{message}` | Messages handled together by a batch consumer | `messaging.system`, `messaging.destination.name` |
| `darkpeak.functional.messaging.dead_letters` | Counter | `{message}` | Messages the runtime dead-lettered | `messaging.system`, `messaging.destination.name`, `darkpeak.functional.messaging.dead_letter.reason` (`permanent`, `max_delivery_attempts`, `other`) |
| `darkpeak.functional.messaging.consumer.pauses` | Counter | `{pause}` | Times a consumer was paused | `darkpeak.functional.messaging.pause.reason` (`manual`, `dead_letter`, `circuit`) |
| `darkpeak.functional.messaging.outbox.dispatch` | Counter | `{message}` | [Outbox](messaging-outbox.md) entries by dispatch result | `darkpeak.functional.messaging.result` (`sent`, `rescheduled`, `parked`) |
| `darkpeak.functional.messaging.operations` | Counter | `{operation}` | Operator actions on consumers and dead letters | `darkpeak.functional.messaging.operation` (`pause`, `resume`, `replay`, `replay_dry_run`) |

Every tag is low cardinality: `error.type` names an `Error` subtype or an exception type, the circuit state is one of three fixed values, and the pipeline and step names are the fixed names you give them in code. Do not build those names from request data. The instruments carry no per-request or per-user values.

The meter reports the retries that were *started*, so a call that succeeds on its first attempt adds nothing, and a call that fails after three attempts adds two. The final failure is visible on the span (see below).

The pipeline histogram has no separate failure counter: the count of measurements that carry `error.type` is the number of failed steps. The histogram suggests second-scale bucket boundaries (1 ms to 10 s) to the SDK through `InstrumentAdvice`, because the SDK's default boundaries are tuned for milliseconds.

### Rate limits

Group [rate limit](rate-limiting.md) attempts by strategy (`fixed_window`, `sliding_window`, `token_bucket`) and outcome. Sum `rejected` and `queue_timeout` for the refusal count. `cancelled` and `disposed` are not refusals. `acquired` describes admission, not success: the operation can still fail. No client keys are recorded.

### Caches

The `Memoize` and `MemoizeResult` functions count every lookup and every dropped entry. The hit ratio of a cache is `hit / (hit + miss)` on `darkpeak.functional.cache.requests`, grouped by `darkpeak.functional.cache.name`:

```csharp
var prices = Memoize.Func<string, decimal>(
    LoadPrice,
    opts => opts.WithName("prices").WithExpiration(TimeSpan.FromMinutes(5)).WithMaxSize(1000));
```

- `darkpeak.functional.cache.name` comes from `WithName`. Use a fixed name, because it is a metric tag. The overloads without a `configure` callback cannot be named, so their lookups carry no name tag; the zero-argument `Memoize.Func` is a lazy singleton rather than a lookup cache and is not counted.
- A hit with `darkpeak.functional.cache.layer` = `provider` was answered by the external `ICacheProvider` after the in-memory cache missed; `memory` means the in-memory cache answered.
- An `expired` eviction is counted when an entry that outlived its time to live is next looked up, not at the moment it expires, because entries are not removed by a timer.
- `MemoizeResult` does not cache failures, so each failed call that ran the function counts as a miss. A call that waits for a computation of the same key that is already in flight counts as a memory hit, for every async memoized function.
- The same events are available to your own code through `MemoizeOptions.OnCacheEvent`, and to logs through `WithLogging`. See [Memoize](memoize.md#observing-the-cache).

## Traces

Activity source `DarkPeak.Functional`. Each execution through a policy or a pipeline is an internal span:

| Span name | Source | Attributes |
|-----------|--------|------------|
| `retry` | `RetryPolicy` | `darkpeak.functional.retry.max_attempts`, `darkpeak.functional.retry.attempt_count` |
| `circuit_breaker` | `CircuitBreakerPolicy` | `darkpeak.functional.circuit_breaker.state` (the state when the call arrived) |
| `timeout` | `TimeoutPolicy` | none |
| `bulkhead` | `BulkheadPolicy` | none |
| `rate_limit` | `RateLimitPolicy`, including wait and admitted work | `darkpeak.functional.rate_limit.strategy`, `darkpeak.functional.rate_limit.outcome` |
| `pipeline` | A built [`Pipeline`](pipeline.md) | `darkpeak.functional.pipeline.name` (named pipelines only) |
| `pipeline.step` | One step of a pipeline | `darkpeak.functional.pipeline.step.name`, `darkpeak.functional.pipeline.step.index`, `darkpeak.functional.pipeline.name` (named pipelines only) |
| `mediator.request` | A Mediator request that returns a `Result`, from `ResultTelemetryBehavior` | `darkpeak.functional.mediator.message.type` |
| `publish {destination}` | Publishing a [message](messaging.md#telemetry-and-logging) (producer span) | `messaging.system`, `messaging.destination.name`, `messaging.operation.type` (`send`), `messaging.message.id` |
| `process {queue}` | Handling a delivery (consumer span, a child of the publisher through the `traceparent` and `tracestate` message headers); a batch is one root span with a link per message | `messaging.system`, `messaging.destination.name`, `messaging.operation.type` (`process`), `messaging.message.id` (single deliveries), `darkpeak.functional.messaging.message.type` (several types on one queue) |

When a policy, a pipeline or a pipeline step returns a failed result, the span status is set to `Error` and the `error.type` attribute is set to the `Error` subtype name, for example `ExternalServiceError`, `CircuitBreakerOpenError`, `BulkheadRejectedError` or `TimeoutError`. A successful result leaves the status unset, which is what the OpenTelemetry conventions ask of instrumentation libraries.

Policies composed with [`ResiliencePolicy`](resilience-policy.md) nest in the order they are applied, so a trace shows what each layer did. The bulkhead span includes the time spent waiting in the queue:

```
timeout                      overall timeout
└── retry                    attempt_count = 2
    └── timeout              per-attempt timeout
        └── rate_limit       outcome = acquired
            └── circuit_breaker  state = closed
                └── bulkhead
```

Spans are children of whatever activity is current when the policy runs, so they appear under your HTTP request or message handler span automatically.

A built [pipeline](pipeline.md) records one `pipeline` span with a `pipeline.step` child for each step that runs, so a failed step is easy to find. Name the pipeline and its steps to make the trace readable; unnamed steps are called `step_1`, `step_2` and so on:

```
pipeline                     darkpeak.functional.pipeline.name = checkout
├── pipeline.step            step.name = validate, step.index = 1
├── pipeline.step            step.name = price, step.index = 2
└── pipeline.step            step.name = charge, step.index = 3, error.type = ExternalServiceError
```

When a step fails, the later steps do not run and have no span.

A [Mediator](mediator.md#telemetry-and-logging) request with a `Result<T, Error>` response type gets a `mediator.request` span when you register `AddDarkPeakMediatorTelemetry()`. A failed result sets the span status to `Error` and tags both the span and the duration histogram with the `Error` subtype. If a non-cancellation exception reaches the behavior instead, it sets the same status, uses the exception type for `error.type` and rethrows the exception unchanged. [Registration order](mediator.md#what-it-sees-depends-on-where-the-exception-handler-sits) determines which outcome telemetry sees.

Caller cancellation is different. When the request token is cancelled, `ResultExceptionHandler` lets `OperationCanceledException` through. Telemetry tags both the span and the duration histogram with `error.type` = `OperationCanceledException`, leaves the span status unset and rethrows the exception. Successful requests omit `error.type`.

> [!NOTE]
> A policy or pipeline span records the outcome of the `Result` that passes through it. An exception thrown by your delegate or step (including cancellation) propagates unchanged and is not recorded; the surrounding span, such as the ASP.NET Core request, is the place that records it. The Mediator behavior is the exception to this.

## Recording Failed Results

Use `RecordError` and `RecordFailure` from `DarkPeak.Functional.Extensions` to put your own failed results on a trace, the same way the policies do:

```csharp
using DarkPeak.Functional.Extensions;

// Records on Activity.Current when the result is a failure; a success is left untouched
var user = await httpClient
    .GetResultAsync<User>($"/api/users/{id}")
    .RecordFailure();

// Or record on a specific activity
using var activity = source.StartActivity("load-user");
var result = LoadUser(id).RecordFailure(activity);

// Or record an error you already have
activity.RecordError(new NotFoundError { Message = "User not found" });
```

A recorded error sets the activity status to `Error` and the `error.type` attribute to the `Error` subtype name. The error message is deliberately not recorded: messages often contain identifiers or other data you may not want in a tracing backend. Log it with `LogOnFailure` from [`DarkPeak.Functional.Logging`](logging.md) if you need it. The log record carries the trace and span IDs, so you can jump from the span to the message.

`RecordFailure` and `RecordError` do nothing when there is no activity, for example when no tracer is listening.

Chaining both is common:

```csharp
var order = await ProcessPayment(request)
    .RecordFailure()
    .LogOnFailure(logger, "Payment failed for order {OrderId}", request.OrderId);
```

## Cost When Nothing Is Listening

Telemetry is opt-in at runtime. When no meter listener or activity listener subscribes to the names above:

- `ActivitySource.StartActivity` returns `null`, and no span, tag or attribute value is created.
- Each counter is checked with `Instrument.Enabled` before any tag value is computed, so no tag or `KeyValuePair` work happens.
- Circuit state names are constant strings, so nothing is boxed or formatted.
- A pipeline run checks once whether anything observes it. If nothing does, it runs the plain step composition, so no per-step work happens at all.
- The Mediator behavior checks once per message. With no listener, no enabled histogram and no logger enabled at Warning, it hands the message straight to the next step. A logger that is enabled at Warning keeps it on the measured path, because failures have to be logged, but nothing is allocated for a successful request while no span or histogram is listening.

In a console benchmark with no listeners, `RetryPolicy.Execute` and `CircuitBreakerPolicy.Execute` allocated 0 bytes per call. A three-step synchronous pipeline allocated the same 96 bytes per call and took the same time, about 29 ns per call, as it did before pipelines were instrumented. The memoized hit paths allocated the same bytes per call as before caches were instrumented (0 bytes for the simple `Memoize.Func` hit, 48 bytes for a hit with `WithMaxSize`) and took the same time to within measurement noise, about 5 ns and 23 ns per call. Calling a Mediator behavior's `Handle` with no listeners allocated 0 bytes per call and took about 5.0 ns against 3.8 ns for calling the handler delegate directly; with a logger factory whose minimum level is Warning it also allocated 0 bytes and took about 10 ns.

## Testing

Use `MeterListener` and `ActivityListener` to assert on the telemetry from your own tests. No OpenTelemetry package is needed:

```csharp
using System.Diagnostics;
using System.Diagnostics.Metrics;

var retries = new List<long>();

using var meterListener = new MeterListener();
meterListener.InstrumentPublished = (instrument, listener) =>
{
    if (instrument.Meter.Name == FunctionalTelemetry.MeterName)
        listener.EnableMeasurementEvents(instrument);
};
meterListener.SetMeasurementEventCallback<long>(
    (instrument, value, tags, state) => retries.Add(value));
meterListener.Start();

using var activityListener = new ActivityListener
{
    ShouldListenTo = source => source.Name == FunctionalTelemetry.ActivitySourceName,
    Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
    ActivityStopped = activity => Console.WriteLine($"{activity.OperationName}: {activity.Status}"),
};
ActivitySource.AddActivityListener(activityListener);
```

The meter and activity source are process-wide, so a listener also sees measurements from other tests that run a policy at the same time. Run listener-based tests one at a time.

## API Reference

| Type | Members |
|------|---------|
| `FunctionalTelemetry` (namespace `DarkPeak.Functional`) | `MeterName`, `ActivitySourceName` constants |
| `OpenTelemetryBuilderExtensions` (namespace `DarkPeak.Functional.OpenTelemetry`) | `WithDarkPeakFunctional(IOpenTelemetryBuilder)`, `AddDarkPeakFunctional(MeterProviderBuilder)`, `AddDarkPeakFunctional(TracerProviderBuilder)` |
| `ActivityExtensions` (namespace `DarkPeak.Functional.Extensions`) | `RecordError(Activity?, Error)`, `RecordFailure` on `Result<T, TError>` and `Task<Result<T, TError>>` |
