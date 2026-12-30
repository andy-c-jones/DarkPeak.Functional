# Resilience: Retry, RateLimit, CircuitBreaker, Bulkhead, TimeoutPolicy, ResiliencePolicy

Use when a call to a flaky dependency (HTTP, database, queue) needs retries, a circuit breaker, a concurrency limit, a deadline, or all of them composed. Every policy returns `Result<T, TError>` for expected failures; never write retry loops, semaphores or `Task.WhenAny` timeouts by hand.

Included in the core package: `DarkPeak.Functional` (namespace `DarkPeak.Functional`; the Task chaining used on results lives in `DarkPeak.Functional.Extensions`).

| Need | API | Notes |
|---|---|---|
| Retry | `Retry.WithMaxAttempts(n)` then `.WithBackoff(Backoff.X)`, `.WithRetryWhen(Func<Error, bool>)`, `.OnRetry(Action<int, Error>)` or `.OnRetry(Action<int, Error, TimeSpan>)`, `.ExecuteAsync(...)` | `n` is the TOTAL attempts (1 initial + n-1 retries). Without `WithRetryWhen` every error is retried, including `CircuitBreakerOpenError`, `BulkheadRejectedError` and `TimeoutError`. Returns the last `Failure`. `OnRetry` receives the 1-based attempt and its error (the second form also the delay before the next attempt), and only fires before another attempt. |
| Backoff | `Backoff.None`, `Constant(delay)`, `Linear(initial, increment)`, `Exponential(initial, multiplier = 2.0)`, `Exponential(initial, multiplier, maxDelay)` | They are `Func<int, TimeSpan>` values for `WithBackoff`. Default is no delay. Prefer the capped exponential overload. |
| Circuit breaker | `CircuitBreaker.WithFailureThreshold(n)` then `.WithResetTimeout`, `.WithBreakWhen`, `.OnStateChange`, `.ExecuteAsync(...)`, `.GetSnapshot()` | Defaults: threshold 5, reset timeout 30s. Counts CONSECUTIVE failures; a success resets the count. Failures rejected by `WithBreakWhen` neither count nor reset. While open it returns `CircuitBreakerOpenError` (`RetryAfter` is a `TimeSpan?`) without calling the operation. After the reset timeout the next call moves to `HalfOpen` and runs alone as the probe; concurrent calls get `CircuitBreakerOpenError` with `RetryAfter` null until it completes. A success closes, a failure reopens; a probe that throws or fails with an ignored error leaves it half-open for the next call. A call admitted before the state changed (a slow call from the closed period) returns its result but cannot close, reopen or count against the circuit. |
| Inspect breaker | `GetSnapshot()` returns `CircuitBreakerSnapshot(State, ConsecutiveFailures, LastFailureTime, ResetTimeout)` | `State` is `CircuitBreakerState.Closed`, `Open` or `HalfOpen`. Reading it does not change state. |
| Bulkhead | `Bulkhead.WithMaxConcurrency(n)` then `.WithMaxQueueSize(m)`, `.OnRejected(Action)` or `.OnRejected(Action<BulkheadRejectedError>)`, `.ExecuteAsync(...)` | Defaults: concurrency 10, queue 0. When concurrency and queue are full it returns `BulkheadRejectedError` (`MaxConcurrency`, `MaxQueueSize`). There is no sync `Execute`. |
| Deadline | `TimeoutPolicy.Create()` then `.WithTimeout(TimeSpan)`, `.WithTimeoutError(Func<TimeSpan, Error>)`, `.ExecuteAsync(...)` | Default 30s. Returns `TimeoutError` (`Timeout`, `Elapsed`). The operation only stops early if it honours the `CancellationToken` it receives. |
| Local rate limit | `RateLimit.WithFixedWindow(permits, window)`, `WithSlidingWindow(permits, window, segments)` or `WithTokenBucket(bucketSize, tokensPerPeriod, replenishmentPeriod)` then `.Build()` | Immutable `RateLimitPolicyBuilder`; optional `WithQueueing(maxQueueSize, queueTimeout)`, `OnRejected(Action)` or `OnRejected(Action<RateLimitError>)` and `WithLogging` before building. Sync `Execute` never waits. Async `ExecuteAsync` defaults to immediate rejection. Both require `Result<T, Error>` operations. |
| Compose | `ResiliencePolicy.Create<Error>()` then `.WithTimeout`, `.WithRetry`, `.WithRateLimit(quota)`, `.WithCircuitBreaker`, `.WithBulkhead`, `.Build()` | Fixed order: overall Timeout, Retry (optional per-attempt timeout), RateLimit, CircuitBreaker, Bulkhead, operation. `WithRateLimit` borrows a built policy; other policies use builders. The `With*` methods exist only on `ResiliencePolicyBuilder<Error>`. Async only. |
| Run an operation | `policy.ExecuteAsync(ct => op(ct), cancellationToken)` | Type arguments are inferred. Timeout, CircuitBreaker, Bulkhead, RateLimit and composite policies run `Result<T, Error>` operations only, because they add their own errors: widen a narrower error with `MapError(error => (Error)error)`. A narrower `Result` does not compile. A plain-value delegate (`deadline.ExecuteAsync(read, ct)`) is wrapped in `Success`. `RetryPolicy` keeps the operation's error type. |
| Observe a policy | `OnRetry`, `OnStateChange`, `OnRejected` on the policies and their builders (builder only for rate limits); logging and telemetry in [observability](observability.md) | The hooks are additive: each call adds a callback, and all run in registration order. `TimeoutPolicy` has no hook. Every policy also emits a span and a counter with no setup |

```csharp
    public static RetryPolicy TransientRetry(Action<int, Error> onRetry) =>
        Retry.WithMaxAttempts(4)
            .WithBackoff(Backoff.Exponential(TimeSpan.FromMilliseconds(200), 2.0, TimeSpan.FromSeconds(5)))
            .WithRetryWhen(error => error is ExternalServiceError or TimeoutError)
            .OnRetry(onRetry);

    public static CircuitBreakerPolicy Breaker(Action<CircuitBreakerState, CircuitBreakerState> onStateChange) =>
        CircuitBreaker.WithFailureThreshold(5)
            .WithResetTimeout(TimeSpan.FromSeconds(30))
            .WithBreakWhen(error => error is ExternalServiceError)
            .OnStateChange(onStateChange);

    public static BulkheadPolicy Limiter(Action onRejected) =>
        Bulkhead.WithMaxConcurrency(8)
            .WithMaxQueueSize(16)
            .OnRejected(onRejected);

    public static TimeoutPolicy Deadline(TimeSpan limit) =>
        TimeoutPolicy.Create()
            .WithTimeout(limit)
            .WithTimeoutError(elapsed => new TimeoutError
            {
                Message = $"Pricing call exceeded {limit.TotalSeconds:F0}s",
                Timeout = limit,
                Elapsed = elapsed,
            });
```

```csharp
    // This composite applies Timeout, Retry (with a per-attempt timeout), CircuitBreaker, then Bulkhead.
    public static ResiliencePolicy<Error> Composite(
        Action<int, Error> onRetry,
        Action<CircuitBreakerState, CircuitBreakerState> onStateChange,
        Action onRejected) =>
        ResiliencePolicy.Create<Error>()
            .WithTimeout(TimeSpan.FromSeconds(15))
            .WithRetry(retry => retry
                .WithMaxAttempts(3)
                .WithBackoff(Backoff.Exponential(TimeSpan.FromMilliseconds(200)))
                .WithRetryWhen(error => error is ExternalServiceError or TimeoutError)
                .WithTimeout(TimeSpan.FromSeconds(3))
                .OnRetry(onRetry))
            .WithCircuitBreaker(breaker => breaker
                .WithFailureThreshold(5)
                .WithResetTimeout(TimeSpan.FromSeconds(30))
                .WithBreakWhen(error => error is ExternalServiceError)
                .OnStateChange(onStateChange))
            .WithBulkhead(bulkhead => bulkhead
                .WithMaxConcurrency(8)
                .WithMaxQueueSize(16)
                .OnRejected(onRejected))
            .Build();
```

Use one `RateLimitPolicy` per known client and dispose it when the owner shuts down. For outbound calls, `WithRateLimit` charges every attempt, including one stopped by an open breaker. Use `WithRetryWhen` to avoid retrying `RateLimitError`. For inbound requests, wrap the whole handler once instead.

```csharp
public static class QuoteQuotas
{
    public static RateLimitPolicy Create(Action<RateLimitError> onRejected) =>
        RateLimit.WithTokenBucket(10, 2, TimeSpan.FromSeconds(1))
            .WithQueueing(20, TimeSpan.FromMilliseconds(750))
            .OnRejected(onRejected)
            .Build();

    public static ResiliencePolicy<Error> Outbound(RateLimitPolicy quota) =>
        ResiliencePolicy.Create<Error>()
            .WithRetry(r => r.WithMaxAttempts(3)
                .WithTimeout(TimeSpan.FromSeconds(2))
                .WithRetryWhen(e => e is ExternalServiceError))
            .WithRateLimit(quota)
            .WithCircuitBreaker(b => b.WithFailureThreshold(5))
            .Build();

    public static Task<Result<Quote, Error>> Inbound(
        RateLimitPolicy quota, FetchQuote fetch, string sku, CancellationToken token) =>
        quota.ExecuteAsync(ct => fetch(sku, ct), token);
}
```

```csharp
public static class ObservedPolicies
{
    // Hooks are additive: each OnRetry adds a callback and all of them run, in registration order.
    // The three-argument form also receives the delay before the next attempt.
    public static RetryPolicy Counted(Action<int, Error> count, Action<int, Error, TimeSpan> audit) =>
        Retry.WithMaxAttempts(3).OnRetry(count).OnRetry(audit);

    // OnRejected can also receive the BulkheadRejectedError that is returned to the caller.
    public static BulkheadPolicy Limited(Action<BulkheadRejectedError> onRejected) =>
        Bulkhead.WithMaxConcurrency(2).OnRejected(onRejected);
}
```

```csharp
    // Policies that add their own errors run Result<T, Error> operations: widen a narrower error first.
    public static Task<Result<Quote, Error>> Widened(
        TimeoutPolicy deadline, Func<CancellationToken, Task<Result<Quote, NotFoundError>>> find, CancellationToken cancellationToken) =>
        deadline.ExecuteAsync(ct => find(ct).MapError(error => (Error)error), cancellationToken);
```

```csharp
    public static string For(Error error) => error switch
    {
        CircuitBreakerOpenError { RetryAfter: { } wait } => $"Pricing paused, retry in {wait.TotalSeconds:F0}s",
        CircuitBreakerOpenError => "Pricing paused",
        TimeoutError => "Pricing timed out",
        RateLimitError => "Pricing quota reached",
        BulkheadRejectedError => "Pricing is busy",
        Error other => other.Message,
    };
```

## Do not hand-roll

- Retry loops, `Thread.Sleep` or `Task.Delay` backoff, try/catch around an `HttpClient` call: use `RetryPolicy`.
- `SemaphoreSlim` limiters or queue counters: use `BulkheadPolicy`.
- Requests per time interval: use `RateLimit`, not a concurrency cap or reset timer.
- `Task.WhenAny` plus `Task.Delay`, or `CancelAfter` to build deadlines: use `TimeoutPolicy`.
- Failure counters and open/closed flags: use `CircuitBreakerPolicy` and read `GetSnapshot()`.
- Nesting policies by hand in the wrong order: use `ResiliencePolicy`.

## Gotchas

- Policy state is shared and thread-safe. Build each policy once per dependency (singleton or DI), never per request; derived policies (`cb.WithResetTimeout(...)`) share state with their source.
- Policies never turn exceptions into `Failure`; they propagate and do not count as breaker failures. A bulkhead slot is still released.
- `RateLimit` spends a permit even on failures and exceptions. Denials have code `RATE_LIMITED` with an optional `TimeSpan? RetryAfter` estimate. FIFO queue expiry is `RATE_LIMIT_QUEUE_TIMEOUT` without a hint. Caller cancellation throws `OperationCanceledException`; shutdown wakes waiters with `ObjectDisposedException`. Neither is a rejection.
- External cancellation of `Timeout`, `Retry` or `Bulkhead` (`CancellationToken` overloads) throws `OperationCanceledException`. A bulkhead call cancelled before or while queued is not a rejection: no `BulkheadRejectedError`, `OnRejected`, rejection log or `bulkhead.rejections` measurement. `ExecuteAsync` without a token cannot be cancelled; sync `Retry.Execute` blocks the thread.
- In a composite the per-attempt timeout sits outside the breaker, so timeouts never count as breaker failures. Always set `WithRetryWhen` or retries are wasted on `CircuitBreakerOpenError`.
- `OnStateChange` runs under the breaker's lock, so keep it fast. A half-open probe that never completes keeps the circuit half-open and rejecting, so give the operation a deadline (`WithRetry(r => r.WithTimeout(...))` in a composite) and honour its token.
- `ResiliencePolicyBuilder<TError>` and its nested builders are mutable classes; configure and `Build()` once.

API index: `RateLimit`, `RateLimitPolicy`, `RateLimitPolicyBuilder`, `RateLimitError`, `WithFixedWindow`, `WithSlidingWindow`, `WithTokenBucket`, `WithQueueing`, `WithRateLimit`, `Dispose`, `RetryPolicy`, `Retry`, `Backoff`, `CircuitBreakerPolicy`, `CircuitBreaker`, `CircuitBreakerState`, `CircuitBreakerOpenError`, `CircuitBreakerSnapshot`, `BulkheadPolicy`, `Bulkhead`, `BulkheadRejectedError`, `TimeoutPolicy`, `TimeoutError`, `ResiliencePolicy`, `ResiliencePolicyBuilder`, `RetryPolicyBuilder`, `CircuitBreakerPolicyBuilder`, `BulkheadPolicyBuilder`, `Create`, `Build`, `Execute`, `ExecuteAsync`, `GetSnapshot`, `WithMaxAttempts`, `WithBackoff`, `WithRetryWhen`, `OnRetry`, `None`, `Constant`, `Linear`, `Exponential`, `WithFailureThreshold`, `WithResetTimeout`, `WithBreakWhen`, `OnStateChange`, `WithMaxConcurrency`, `WithMaxQueueSize`, `OnRejected`, `WithTimeout`, `WithTimeoutError`, `WithRetry`, `WithCircuitBreaker`, `WithBulkhead`
