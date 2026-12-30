# Rate limiting

Use `RateLimit` to bound how many operations **start over time**. Use [Bulkhead](bulkhead.md) to bound how many **run at once**. A rate limit spends one permit before calling your operation. A failure, exception or cancellation after admission does not refund it.

Build a policy once per quota, not per request. For example, this complete program admits the first call and rejects the second without invoking its delegate:

```csharp
using DarkPeak.Functional;

using var quota = RateLimit.WithFixedWindow(1, TimeSpan.FromMinutes(1)).Build();
var first = quota.Execute(() => Result.Success<int, Error>(42));
var second = await quota.ExecuteAsync(ct => Task.FromResult(Result.Success<int, Error>(43)));

Console.WriteLine(first.GetValueOrThrow());                    // 42
Console.WriteLine(second.Match(n => n.ToString(), e => e.Code)); // RATE_LIMITED
```

Both methods take operations returning `Result<T, Error>` (in a `Task` for `ExecuteAsync`). Widen a more specific error with `MapError<Error>(error => error)`. The policy passes the admitted operation's result through unchanged and propagates exceptions.

## Choose a strategy

| Factory | Budget |
|---|---|
| `RateLimit.WithFixedWindow(100, TimeSpan.FromMinutes(1))` | 100 permits reset together each minute. Bursts on both sides of a boundary can occur close together. |
| `RateLimit.WithSlidingWindow(100, TimeSpan.FromMinutes(1), segments: 6)` | A rolling minute approximated by six ten-second segments. Spent permits return when their segment expires. |
| `RateLimit.WithTokenBucket(10, 2, TimeSpan.FromSeconds(1))` | Start with 10 tokens. Add two per second up to 10, allowing short bursts. |

Counts must be positive. Timer intervals (including a sliding segment and a queue deadline) must be between 1 and 4,294,967,294 milliseconds. Core uses `System.Threading.RateLimiting` 7.0.0 or later. Timers do not guarantee exact wake-up times.

Each `Build()` on the immutable settings starts a separate, thread-safe quota. Share it across callers of the same API client. Use another instance for a different client. These are **in-process** limits: two replicas do not share a budget.

## Queue, reject or cancel

```csharp
using var limited = RateLimit.WithTokenBucket(10, 2, TimeSpan.FromSeconds(1))
    .WithQueueing(maxQueueSize: 20, queueTimeout: TimeSpan.FromMilliseconds(750))
    .OnRejected(error => Console.WriteLine(error.Code))
    .Build();
```

`Execute` never waits for a permit. `ExecuteAsync` rejects immediately by default. With queueing, up to 20 async callers in this example can wait in arrival order for at most 750 ms each. The deadline covers acquisition only, never the operation.

| Outcome before admission | What the caller sees |
|---|---|
| No permit and nowhere to wait | `Failure` with `RateLimitError`, code `RATE_LIMITED`. `RetryAfter` is an optional `TimeSpan` estimate from the limiter, not a reservation. |
| Queue deadline expires | `RateLimitError`, code `RATE_LIMIT_QUEUE_TIMEOUT`, no hint. |
| Caller cancels | `OperationCanceledException` with the caller's token. Caller cancellation takes precedence over the queue deadline. |
| Owner disposes the policy | Waiters and subsequent callers get `ObjectDisposedException`. Admitted operations continue with the original token. |

Only the first two outcomes invoke `OnRejected`. Register parameterless or error-aware callbacks before `Build()`. They run in order; if one throws, later callbacks do not run. [Logging](logging.md) adds a callback with `WithLogging(logger)`. [Telemetry](telemetry.md) distinguishes all outcomes, including acquisition followed by an operation failure.

## Charge an attempt or a request

For **outbound calls**, pass the built policy to [ResiliencePolicy](resilience-policy.md). Each attempt spends a permit, even if the breaker is open or the bulkhead is full. The breaker does not see local rate denials. Both the overall and per-attempt timeouts include queue time. Avoid stacking two queues.

```csharp
var outbound = ResiliencePolicy.Create<Error>()
    .WithTimeout(TimeSpan.FromSeconds(5))
    .WithRetry(r => r.WithMaxAttempts(3)
        .WithTimeout(TimeSpan.FromSeconds(1))
        .WithRetryWhen(e => e is ExternalServiceError))
    .WithRateLimit(limited)
    .WithCircuitBreaker(b => b.WithFailureThreshold(5))
    .Build();
```

`WithRateLimit` is available only on `ResiliencePolicyBuilder<Error>`. The composite borrows the policy. Its creator must dispose it at shutdown. Retry normally retries every failure; explicitly select transient failures on safe-to-retry calls. Backoff does not read `RetryAfter`.

For **inbound requests**, wrap the entire handler once, outside any retries. Build the inbound quota at startup and share it across requests. Pass the request's cancellation token so its deadline covers the wait:

```csharp
using var inbound = RateLimit.WithSlidingWindow(100, TimeSpan.FromMinutes(1), segments: 6).Build();

// In the handler, with a token-aware send operation:
var response = await inbound.ExecuteAsync(ct => outbound.ExecuteAsync<string>(send, ct), requestToken);
```

The [ASP.NET](aspnet.md) result extensions turn local rate errors into 429 responses and send `Retry-After` when available. A remote 429 received through [HTTP](http.md) stays an `HttpError`.
