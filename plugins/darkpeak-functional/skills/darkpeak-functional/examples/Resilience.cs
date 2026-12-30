using DarkPeak.Functional;
using DarkPeak.Functional.Extensions;

namespace Examples.Resilience;

public sealed record Quote(string Sku, decimal UnitPrice);

public delegate Task<Result<Quote, Error>> FetchQuote(string sku, CancellationToken cancellationToken);

// Policies hold shared state: build each one once per dependency and inject it, never per request.
public static class QuotePolicies
{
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
}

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

public static class SinglePolicies
{
    public static Task<Result<Quote, Error>> ThroughRetry(
        RetryPolicy retry, FetchQuote fetch, string sku, CancellationToken cancellationToken) =>
        retry.ExecuteAsync(ct => fetch(sku, ct), cancellationToken);

    public static Task<Result<Quote, Error>> ThroughBreaker(
        CircuitBreakerPolicy breaker, FetchQuote fetch, string sku, CancellationToken cancellationToken) =>
        breaker.ExecuteAsync(ct => fetch(sku, ct), cancellationToken);

    public static Task<Result<Quote, Error>> ThroughLimiter(
        BulkheadPolicy limiter, FetchQuote fetch, string sku, CancellationToken cancellationToken) =>
        limiter.ExecuteAsync(ct => fetch(sku, ct), cancellationToken);

    // A plain-value operation is wrapped in Success; an operation returning a narrower Result does not compile.
    public static Task<Result<string, Error>> ReadWithDeadline(
        TimeoutPolicy deadline, Func<CancellationToken, Task<string>> read, CancellationToken cancellationToken) =>
        deadline.ExecuteAsync(read, cancellationToken);

    // Policies that add their own errors run Result<T, Error> operations: widen a narrower error first.
    public static Task<Result<Quote, Error>> Widened(
        TimeoutPolicy deadline, Func<CancellationToken, Task<Result<Quote, NotFoundError>>> find, CancellationToken cancellationToken) =>
        deadline.ExecuteAsync(ct => find(ct).MapError(error => (Error)error), cancellationToken);
}

public sealed class PricingGateway(FetchQuote fetch, ResiliencePolicy<Error> policy, Action<Error> log)
{
    public Task<Result<Quote, Error>> QuoteAsync(string sku, CancellationToken cancellationToken) =>
        policy.ExecuteAsync(ct => fetch(sku, ct), cancellationToken);

    public Task<string> LabelAsync(string sku, CancellationToken cancellationToken) =>
        QuoteAsync(sku, cancellationToken)
            .TapError(log)
            .Map(quote => $"{quote.Sku}: {quote.UnitPrice:F2}")
            .Match(label => label, Messages.For);
}

public static class Messages
{
    public static string For(Error error) => error switch
    {
        CircuitBreakerOpenError { RetryAfter: { } wait } => $"Pricing paused, retry in {wait.TotalSeconds:F0}s",
        CircuitBreakerOpenError => "Pricing paused",
        TimeoutError => "Pricing timed out",
        RateLimitError => "Pricing quota reached",
        BulkheadRejectedError => "Pricing is busy",
        Error other => other.Message,
    };

    public static string Health(CircuitBreakerPolicy breaker) =>
        breaker.GetSnapshot() is { State: CircuitBreakerState.Open, ConsecutiveFailures: var failures }
            ? $"open after {failures} consecutive failures"
            : "accepting requests";
}
