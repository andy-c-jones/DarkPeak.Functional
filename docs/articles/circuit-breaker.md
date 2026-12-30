# Circuit Breaker

The `CircuitBreaker` module prevents cascading failures by short-circuiting requests to a failing dependency. It integrates with `Result<T, Error>` — the circuit tracks failures and rejects requests when a threshold is reached.

## Basic Usage

```csharp
var breaker = CircuitBreaker.WithFailureThreshold(5)
    .WithResetTimeout(TimeSpan.FromSeconds(30));

var result = breaker.Execute(() => CallExternalService());
// After 5 consecutive failures, subsequent calls return CircuitBreakerOpenError immediately
```

## Builder API

Build circuit breaker policies fluently:

```csharp
var breaker = CircuitBreaker
    .WithFailureThreshold(5)
    .WithResetTimeout(TimeSpan.FromSeconds(30))
    .WithBreakWhen(error => error is ExternalServiceError)
    .OnStateChange((from, to) =>
        logger.LogWarning("Circuit breaker: {From} -> {To}", from, to));

var result = await breaker.ExecuteAsync(
    () => httpClient.GetResultAsync<Data>("/api/data"));
```

### Policy Options

| Method | Description |
|--------|-------------|
| `WithFailureThreshold(int)` | Consecutive failures before the circuit opens (at least 1) |
| `WithResetTimeout(TimeSpan)` | Duration the circuit stays open before transitioning to half-open |
| `WithBreakWhen(Func<Error, bool>)` | Predicate to filter which errors count toward the threshold |
| `OnStateChange(Action<CircuitBreakerState, CircuitBreakerState>)` | Callback for logging/observability on state transitions |

`OnStateChange` callbacks are additive: each call adds a callback and they run in the order they were added, so `WithLogging` from [`DarkPeak.Functional.Logging`](logging.md) never replaces your own callback. Callbacks run while the breaker holds its internal lock, so keep them fast. If a callback throws, the callbacks added after it are not invoked.

State transitions are also counted by the `darkpeak.functional.circuit_breaker.state_transitions` metric and calls are recorded on a `circuit_breaker` span; see [OpenTelemetry](telemetry.md).

## State Transitions

The circuit breaker has three states:

```
  ┌──────────┐  failure threshold   ┌──────┐  reset timeout   ┌──────────┐
  │  Closed  │ ────────────────────> │ Open │ ────────────────> │ HalfOpen │
  └──────────┘                      └──────┘                   └──────────┘
       ^                                ^                           │
       │                                │                           │
       │          success               │        failure            │
       └────────────────────────────────┴───────────────────────────┘
```

- **Closed** — Normal operation. Failures increment a counter. When the counter reaches the failure threshold, the circuit opens.
- **Open** — All requests are immediately rejected with `CircuitBreakerOpenError`. After the reset timeout elapses, the circuit transitions to half-open.
- **HalfOpen** — One probe request is allowed through. Concurrent requests are rejected with `CircuitBreakerOpenError` (with `RetryAfter` set to `null`) until the probe completes, so a recovering dependency receives a single trial call rather than a burst. On success the circuit closes and the failure counter resets; on failure it reopens. A probe that throws, that fails with an error `WithBreakWhen` ignores, or whose `WithBreakWhen` predicate throws, leaves the circuit half-open, and the next request becomes the probe.

A request that was admitted before the circuit changed state, such as a slow call that started while the circuit was closed and finishes while it is open or half-open, still returns its result to its caller, but its outcome is ignored: it cannot close, reopen or count against the circuit. Only requests admitted in the current state, and in half-open only the probe, change it.

## Sync and Async

Both synchronous and asynchronous execution are supported:

```csharp
// Synchronous
Result<Data, Error> result = breaker.Execute(() => LoadData());

// Asynchronous
Result<Data, Error> result = await breaker.ExecuteAsync(() => LoadDataAsync());
```

## Error Type

Operations must return `Result<T, Error>`, because the breaker adds its own `CircuitBreakerOpenError`. Widen an operation that returns a narrower error first. Passing it unchanged is a compile error, not an `InvalidCastException` when the circuit opens:

```csharp
// FindOrderAsync returns Task<Result<Order, NotFoundError>>
Result<Order, Error> order = await breaker.ExecuteAsync(() => FindOrderAsync(id).MapError(error => (Error)error));
```

## Selective Breaking

Only count specific error types toward the failure threshold:

```csharp
var breaker = CircuitBreaker.WithFailureThreshold(3)
    .WithBreakWhen(error => error is ExternalServiceError);

// ValidationError or NotFoundError will NOT trip the breaker
var result = await breaker.ExecuteAsync(() => CallServiceAsync());
```

## The Open Error

When the circuit rejects a request, `CircuitBreakerOpenError` is returned. While the circuit is open, its `RetryAfter` property indicates when the circuit will transition to half-open; while a half-open probe is in progress it is `null`:

```csharp
var result = await breaker.ExecuteAsync(() => CallServiceAsync());

result.TapError(error =>
{
    if (error is CircuitBreakerOpenError openError)
    {
        logger.LogWarning(
            "Circuit open, retry after {RetryAfter}",
            openError.RetryAfter);
    }
});
```

Returned from a minimal API endpoint with [`ToIResult`](aspnet.md#error-to-status-mapping), the error becomes `503 Service Unavailable`, with a `Retry-After` header when `RetryAfter` is set.

## Observability

Monitor state transitions for logging, metrics, or alerting:

```csharp
var breaker = CircuitBreaker
    .WithFailureThreshold(5)
    .WithResetTimeout(TimeSpan.FromSeconds(30))
    .OnStateChange((from, to) =>
    {
        logger.LogWarning("Circuit breaker: {From} -> {To}", from, to);
        metrics.RecordCircuitStateChange(from, to);
    });
```

## Thread Safety

The circuit breaker is thread-safe. The policy configuration is immutable, while the internal state (failure count, current state, timestamps) is managed by a shared state tracker protected by a `Lock`. A single `CircuitBreakerPolicy` instance can be safely shared across multiple threads and concurrent calls to `Execute`/`ExecuteAsync`.

## Composition with Retry

Combine circuit breaker with retry for resilient service calls. Place the circuit breaker **inside** the retry so that open-circuit rejections are retried after the timeout:

```csharp
var breaker = CircuitBreaker
    .WithFailureThreshold(3)
    .WithResetTimeout(TimeSpan.FromSeconds(30))
    .WithBreakWhen(error => error is ExternalServiceError);

var result = await Retry
    .WithMaxAttempts(5)
    .WithBackoff(Backoff.Exponential(TimeSpan.FromMilliseconds(500)))
    .WithRetryWhen(error => error is ExternalServiceError or CircuitBreakerOpenError)
    .OnRetry((attempt, error) =>
        logger.LogWarning("Attempt {Attempt}: {Error}", attempt, error.Message))
    .ExecuteAsync(() =>
        breaker.ExecuteAsync(
            () => httpClient.GetResultAsync<Data>("/api/data")));
```

## Composition with Http and MemoizeResult

Build a full resilience stack with caching, circuit breaking, and retry:

```csharp
// Cache successful responses for 5 minutes
var cachedFetch = MemoizeResult.FuncAsync<string, Data, Error>(
    endpoint => Retry
        .WithMaxAttempts(3)
        .WithBackoff(Backoff.Exponential(TimeSpan.FromMilliseconds(200)))
        .ExecuteAsync(() =>
            breaker.ExecuteAsync(
                () => httpClient.GetResultAsync<Data>(endpoint))),
    opts => opts.WithExpiration(TimeSpan.FromMinutes(5)));

var result = await cachedFetch("/api/data");
// First call: cache miss → retry with circuit breaker → HTTP call
// Subsequent calls within 5 min: cache hit (if first call succeeded)
// If dependency is down: circuit opens after 3 failures, retries back off
```
