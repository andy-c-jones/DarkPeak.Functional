namespace DarkPeak.Functional.DependencyInjection;

/// <summary>Bindable settings for named DarkPeak.Functional policies.</summary>
public sealed class DarkPeakFunctionalOptions
{
    /// <summary>Gets named retry policy settings.</summary>
    public Dictionary<string, RetryPolicyOptions> RetryPolicies { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Gets named circuit breaker settings.</summary>
    public Dictionary<string, CircuitBreakerPolicyOptions> CircuitBreakers { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Gets named timeout policy settings.</summary>
    public Dictionary<string, TimeoutPolicyOptions> TimeoutPolicies { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Gets named bulkhead policy settings.</summary>
    public Dictionary<string, BulkheadPolicyOptions> BulkheadPolicies { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Gets named rate limit policy settings.</summary>
    public Dictionary<string, RateLimitPolicyOptions> RateLimitPolicies { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Gets named composite resilience policy settings.</summary>
    public Dictionary<string, ResiliencePolicyOptions> ResiliencePolicies { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Adds settings for one named retry policy.</summary>
    public DarkPeakFunctionalOptions AddRetryPolicy(string name, Action<RetryPolicyOptions>? configure = null) =>
        Add(RetryPolicies, name, configure);

    /// <summary>Adds settings for one named circuit breaker.</summary>
    public DarkPeakFunctionalOptions AddCircuitBreaker(string name, Action<CircuitBreakerPolicyOptions>? configure = null) =>
        Add(CircuitBreakers, name, configure);

    /// <summary>Adds settings for one named timeout policy.</summary>
    public DarkPeakFunctionalOptions AddTimeoutPolicy(string name, Action<TimeoutPolicyOptions>? configure = null) =>
        Add(TimeoutPolicies, name, configure);

    /// <summary>Adds settings for one named bulkhead policy.</summary>
    public DarkPeakFunctionalOptions AddBulkheadPolicy(string name, Action<BulkheadPolicyOptions>? configure = null) =>
        Add(BulkheadPolicies, name, configure);

    /// <summary>Adds settings for one named local rate limit.</summary>
    public DarkPeakFunctionalOptions AddRateLimitPolicy(string name, Action<RateLimitPolicyOptions>? configure = null) =>
        Add(RateLimitPolicies, name, configure);

    /// <summary>Adds settings for one named composite resilience policy.</summary>
    public DarkPeakFunctionalOptions AddResiliencePolicy(string name, Action<ResiliencePolicyOptions>? configure = null) =>
        Add(ResiliencePolicies, name, configure);

    private DarkPeakFunctionalOptions Add<T>(
        Dictionary<string, T> policies,
        string name,
        Action<T>? configure) where T : new()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(policies);
        var options = new T();
        configure?.Invoke(options);
        policies.Add(name, options);
        return this;
    }
}

/// <summary>Settings for one retry policy.</summary>
public sealed class RetryPolicyOptions
{
    /// <summary>Gets or sets the maximum number of attempts.</summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>Gets or sets the backoff strategy.</summary>
    public BackoffPolicyOptions Backoff { get; set; } = new();

    /// <summary>Gets or sets an optional timeout for each retry attempt.</summary>
    public TimeSpan? PerAttemptTimeout { get; set; }
}

/// <summary>Settings for a retry backoff strategy.</summary>
public sealed class BackoffPolicyOptions
{
    /// <summary>Gets or sets the strategy name: None, Constant, Linear, or Exponential.</summary>
    public BackoffStrategy Strategy { get; set; } = BackoffStrategy.None;

    /// <summary>Gets or sets the initial delay.</summary>
    public TimeSpan InitialDelay { get; set; }

    /// <summary>Gets or sets the linear increment.</summary>
    public TimeSpan Increment { get; set; }

    /// <summary>Gets or sets the exponential multiplier.</summary>
    public double Multiplier { get; set; } = 2;

    /// <summary>Gets or sets an optional maximum exponential delay.</summary>
    public TimeSpan? MaxDelay { get; set; }
}

/// <summary>Supported retry backoff strategies.</summary>
public enum BackoffStrategy
{
    /// <summary>No delay between attempts.</summary>
    None,
    /// <summary>A constant delay between attempts.</summary>
    Constant,
    /// <summary>A linearly increasing delay.</summary>
    Linear,
    /// <summary>An exponentially increasing delay.</summary>
    Exponential
}

/// <summary>Settings for one circuit breaker.</summary>
public sealed class CircuitBreakerPolicyOptions
{
    /// <summary>Gets or sets the consecutive failure threshold.</summary>
    public int FailureThreshold { get; set; } = 5;

    /// <summary>Gets or sets how long the breaker remains open.</summary>
    public TimeSpan ResetTimeout { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>Settings for one timeout policy.</summary>
public sealed class TimeoutPolicyOptions
{
    /// <summary>Gets or sets the maximum operation duration.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>Settings for one bulkhead policy.</summary>
public sealed class BulkheadPolicyOptions
{
    /// <summary>Gets or sets the maximum concurrent operations.</summary>
    public int MaxConcurrency { get; set; } = 10;

    /// <summary>Gets or sets the maximum queued operations.</summary>
    public int MaxQueueSize { get; set; }
}

/// <summary>Settings for one local rate limit.</summary>
public sealed class RateLimitPolicyOptions
{
    /// <summary>Gets or sets the strategy: FixedWindow, SlidingWindow, or TokenBucket.</summary>
    public RateLimitStrategy Strategy { get; set; } = RateLimitStrategy.FixedWindow;

    /// <summary>Gets or sets the fixed-window permit count or token-bucket size.</summary>
    public int PermitLimit { get; set; } = 100;

    /// <summary>Gets or sets the time window or token replenishment period.</summary>
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Gets or sets sliding-window segments.</summary>
    public int SegmentsPerWindow { get; set; } = 10;

    /// <summary>Gets or sets the number of tokens replenished per period for a token bucket.</summary>
    public int TokensPerPeriod { get; set; } = 10;

    /// <summary>Gets or sets the maximum queued calls. Zero disables queueing.</summary>
    public int QueueLimit { get; set; }

    /// <summary>Gets or sets the maximum time a queued call waits.</summary>
    public TimeSpan QueueTimeout { get; set; } = TimeSpan.FromSeconds(5);
}

/// <summary>Supported local rate-limit strategies.</summary>
public enum RateLimitStrategy
{
    /// <summary>Resets permits at fixed window boundaries.</summary>
    FixedWindow,
    /// <summary>Uses a rolling window divided into segments.</summary>
    SlidingWindow,
    /// <summary>Replenishes tokens periodically.</summary>
    TokenBucket
}

/// <summary>References named policies to compose into one resilience policy.</summary>
public sealed class ResiliencePolicyOptions
{
    /// <summary>Gets or sets the overall timeout policy name.</summary>
    public string? TimeoutPolicy { get; set; }

    /// <summary>Gets or sets the retry policy name.</summary>
    public string? RetryPolicy { get; set; }

    /// <summary>Gets or sets the rate limit policy name.</summary>
    public string? RateLimitPolicy { get; set; }

    /// <summary>Gets or sets the circuit breaker policy name.</summary>
    public string? CircuitBreaker { get; set; }

    /// <summary>Gets or sets the bulkhead policy name.</summary>
    public string? BulkheadPolicy { get; set; }
}
