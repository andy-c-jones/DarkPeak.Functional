using Microsoft.Extensions.Options;

namespace DarkPeak.Functional.DependencyInjection;

internal sealed class DarkPeakFunctionalOptionsValidator : IValidateOptions<DarkPeakFunctionalOptions>
{
    public ValidateOptionsResult Validate(string? name, DarkPeakFunctionalOptions options)
    {
        var errors = (options.RetryPolicies ?? [])
            .SelectMany(pair => ValidateName(pair.Key, "retry")
                .Concat(pair.Value is null ? new[] { "Retry settings cannot be null." } : ValidateRetry(pair.Value)))
            .Concat((options.CircuitBreakers ?? []).SelectMany(pair => ValidateName(pair.Key, "circuit breaker")
                .Concat(pair.Value is null ? new[] { "Circuit breaker settings cannot be null." } : ValidateCircuitBreaker(pair.Value))))
            .Concat((options.TimeoutPolicies ?? []).SelectMany(pair => ValidateName(pair.Key, "timeout")
                .Concat(pair.Value is null ? new[] { "Timeout settings cannot be null." } : ValidateTimeout(pair.Value))))
            .Concat((options.BulkheadPolicies ?? []).SelectMany(pair => ValidateName(pair.Key, "bulkhead")
                .Concat(pair.Value is null ? new[] { "Bulkhead settings cannot be null." } : ValidateBulkhead(pair.Value))))
            .Concat((options.RateLimitPolicies ?? []).SelectMany(pair => ValidateName(pair.Key, "rate limit")
                .Concat(pair.Value is null ? new[] { "Rate limit settings cannot be null." } : ValidateRateLimit(pair.Value))))
            .Concat((options.ResiliencePolicies ?? []).SelectMany(pair => ValidateName(pair.Key, "resilience")
                .Concat(pair.Value is null
                    ? new[] { "Resilience settings cannot be null." }
                    : ValidateResilience(options, pair.Value))))
            .ToArray();
        return errors.Length == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static IEnumerable<string> ValidateRetry(RetryPolicyOptions options) =>
        (options.MaxAttempts < 1 ? new[] { "MaxAttempts must be at least 1." } : Array.Empty<string>())
        .Concat(options.Backoff is null ? ["Backoff settings cannot be null."] : ValidateBackoff(options.Backoff))
        .Concat(options.PerAttemptTimeout is { } timeout && timeout <= TimeSpan.Zero
            ? new[] { "PerAttemptTimeout must be greater than zero." }
            : Array.Empty<string>());

    private static IEnumerable<string> ValidateBackoff(BackoffPolicyOptions options) =>
        (!Enum.IsDefined(options.Strategy) ? new[] { "Backoff Strategy is not supported." } : Array.Empty<string>())
        .Concat(options.InitialDelay < TimeSpan.Zero ? new[] { "InitialDelay cannot be negative." } : Array.Empty<string>())
        .Concat(options.Increment < TimeSpan.Zero ? new[] { "Increment cannot be negative." } : Array.Empty<string>())
        .Concat(options.Multiplier <= 0 || double.IsNaN(options.Multiplier) || double.IsInfinity(options.Multiplier)
            ? new[] { "Multiplier must be a finite positive number." }
            : Array.Empty<string>())
        .Concat(options.MaxDelay is { } max && max < TimeSpan.Zero
            ? new[] { "MaxDelay cannot be negative." }
            : Array.Empty<string>());

    private static IEnumerable<string> ValidateCircuitBreaker(CircuitBreakerPolicyOptions options) =>
        (options.FailureThreshold < 1 ? new[] { "FailureThreshold must be at least 1." } : Array.Empty<string>())
        .Concat(options.ResetTimeout <= TimeSpan.Zero
            ? new[] { "ResetTimeout must be greater than zero." }
            : Array.Empty<string>());

    private static IEnumerable<string> ValidateTimeout(TimeoutPolicyOptions options) =>
        options.Timeout <= TimeSpan.Zero ? ["Timeout must be greater than zero."] : [];

    private static IEnumerable<string> ValidateBulkhead(BulkheadPolicyOptions options) =>
        (options.MaxConcurrency < 1 ? new[] { "MaxConcurrency must be at least 1." } : Array.Empty<string>())
        .Concat(options.MaxQueueSize < 0
            ? new[] { "MaxQueueSize cannot be negative." }
            : Array.Empty<string>());

    private static IEnumerable<string> ValidateRateLimit(RateLimitPolicyOptions options) =>
        (!Enum.IsDefined(options.Strategy) ? new[] { "Rate-limit Strategy is not supported." } : Array.Empty<string>())
        .Concat(options.PermitLimit < 1 ? new[] { "PermitLimit must be at least 1." } : Array.Empty<string>())
        .Concat(options.Window < TimeSpan.FromMilliseconds(1)
            ? new[] { "Window must be at least one millisecond." }
            : Array.Empty<string>())
        .Concat(options.Strategy == RateLimitStrategy.SlidingWindow && options.SegmentsPerWindow < 1
            ? new[] { "SegmentsPerWindow must be at least 1." }
            : Array.Empty<string>())
        .Concat(options.Strategy == RateLimitStrategy.TokenBucket && options.TokensPerPeriod < 1
            ? new[] { "TokensPerPeriod must be at least 1." }
            : Array.Empty<string>())
        .Concat(options.QueueLimit < 0
            ? new[] { "QueueLimit cannot be negative." }
            : Array.Empty<string>())
        .Concat(options.QueueLimit > 0 && options.QueueTimeout <= TimeSpan.Zero
            ? new[] { "QueueTimeout must be greater than zero when queueing is enabled." }
            : Array.Empty<string>());

    private static IEnumerable<string> ValidateResilience(DarkPeakFunctionalOptions options, ResiliencePolicyOptions policy) =>
        ReferenceError(policy.TimeoutPolicy, options.TimeoutPolicies, "timeout")
            .Concat(ReferenceError(policy.RetryPolicy, options.RetryPolicies, "retry"))
            .Concat(ReferenceError(policy.RateLimitPolicy, options.RateLimitPolicies, "rate limit"))
            .Concat(ReferenceError(policy.CircuitBreaker, options.CircuitBreakers, "circuit breaker"))
            .Concat(ReferenceError(policy.BulkheadPolicy, options.BulkheadPolicies, "bulkhead"));

    private static IEnumerable<string> ReferenceError<T>(
        string? reference,
        IReadOnlyDictionary<string, T> registered,
        string kind) =>
        reference is not null && !registered.ContainsKey(reference)
            ? new[] { $"The referenced {kind} policy '{reference}' is not registered." }
            : Array.Empty<string>();

    private static IEnumerable<string> ValidateName(string name, string kind) =>
        string.IsNullOrWhiteSpace(name)
            ? new[] { $"A {kind} policy name cannot be empty." }
            : Array.Empty<string>();
}
