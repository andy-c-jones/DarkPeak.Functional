# OpenTelemetry & Telemetry

DarkPeak.Functional emits metrics and traces for its resilience policies, and records failed results on the current trace. The instrumentation is OpenTelemetry-compatible but has **no dependency on the OpenTelemetry SDK**: it uses the `System.Diagnostics.Metrics` and `System.Diagnostics` APIs that ship with .NET, and your application decides whether anything listens.

There is no separate telemetry package, and nothing to install beyond the OpenTelemetry packages your application already uses.

| Signal | How it reaches OpenTelemetry |
|--------|------------------------------|
| **Metrics** | Core `DarkPeak.Functional` emits them from a `Meter`. Subscribe with `AddMeter`. |
| **Traces** | Core `DarkPeak.Functional` emits them from an `ActivitySource`. Subscribe with `AddSource`. |
| **Logs** | Through `ILogger`, using [`DarkPeak.Functional.Logging`](logging.md). The OpenTelemetry logging provider exports them, correlated with the active span. |

Metrics and traces do not depend on the Logging package, and the Logging package does not depend on them. Use either, or both.

## Enabling

Reference the names exposed by `FunctionalTelemetry` when you configure the OpenTelemetry .NET SDK in your application:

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

Meter `DarkPeak.Functional`. All instruments are counters.

| Instrument | Unit | Description | Tags |
|------------|------|-------------|------|
| `darkpeak.functional.retry.attempts` | `{attempt}` | Retries started after a failed attempt | `error.type` |
| `darkpeak.functional.circuit_breaker.state_transitions` | `{transition}` | Circuit breaker state changes | `darkpeak.functional.circuit_breaker.state.from`, `darkpeak.functional.circuit_breaker.state.to` (`closed`, `open`, `half_open`) |
| `darkpeak.functional.bulkhead.rejections` | `{rejection}` | Requests rejected because the bulkhead was full | none |
| `darkpeak.functional.timeout.expirations` | `{timeout}` | Operations that exceeded their timeout | none |

Every tag is low cardinality: `error.type` is the name of an `Error` subtype, and the circuit state is one of three fixed values. The counters carry no per-request or per-user values.

The meter reports the retries that were *started*, so a call that succeeds on its first attempt adds nothing, and a call that fails after three attempts adds two. The final failure is visible on the span (see below).

## Traces

Activity source `DarkPeak.Functional`. Each execution through a policy is an internal span:

| Span name | Policy | Attributes |
|-----------|--------|------------|
| `retry` | `RetryPolicy` | `darkpeak.functional.retry.max_attempts`, `darkpeak.functional.retry.attempt_count` |
| `circuit_breaker` | `CircuitBreakerPolicy` | `darkpeak.functional.circuit_breaker.state` (the state when the call arrived) |
| `timeout` | `TimeoutPolicy` | none |
| `bulkhead` | `BulkheadPolicy` | none |

When the policy returns a failed result, the span status is set to `Error` and the `error.type` attribute is set to the `Error` subtype name, for example `ExternalServiceError`, `CircuitBreakerOpenError`, `BulkheadRejectedError` or `TimeoutError`. A successful result leaves the status unset, which is what the OpenTelemetry conventions ask of instrumentation libraries.

Policies composed with [`ResiliencePolicy`](resilience-policy.md) nest in the order they are applied, so a trace shows what each layer did. The bulkhead span includes the time spent waiting in the queue:

```
timeout                      overall timeout
└── retry                    attempt_count = 2
    └── timeout              per-attempt timeout
        └── circuit_breaker  state = closed
            └── bulkhead
```

Spans are children of whatever activity is current when the policy runs, so they appear under your HTTP request or message handler span automatically.

> [!NOTE]
> A policy span records the outcome of the `Result` that passes through it. An exception thrown by your delegate (including cancellation) propagates unchanged and is not recorded by the policy; the surrounding span, such as the ASP.NET Core request, is the place that records it.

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

In a console benchmark with no listeners, `RetryPolicy.Execute` and `CircuitBreakerPolicy.Execute` allocated 0 bytes per call.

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
| `ActivityExtensions` (namespace `DarkPeak.Functional.Extensions`) | `RecordError(Activity?, Error)`, `RecordFailure` on `Result<T, TError>` and `Task<Result<T, TError>>` |
