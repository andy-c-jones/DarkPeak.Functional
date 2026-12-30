# Logging

The `DarkPeak.Functional.Logging` package integrates DarkPeak.Functional with `Microsoft.Extensions.Logging`. It lets you log failed results declaratively instead of repeating `if (result is Failure) logger.LogWarning(...)` at every call site, and it logs what resilience policies, pipelines and memoized caches do: retry attempts, circuit breaker state transitions, rate limit and bulkhead rejections, pipeline steps and cache hits, misses and evictions.

The package depends only on the `ILogger` abstractions that ship in the .NET 11 shared framework. It does not bring a concrete logger, so it works with whichever provider your application configures (console, Serilog, OpenTelemetry, Application Insights, and so on).

## Installation

```bash
dotnet add package DarkPeak.Functional.Logging
```

```csharp
using DarkPeak.Functional;
using DarkPeak.Functional.Logging;
```

## Logging Result Failures

`LogOnFailure` logs only when the result is a failure and the log level is enabled, then returns the original result unchanged, so it can sit anywhere in a chain:

```csharp
var user = await httpClient
    .GetResultAsync<User>($"/api/users/{id}")
    .LogOnFailure(logger, "Failed to fetch user {UserId}", id);
```

It works on `Result<T, TError>` and on `Task<Result<T, TError>>`. The message is a normal message template with one argument per placeholder. Pass a `LogLevel` to override the default of `Warning`:

```csharp
var result = await ProcessPayment(order)
    .LogOnFailure(logger, LogLevel.Error, "Payment failed for order {OrderId}", order.Id)
    .TapError(error => metrics.IncrementCounter("payment_failures"));
```

The error is appended to your message and exposed as structured properties, so you do not repeat it yourself. For a `NotFoundError` with the message `User 42 not found`, the entry above reads:

```
Failed to fetch user 42 (NotFoundError: User 42 not found)
```

| Property | Value |
|----------|-------|
| *your placeholders* | The arguments you passed, for example `UserId` |
| `ErrorType` | The `Error` subtype name, for example `NotFoundError` |
| `ErrorMessage` | `Error.Message` |
| `ErrorCode` | `Error.Code`, only when the error has a code (the message then ends with `, code <code>`) |

> [!NOTE]
> Supply exactly one argument per placeholder in your message. The error properties are appended after your arguments, so a missing or surplus argument shifts them.

## Logging Empty Options

`LogOnNone` logs when an `Option<T>` is `None`. An absent value is often an expected outcome, so the default level is `Information`:

```csharp
var customer = await repository
    .FindAsync(id)
    .LogOnNone(logger, "No customer found for {CustomerId}", id);

var order = (await repository.FindOrderAsync(id))
    .LogOnNone(logger, LogLevel.Warning, "No order found for {OrderId}", id);
```

## Logging Invalid Validations

`LogOnInvalid` logs when a `Validation<T, TError>` is `Invalid`, at `Warning` by default. Every accumulated error is included:

```csharp
var order = ValidateOrder(request)
    .LogOnInvalid(logger, "Order {OrderId} is invalid", request.Id);
```

```
Order 5 is invalid (2 validation errors: Name is required, Quantity must be positive)
```

The entry carries the structured properties `ErrorCount` and `Errors` (the error messages).

| Type | Helper | Default level |
|------|--------|---------------|
| `Result<T, TError>`, `Task<Result<T, TError>>` | `LogOnFailure` | `Warning` |
| `Option<T>`, `Task<Option<T>>` | `LogOnNone` | `Information` |
| `Validation<T, TError>`, `Task<Validation<T, TError>>` | `LogOnInvalid` | `Warning` |

## Logging Resilience Policies

`WithLogging(logger)` is available on `RetryPolicy`, `CircuitBreakerPolicy` and `BulkheadPolicy`, and on the matching builders used inside [`ResiliencePolicy`](resilience-policy.md):

```csharp
var retry = Retry
    .WithMaxAttempts(3)
    .WithBackoff(Backoff.Exponential(TimeSpan.FromSeconds(1)))
    .WithLogging(logger);

var breaker = CircuitBreaker
    .WithFailureThreshold(5)
    .WithResetTimeout(TimeSpan.FromMinutes(1))
    .WithLogging(logger);

var bulkhead = Bulkhead
    .WithMaxConcurrency(10)
    .WithMaxQueueSize(20)
    .WithLogging(logger);
```

For a [rate limit](rate-limiting.md), call `WithLogging(logger)` on the immutable `RateLimitPolicyBuilder` before `Build()`. It logs local denials and queue expiry, not caller cancellation, shutdown or downstream failures.

Inside a composite policy, call it on each builder:

```csharp
var policy = ResiliencePolicy.Create<Error>()
    .WithTimeout(TimeSpan.FromSeconds(30))
    .WithRetry(r => r
        .WithMaxAttempts(3)
        .WithBackoff(Backoff.Exponential(TimeSpan.FromMilliseconds(200)))
        .WithLogging(logger))
    .WithCircuitBreaker(cb => cb
        .WithFailureThreshold(5)
        .WithLogging(logger))
    .WithBulkhead(b => b
        .WithMaxConcurrency(10)
        .WithLogging(logger))
    .Build();
```

`WithLogging` adds a hook. It does not replace `OnRetry`, `OnStateChange` or `OnRejected` callbacks you registered yourself, and your callbacks do not replace it. See [Hooks are additive](#hooks-are-additive).

Each event has a stable event ID and name, so you can filter on it or alert on it:

| Event ID | Event name | Level | Message | Properties |
|----------|------------|-------|---------|------------|
| 1 | `RetryAttemptFailed` | `Warning` | `Attempt 1 failed with ExternalServiceError: service down. Retrying in 200 ms` | `Attempt`, `DelayMs`, `ErrorType`, `ErrorMessage` |
| 2 | `CircuitBreakerStateChanged` | `Warning` when the circuit opens, otherwise `Information` | `Circuit breaker state changed from Closed to Open` | `PreviousState`, `NewState` |
| 3 | `BulkheadRejected` | `Warning` | `Bulkhead rejected a request (max concurrency 1, max queue size 0)` | `MaxConcurrency`, `MaxQueueSize` |
| 10 | `RateLimitRejected` | `Warning` | `Rate limit rejected a request (RATE_LIMITED, retry after 1000 ms)` | `ErrorCode`, `RetryAfterMs` (nullable) |

The retry event is logged for each failed attempt that will be retried. The failure returned after the final attempt is not logged by the policy, so add `LogOnFailure` to the result if you want it.

## Logging Pipelines

`WithLogging(logger)` is also available on the [pipeline builder](pipeline.md#pipeline-builder). Name the pipeline and its steps so the log reads clearly:

```csharp
var checkout = Pipeline.Create<Order, Error>("checkout")
    .WithLogging(logger)
    .Then("validate", order => Validate(order))
    .Then("price", order => order with { Total = Price(order) })
    .ThenAsync("charge", order => ChargeAsync(order))
    .Build();
```

Every step that runs logs when it starts and when it completes, and a failed step logs a warning with the error:

| Event ID | Event name | Level | Message | Properties |
|----------|------------|-------|---------|------------|
| 4 | `PipelineStepStarted` | `Debug` | `Pipeline checkout step validate (#1) started` | `PipelineName`, `StepName`, `StepIndex` |
| 5 | `PipelineStepSucceeded` | `Debug` | `Pipeline checkout step validate (#1) succeeded in 0.42 ms` | `PipelineName`, `StepName`, `StepIndex`, `ElapsedMs` |
| 6 | `PipelineStepFailed` | `Warning` | `Pipeline checkout step charge (#3) failed after 120.5 ms with ExternalServiceError: gateway down` | `PipelineName`, `StepName`, `StepIndex`, `ElapsedMs`, `ErrorType`, `ErrorMessage` |

- When a step fails the later steps do not run, so they are not logged.
- An unnamed pipeline logs as `unnamed`, and unnamed steps as `step_1`, `step_2` and so on.
- `WithLogging` adds a pipeline observer, so it composes with observers you add yourself with `Observe`, and it covers every step whatever the order of the builder calls.
- Only `Result` outcomes are logged. An exception thrown by a step propagates unchanged and is not logged by the pipeline.

## Logging Caches

`WithLogging(logger)` is also available on the `MemoizeOptions` you receive in a `configure` callback. Name the cache so the log says which one it is about:

```csharp
var prices = Memoize.Func<string, decimal>(
    LoadPrice,
    opts => opts
        .WithName("prices")
        .WithMaxSize(1000)
        .WithLogging(logger));
```

| Event ID | Event name | Level | Message | Properties |
|----------|------------|-------|---------|------------|
| 7 | `CacheHit` | `Debug` | `Cache prices hit in the memory layer` | `CacheName`, `CacheLayer` (`memory` or `provider`) |
| 8 | `CacheMiss` | `Debug` | `Cache prices miss` | `CacheName` |
| 9 | `CacheEntryDropped` | `Information` | `Cache prices dropped an entry (size)` | `CacheName`, `CacheEvictionReason` (`size` or `expired`) |

- An unnamed cache logs as `unnamed`.
- Cache keys and values are never logged.
- `WithLogging` uses `OnCacheEvent`, so it composes with handlers you add yourself and runs after the cache has released its lock.
- The `Memoize` and `MemoizeResult` overloads without a `configure` callback have no options to attach logging to, so they are not logged.

## Hooks Are Additive

Before the logging package, `OnRetry`, `OnStateChange` and `OnRejected` each held a single callback, and calling one a second time replaced the first. That made it impossible for a library to add logging without overwriting your own callback.

The hooks are now additive on both the policies and the `ResiliencePolicy` builders:

```csharp
var retry = Retry
    .WithMaxAttempts(3)
    .OnRetry((attempt, error) => metrics.RecordRetry(attempt))   // runs first
    .WithLogging(logger);                                         // runs second
```

- Callbacks run in the order they were added.
- If a callback throws, the callbacks added after it are not invoked.
- Two overloads were added so a callback can see everything the logging package logs: `OnRetry(Action<int, Error, TimeSpan>)` also receives the delay before the next attempt, and `OnRejected(Action<BulkheadRejectedError>)` receives the rejection error with the configured limits.

## What Is Not Logged

The `Memoize` and `MemoizeResult` overloads without a `configure` callback, and `Memoize.Func` with no arguments, have no options to attach logging to. Everything else the package logs is listed above.

Mediator requests are logged by the Mediator package's own behavior, not by this package: `AddDarkPeakMediatorTelemetry()` in `DarkPeak.Functional.Mediator` logs to the `ILoggerFactory` in your container under the category `DarkPeak.Functional.Mediator`, with event IDs from 101 so they never collide with the IDs above. This package does not depend on Mediator, and the Mediator package does not depend on this one. See [Mediator](mediator.md#telemetry-and-logging).

Messaging logs the same way, through its own `[LoggerMessage]` methods and the `ILoggerFactory` in your container, under the category `DarkPeak.Functional.Messaging`. The event IDs are reserved by package so they never collide with each other or with the IDs above:

| Event IDs | Owner |
|---|---|
| 201 to 229 | The messaging runtime (`DarkPeak.Functional.Messaging`) |
| 301 to 399 | `DarkPeak.Functional.Messaging.RabbitMQ` |
| 401 to 499 | Reserved for `DarkPeak.Functional.Messaging.AzureServiceBus` |
| 501, 502 | `DarkPeak.Functional.Messaging.Dapper` |
| 551, 552 | `DarkPeak.Functional.Messaging.EntityFramework` |
| 601 to 699 | `DarkPeak.Functional.Messaging.Kafka` |
| 701 to 799 | Reserved for `DarkPeak.Functional.Messaging.AmazonSqs` |
| 801 to 849 | Reserved for `DarkPeak.Functional.Messaging.AspNet`, which logs nothing today |

Message bodies and headers are never logged. See [messaging](messaging.md#telemetry-and-logging).

## API Reference

| Type | Methods |
|------|---------|
| `ResultLoggingExtensions` | `LogOnFailure` on `Result<T, TError>` and `Task<Result<T, TError>>`, with and without a `LogLevel` |
| `OptionLoggingExtensions` | `LogOnNone` on `Option<T>` and `Task<Option<T>>`, with and without a `LogLevel` |
| `ValidationLoggingExtensions` | `LogOnInvalid` on `Validation<T, TError>` and `Task<Validation<T, TError>>`, with and without a `LogLevel` |
| `PolicyLoggingExtensions` | `WithLogging` on `RetryPolicy`, `CircuitBreakerPolicy`, `BulkheadPolicy`, `RetryPolicyBuilder`, `CircuitBreakerPolicyBuilder`, `BulkheadPolicyBuilder` and `RateLimitPolicyBuilder` |
| `PipelineLoggingExtensions` | `WithLogging` on `Pipeline.IPipelineBuilder<TInput, TCurrent, TError>` and `Pipeline.IAsyncPipelineBuilder<TInput, TCurrent, TError>` |
| `MemoizeLoggingExtensions` | `WithLogging` on `MemoizeOptions` |
