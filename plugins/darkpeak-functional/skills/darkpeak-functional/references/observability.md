# Observability: Logging and OpenTelemetry

Use when the project already logs with `ILogger` or exports telemetry with OpenTelemetry and you would otherwise write `if (result is Failure) logger.Log...`, `OnRetry(... logger...)` callbacks, `ActivitySource` or `Meter` code, or `AddMeter("DarkPeak.Functional")` strings by hand. Do not add either package to a project that does not log or trace.

Packages and what they are:

- `DarkPeak.Functional.Logging`: `ILogger` helpers only (`Microsoft.Extensions.Logging.Abstractions`, no concrete logger). Add: `dotnet add package DarkPeak.Functional.Logging`.
- `DarkPeak.Functional.OpenTelemetry`: three builder extensions that subscribe an OpenTelemetry host to the library's meter and activity source. It depends only on `OpenTelemetry.Api.ProviderBuilderExtensions`, not the SDK; the application brings `OpenTelemetry.Extensions.Hosting` and an exporter. Add: `dotnet add package DarkPeak.Functional.OpenTelemetry`.
- Core `DarkPeak.Functional` already emits the metrics and traces with the BCL `System.Diagnostics` APIs and no OpenTelemetry reference. With no listener subscribed it costs nothing, so nothing here needs to be switched on in library code.

| Need | API | Notes |
|---|---|---|
| Log a failed `Result` | `LogOnFailure(logger, "template {Arg}", arg)` on `Result` and `Task<Result>` | `Warning` by default; pass a `LogLevel` after the logger to change it. Returns the original result, so the chain continues |
| Log an empty `Option` | `LogOnNone(...)` on `Option` and `Task<Option>` | `Information` by default |
| Log an invalid `Validation` | `LogOnInvalid(...)` on `Validation` and `Task<Validation>` | `Warning` by default; every accumulated error is included |
| Log retries, breaker state, rejections | `WithLogging(logger)` on `RetryPolicy`, `CircuitBreakerPolicy`, `BulkheadPolicy` and on their builders inside `ResiliencePolicy` | Event IDs 1 to 3. Adds to the existing hooks; yours still run |
| Log rate limit denials and queue expiry | `WithLogging(logger)` on `RateLimitPolicyBuilder` before `Build()` | `RateLimitRejected` (10, Warning) with `ErrorCode` and `RetryAfterMs`, never caller cancellation or shutdown |
| Log pipeline steps | `WithLogging(logger)` on `Pipeline.IPipelineBuilder<,,>` and `Pipeline.IAsyncPipelineBuilder<,,>` | Step started and succeeded at `Debug`, failed at `Warning` (IDs 4 to 6). Name the pipeline and steps |
| Log cache activity | `WithLogging(logger)` on `MemoizeOptions` (inside the `configure` callback) | Hit and miss at `Debug`, dropped entry at `Information` (IDs 7 to 9). Keys and values are never logged |
| Export the library's telemetry | `WithDarkPeakFunctional()` on `IOpenTelemetryBuilder` | Works before or after `WithMetrics` and `WithTracing`. Or `AddDarkPeakFunctional()` on `MeterProviderBuilder` and on `TracerProviderBuilder` |
| Subscribe without the package | `AddMeter` and `AddSource` with `FunctionalTelemetry.MeterName` and `FunctionalTelemetry.ActivitySourceName` | Both are `"DarkPeak.Functional"`. The Mediator behavior uses the same names |
| Mark your own span as failed | `RecordFailure()` on `Result` and `Task<Result>`, `RecordError(error)` on `Activity?` | Sets the status to `Error` and `error.type` to the `Error` subtype name. The message is not recorded. A no-op when there is no activity |

```csharp
public sealed class AccountService(ILogger<AccountService> logger)
{
    public Task<Result<Account, Error>> LoadAsync(string id, Func<string, Task<Result<Account, Error>>> fetch) =>
        fetch(id).LogOnFailure(logger, "Loading account {AccountId} failed", id);

    public Option<Account> Find(IEnumerable<Account> accounts, string id) =>
        accounts.FirstOrNone(account => account.Id == id)
            .LogOnNone(logger, "No account {AccountId}", id);

    public Validation<SignUp, ValidationError> Check(Validation<SignUp, ValidationError> validated) =>
        validated.LogOnInvalid(logger, LogLevel.Information, "Sign-up rejected");
}
```

```csharp
public static class LoggedPolicies
{
    public static RetryPolicy Retrying(ILogger logger) =>
        Retry.WithMaxAttempts(3)
            .WithBackoff(Backoff.Exponential(TimeSpan.FromMilliseconds(200)))
            .WithRetryWhen(error => error is ExternalServiceError or TimeoutError)
            .WithLogging(logger);

    public static CircuitBreakerPolicy Breaker(ILogger logger) =>
        CircuitBreaker.WithFailureThreshold(5).WithLogging(logger);

    public static BulkheadPolicy Limiter(ILogger logger) =>
        Bulkhead.WithMaxConcurrency(8).WithMaxQueueSize(16).WithLogging(logger);

    // Inside a composite, log through each policy's builder.
    public static ResiliencePolicy<Error> Composite(ILogger logger) =>
        ResiliencePolicy.Create<Error>()
            .WithRetry(retry => retry
                .WithMaxAttempts(3)
                .WithRetryWhen(error => error is ExternalServiceError)
                .WithLogging(logger))
            .WithCircuitBreaker(breaker => breaker.WithFailureThreshold(5).WithLogging(logger))
            .WithBulkhead(bulkhead => bulkhead.WithMaxConcurrency(8).WithLogging(logger))
            .Build();
}
```

```csharp
    // Names are fixed values: they become log properties, span names and metric tags.
    public static Func<string, Result<int, Error>> Import(ILogger logger) =>
        Pipeline.Create<string, Error>("import")
            .WithLogging(logger)
            .Then("parse", input => Parse(input))
            .Then("double", number => number * 2)
            .Build();
```

```csharp
    // Name the cache so hits, misses and evictions are labelled. Keys and values are never logged.
    public static Func<string, Task<Result<Account, Error>>> Accounts(
        Func<string, Task<Result<Account, Error>>> load, ILogger logger) =>
        MemoizeResult.FuncAsync<string, Account, Error>(
            load,
            options => options
                .WithName("accounts")
                .WithMaxSize(1_000)
                .WithExpiration(TimeSpan.FromMinutes(10))
                .WithLogging(logger));
```

```csharp
public static class Telemetry
{
    // One meter and one activity source, both named "DarkPeak.Functional", for everything the library emits.
    public static string[] Names { get; } = [FunctionalTelemetry.MeterName, FunctionalTelemetry.ActivitySourceName];

    // For a host that already uses OpenTelemetry. Works before or after WithMetrics and WithTracing.
    public static IOpenTelemetryBuilder Subscribe(IOpenTelemetryBuilder builder) =>
        builder.WithDarkPeakFunctional();

    // Or one signal at a time.
    public static MeterProviderBuilder Metrics(MeterProviderBuilder builder) =>
        builder.AddDarkPeakFunctional();

    public static TracerProviderBuilder Tracing(TracerProviderBuilder builder) =>
        builder.AddDarkPeakFunctional();

    // Mark the current span as failed when your own code returns a failure. The message is not recorded.
    public static Task<Result<Account, Error>> Traced(Task<Result<Account, Error>> lookup) =>
        lookup.RecordFailure();
}
```

In the host, with `OpenTelemetry.Extensions.Hosting` and an exporter referenced (this snippet is not compiled):

```text
builder.Services.AddOpenTelemetry()
    .WithDarkPeakFunctional()
    .UseOtlpExporter();
```

## What the library emits

| Signal | Name | Tags |
|---|---|---|
| Spans | `retry`, `rate_limit`, `circuit_breaker`, `bulkhead`, `timeout`, `pipeline`, `pipeline.step`, `mediator.request` | Policy and pipeline attributes under `darkpeak.functional.*`; a failed result sets the status to `Error` and `error.type` |
| Counter | `darkpeak.functional.retry.attempts` | `error.type` |
| Counter | `darkpeak.functional.circuit_breaker.state_transitions` | `darkpeak.functional.circuit_breaker.state.from`, `...state.to` |
| Counters | `darkpeak.functional.bulkhead.rejections`, `darkpeak.functional.timeout.expirations` | none |
| Counter and histogram | `darkpeak.functional.rate_limit.acquisitions`, `darkpeak.functional.rate_limit.queue.duration` (seconds, pending waits only) | `darkpeak.functional.rate_limit.strategy` and `darkpeak.functional.rate_limit.outcome`; count `rejected` and `queue_timeout` as refusals, not `cancelled` or `disposed` |
| Histogram (`s`) | `darkpeak.functional.pipeline.step.duration` | step name, pipeline name (named pipelines), `error.type` (failures) |
| Counters | `darkpeak.functional.cache.requests`, `darkpeak.functional.cache.evictions` | `...cache.result`, `...cache.layer`, `...cache.eviction.reason`, `...cache.name` (named caches) |
| Histogram (`s`) | `darkpeak.functional.mediator.request.duration` | `darkpeak.functional.mediator.message.type`, `error.type` (failed results, exceptions and cancellations) |

For [Mediator](mediator.md#telemetry), caller cancellation tags both the span and the duration histogram with `error.type` = `OperationCanceledException` but leaves the span status unset. Do not count every tagged duration as a failure.

## Do not hand-roll

- `if (result is Failure<...> failure) logger.LogWarning(...)` after every call, or `TapError(error => logger.Log...)`: use `LogOnFailure`. The same for `Option` and `Validation`.
- `OnRetry`, `OnStateChange` or `OnRejected` callbacks that only log: use `WithLogging(logger)`.
- A `Stopwatch` or `ActivitySource` around pipeline steps, or hit and miss counters around a memoized function: the library emits them; name the pipeline, its steps and the cache.
- A `Meter` or `ActivitySource` of your own for retries, breaker state or cache hit ratio.
- `AddMeter("DarkPeak.Functional")` and `AddSource("DarkPeak.Functional")` string literals: use `WithDarkPeakFunctional()` or the `FunctionalTelemetry` constants.

## Gotchas

- The `LogOn*` methods log only when the case matches and the level is enabled, then return the original value. Do not add the error as an argument: it is appended to your template as structured properties (`ErrorType`, `ErrorMessage`, `ErrorCode`; `ErrorCount` and `Errors` for a validation). Keep personal data out of your own arguments.
- `WithLogging` adds a callback next to the ones you set (hooks are additive and run in registration order), so call order between `WithLogging` and `OnRetry` does not lose either. A callback that throws stops the later ones.
- Pipeline `WithLogging` and `Observe` apply to the whole pipeline wherever they appear in the builder chain, and an observer only sees steps that run: after a failure the later steps are not reported. Exceptions thrown by a step propagate unchanged and are not logged by the pipeline.
- Cache logging and events need the `configure` callback: the overloads without `configure` have no options, so they emit neither logs nor events. Those overloads still emit the `cache.requests` metric, without a `cache.name` tag, so name the cache to tell caches apart. The zero-argument `Memoize.Func` is a lazy singleton, not a lookup cache, and emits nothing.
- Pipeline names, step names and cache names become metric tags: use fixed values, never per-request data.
- Policies and pipelines do not record exceptions on spans; the Mediator behavior does. `RecordFailure` records a failed `Result` only, never the message.
- `WithDarkPeakFunctional()` subscribes; it does not install the SDK or an exporter. The application references `OpenTelemetry.Extensions.Hosting` and an exporter itself.

API index: `ResultLoggingExtensions`, `OptionLoggingExtensions`, `ValidationLoggingExtensions`, `PolicyLoggingExtensions`, `PipelineLoggingExtensions`, `MemoizeLoggingExtensions`, `LogOnFailure`, `LogOnNone`, `LogOnInvalid`, `WithLogging`, `OpenTelemetryBuilderExtensions`, `WithDarkPeakFunctional`, `AddDarkPeakFunctional`, `FunctionalTelemetry`, `MeterName`, `ActivitySourceName`, `ActivityExtensions`, `RecordError`, `RecordFailure`
