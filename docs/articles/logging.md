# Logging

The `DarkPeak.Functional.Logging` package integrates DarkPeak.Functional with `Microsoft.Extensions.Logging`. It lets you log failed results declaratively instead of repeating `if (result is Failure) logger.LogWarning(...)` at every call site, and it logs what resilience policies do: retry attempts, circuit breaker state transitions and bulkhead rejections.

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

The retry event is logged for each failed attempt that will be retried. The failure returned after the final attempt is not logged by the policy, so add `LogOnFailure` to the result if you want it.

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

Logging for pipeline steps and for `Memoize` caches is not part of this package yet. Pipeline steps are anonymous delegates, so a useful log entry needs step names first.

## API Reference

| Type | Methods |
|------|---------|
| `ResultLoggingExtensions` | `LogOnFailure` on `Result<T, TError>` and `Task<Result<T, TError>>`, with and without a `LogLevel` |
| `OptionLoggingExtensions` | `LogOnNone` on `Option<T>` and `Task<Option<T>>`, with and without a `LogLevel` |
| `ValidationLoggingExtensions` | `LogOnInvalid` on `Validation<T, TError>` and `Task<Validation<T, TError>>`, with and without a `LogLevel` |
| `PolicyLoggingExtensions` | `WithLogging` on `RetryPolicy`, `CircuitBreakerPolicy`, `BulkheadPolicy`, `RetryPolicyBuilder`, `CircuitBreakerPolicyBuilder` and `BulkheadPolicyBuilder` |
