using System.Diagnostics;
using System.Threading.RateLimiting;

namespace DarkPeak.Functional;

/// <summary>Limits admissions to a shared, in-process quota. Build one per client with <see cref="RateLimit"/>.</summary>
/// <remarks>
/// Each admitted call consumes one permit, even if the operation fails or throws.
/// Reuse the policy across threads. Its creator owns disposal, including when used in a composite.
/// </remarks>
public sealed class RateLimitPolicy : IDisposable, IAttemptPolicy<Error>
{
    private readonly RateLimiter _limiter;
    private readonly string _strategy;
    private readonly TimeSpan? _queueTimeout;
    private readonly Action<RateLimitError>? _onRejected;
    private readonly TimeProvider _clock;
    private int _disposed;

    internal RateLimitPolicy(RateLimiter limiter, string strategy, TimeSpan? queueTimeout,
        Action<RateLimitError>? onRejected, TimeProvider clock)
    {
        _limiter = limiter;
        _strategy = strategy;
        _queueTimeout = queueTimeout;
        _onRejected = onRejected;
        _clock = clock;
    }

    /// <summary>Runs the operation if a permit is available. Never queues or blocks for a permit.</summary>
    public Result<T, Error> Execute<T>(Func<Result<T, Error>> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        using var activity = PolicyTelemetry.StartRateLimit();
        CheckAccess(activity, default, null);
        using var lease = AttemptAcquire(activity);
        var result = Admitted(activity, lease, default, null) ? func() : Reject<T>(lease);
        return PolicyTelemetry.Complete(activity, result);
    }

    /// <summary>Runs the operation after admission, waiting only when queueing is enabled.</summary>
    /// <remarks>
    /// The queue deadline applies only to acquisition. A full queue or expired deadline returns
    /// <see cref="RateLimitError"/>. Caller cancellation and operation exceptions propagate.
    /// </remarks>
    public async Task<Result<T, Error>> ExecuteAsync<T>(
        Func<CancellationToken, Task<Result<T, Error>>> func, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(func);
        using var activity = PolicyTelemetry.StartRateLimit();
        CheckAccess(activity, cancellationToken, null);
        var (lease, queuedAt) = _queueTimeout is { } timeout
            ? await WaitAsync(activity, timeout, cancellationToken)
            : (AttemptAcquire(activity), null);
        using (lease)
        {
            var result = Admitted(activity, lease, cancellationToken, queuedAt)
                ? await func(cancellationToken)
                : Reject<T>(lease);
            return PolicyTelemetry.Complete(activity, result);
        }
    }

    private RateLimitLease AttemptAcquire(Activity? activity)
    {
        try
        {
            return _limiter.AttemptAcquire();
        }
        catch (ObjectDisposedException)
        {
            PolicyTelemetry.RecordRateAcquisition(activity, _strategy, "disposed", _clock, null);
            throw;
        }
    }

    // A cancelled wait has no lease. CheckAccess distinguishes caller cancellation from expiry.
    private async ValueTask<(RateLimitLease? Lease, long? QueuedAt)> WaitAsync(
        Activity? activity, TimeSpan timeout, CancellationToken token)
    {
        long? queuedAt = null;
        using var deadline = new CancellationTokenSource(timeout, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        try
        {
            var acquisition = _limiter.AcquireAsync(1, linked.Token);
            if (!acquisition.IsCompleted)
                queuedAt = PolicyTelemetry.StartRateQueue(_clock);

            return (await acquisition, queuedAt);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            return (null, queuedAt);
        }
        catch (ObjectDisposedException)
        {
            PolicyTelemetry.RecordRateAcquisition(activity, _strategy, "disposed", _clock, queuedAt);
            throw;
        }
    }

    private bool Admitted(Activity? activity, RateLimitLease? lease, CancellationToken token, long? queuedAt)
    {
        if (lease is { IsAcquired: true })
        {
            PolicyTelemetry.RecordRateAcquisition(activity, _strategy, "acquired", _clock, queuedAt);
            return true;
        }

        // Disposal completes waiting acquisitions with failed leases, not exceptions.
        CheckAccess(activity, token, queuedAt);
        PolicyTelemetry.RecordRateAcquisition(activity, _strategy, lease is null ? "queue_timeout" : "rejected", _clock, queuedAt);
        return false;
    }

    private void CheckAccess(Activity? activity, CancellationToken token, long? queuedAt)
    {
        if (token.IsCancellationRequested)
        {
            PolicyTelemetry.RecordRateAcquisition(activity, _strategy, "cancelled", _clock, queuedAt);
            token.ThrowIfCancellationRequested();
        }
        if (Volatile.Read(ref _disposed) != 0)
        {
            PolicyTelemetry.RecordRateAcquisition(activity, _strategy, "disposed", _clock, queuedAt);
            throw new ObjectDisposedException(nameof(RateLimitPolicy));
        }
    }

    private Result<T, Error> Reject<T>(RateLimitLease? lease)
    {
        var error = lease is null
            ? new RateLimitError { Message = "Rate limit queue deadline exceeded.", Code = "RATE_LIMIT_QUEUE_TIMEOUT" }
            : new RateLimitError
            {
                Message = "Rate limit exceeded.",
                Code = "RATE_LIMITED",
                RetryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var delay) ? delay : null
            };
        _onRejected?.Invoke(error);
        return Result.Failure<T, Error>(error);
    }

    /// <summary>Stops replenishment and wakes waiters with <see cref="ObjectDisposedException"/>. Admitted work continues.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _limiter.Dispose();
    }
}

/// <summary>Immutable settings for one rate limiting strategy.</summary>
public sealed record RateLimitPolicyBuilder
{
    private readonly string _strategy;
    private readonly Func<int, RateLimiter> _create;
    private int QueueSize { get; init; }
    private TimeSpan? QueueTimeout { get; init; }
    private Action<RateLimitError>? Rejected { get; init; }

    internal RateLimitPolicyBuilder(string strategy, Func<int, RateLimiter> create)
    {
        _strategy = strategy;
        _create = create;
    }

    /// <summary>Allows up to <paramref name="maxQueueSize"/> async calls to wait in FIFO order for at most <paramref name="queueTimeout"/> each.</summary>
    public RateLimitPolicyBuilder WithQueueing(int maxQueueSize, TimeSpan queueTimeout)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxQueueSize);
        RateLimit.ValidatePeriod(queueTimeout, nameof(queueTimeout));
        return this with { QueueSize = maxQueueSize, QueueTimeout = queueTimeout };
    }

    /// <summary>Adds a callback for denials and queue timeouts, not caller cancellation or disposal.</summary>
    public RateLimitPolicyBuilder OnRejected(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return OnRejected(_ => callback());
    }

    /// <summary>Adds a callback receiving the returned error. Callbacks run in order until one throws.</summary>
    public RateLimitPolicyBuilder OnRejected(Action<RateLimitError> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return this with { Rejected = Rejected + callback };
    }

    /// <summary>Creates an independent quota. The caller must dispose the policy.</summary>
    public RateLimitPolicy Build() => new(_create(QueueSize), _strategy, QueueTimeout, Rejected, TimeProvider.System);
}

/// <summary>Builds local rate limits. Use <see cref="Bulkhead"/> to limit concurrent work instead.</summary>
public static class RateLimit
{
    /// <summary>Resets the full permit budget at each window boundary.</summary>
    public static RateLimitPolicyBuilder WithFixedWindow(int permits, TimeSpan window)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(permits);
        ValidatePeriod(window, nameof(window));
        return new("fixed_window", size => new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
        {
            PermitLimit = permits,
            Window = window,
            QueueLimit = size,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        }));
    }

    /// <summary>Restores permits as their segments leave the rolling window.</summary>
    public static RateLimitPolicyBuilder WithSlidingWindow(int permits, TimeSpan window, int segments)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(permits);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(segments);
        ValidatePeriod(TimeSpan.FromTicks(window.Ticks / segments), nameof(window));
        return new("sliding_window", size => new SlidingWindowRateLimiter(new SlidingWindowRateLimiterOptions
        {
            PermitLimit = permits,
            Window = window,
            SegmentsPerWindow = segments,
            QueueLimit = size,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        }));
    }

    /// <summary>Starts full and adds tokens each period, up to <paramref name="bucketSize"/>.</summary>
    public static RateLimitPolicyBuilder WithTokenBucket(int bucketSize, int tokensPerPeriod, TimeSpan replenishmentPeriod)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bucketSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tokensPerPeriod);
        ValidatePeriod(replenishmentPeriod, nameof(replenishmentPeriod));
        return new("token_bucket", size => new TokenBucketRateLimiter(new TokenBucketRateLimiterOptions
        {
            TokenLimit = bucketSize,
            TokensPerPeriod = tokensPerPeriod,
            ReplenishmentPeriod = replenishmentPeriod,
            QueueLimit = size,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        }));
    }

    internal static void ValidatePeriod(TimeSpan period, string parameter)
    {
        if (period < TimeSpan.FromMilliseconds(1) || period > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(parameter, "Timer intervals must be between 1 and 4294967294 milliseconds.");
    }
}
