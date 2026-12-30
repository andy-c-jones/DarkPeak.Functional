namespace DarkPeak.Functional;

/// <summary>
/// Immutable retry policy built via fluent API.
/// </summary>
public sealed record RetryPolicy
{
    internal int MaxAttempts { get; init; } = 3;
    internal Func<int, TimeSpan> BackoffStrategy { get; init; } = _ => TimeSpan.Zero;
    internal Func<Error, bool>? RetryPredicate { get; init; }
    internal Action<int, Error, TimeSpan>? OnRetryCallback { get; init; }

    /// <summary>
    /// Sets the backoff strategy for delays between retry attempts.
    /// The function receives the attempt number (1-based) and returns the delay.
    /// </summary>
    public RetryPolicy WithBackoff(Func<int, TimeSpan> backoffStrategy) =>
        this with { BackoffStrategy = backoffStrategy };

    /// <summary>
    /// Sets a predicate to determine which errors are retryable.
    /// If not set, all errors are retried.
    /// </summary>
    public RetryPolicy WithRetryWhen(Func<Error, bool> predicate) =>
        this with { RetryPredicate = predicate };

    /// <summary>
    /// Adds a callback invoked before each retry attempt, for logging or observability.
    /// Receives the attempt number (1-based) and the error that triggered the retry.
    /// </summary>
    /// <remarks>
    /// Callbacks are additive: calling this method (or the overload that also receives the delay)
    /// more than once keeps every callback, and they run in the order they were added.
    /// If a callback throws, callbacks added after it are not invoked.
    /// </remarks>
    public RetryPolicy OnRetry(Action<int, Error> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return OnRetry((attempt, error, _) => callback(attempt, error));
    }

    /// <summary>
    /// Adds a callback invoked before each retry attempt, for logging or observability.
    /// Receives the attempt number (1-based), the error that triggered the retry, and the delay
    /// that will be waited before the next attempt (<see cref="TimeSpan.Zero"/> when there is none).
    /// </summary>
    /// <remarks>
    /// Callbacks are additive: calling this method (or the overload without the delay)
    /// more than once keeps every callback, and they run in the order they were added.
    /// If a callback throws, callbacks added after it are not invoked.
    /// </remarks>
    public RetryPolicy OnRetry(Action<int, Error, TimeSpan> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return this with { OnRetryCallback = OnRetryCallback + callback };
    }

    /// <summary>
    /// Executes a function with the configured retry policy.
    /// Returns the first successful result, or the last failure if all attempts are exhausted.
    /// </summary>
    public Result<T, TError> Execute<T, TError>(Func<Result<T, TError>> func) where TError : Error
    {
        using var activity = PolicyTelemetry.StartRetry(MaxAttempts);
        Result<T, TError>? lastResult = null;
        var attemptCount = 0;

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            attemptCount = attempt;
            lastResult = func();

            TError error;
            switch (lastResult)
            {
                case Success<T, TError>:
                    return PolicyTelemetry.CompleteRetry(activity, lastResult, attemptCount);
                case Failure<T, TError>(var failureError):
                    error = failureError;
                    break;
                case null:
                    throw NullResult();
            }

            var shouldRetry = attempt < MaxAttempts;
            if (!shouldRetry)
                break;

            if (RetryPredicate is not null && !RetryPredicate(error))
                break;

            var delay = BackoffStrategy(attempt);
            PolicyTelemetry.RecordRetry(error);
            OnRetryCallback?.Invoke(attempt, error, delay);

            if (delay > TimeSpan.Zero)
                Thread.Sleep(delay);
        }

        return PolicyTelemetry.CompleteRetry(activity, lastResult!, attemptCount);
    }

    /// <summary>
    /// Executes an async function with the configured retry policy.
    /// Returns the first successful result, or the last failure if all attempts are exhausted.
    /// </summary>
    public async Task<Result<T, TError>> ExecuteAsync<T, TError>(Func<Task<Result<T, TError>>> func)
        where TError : Error
    {
        using var activity = PolicyTelemetry.StartRetry(MaxAttempts);
        Result<T, TError>? lastResult = null;
        var attemptCount = 0;

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            attemptCount = attempt;
            lastResult = await func();

            TError error;
            switch (lastResult)
            {
                case Success<T, TError>:
                    return PolicyTelemetry.CompleteRetry(activity, lastResult, attemptCount);
                case Failure<T, TError>(var failureError):
                    error = failureError;
                    break;
                case null:
                    throw NullResult();
            }

            var shouldRetry = attempt < MaxAttempts;
            if (!shouldRetry)
                break;

            if (RetryPredicate is not null && !RetryPredicate(error))
                break;

            var delay = BackoffStrategy(attempt);
            PolicyTelemetry.RecordRetry(error);
            OnRetryCallback?.Invoke(attempt, error, delay);

            if (delay > TimeSpan.Zero)
                await Task.Delay(delay);
        }

        return PolicyTelemetry.CompleteRetry(activity, lastResult!, attemptCount);
    }

    /// <summary>
    /// Executes an async function with the configured retry policy and cancellation support.
    /// Returns the first successful result, or the last failure if all attempts are exhausted.
    /// </summary>
    /// <param name="func">The async function to execute. Receives a <see cref="CancellationToken"/>.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    public async Task<Result<T, TError>> ExecuteAsync<T, TError>(
        Func<CancellationToken, Task<Result<T, TError>>> func,
        CancellationToken cancellationToken = default)
        where TError : Error
    {
        using var activity = PolicyTelemetry.StartRetry(MaxAttempts);
        Result<T, TError>? lastResult = null;
        var attemptCount = 0;

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            attemptCount = attempt;
            lastResult = await func(cancellationToken);

            TError error;
            switch (lastResult)
            {
                case Success<T, TError>:
                    return PolicyTelemetry.CompleteRetry(activity, lastResult, attemptCount);
                case Failure<T, TError>(var failureError):
                    error = failureError;
                    break;
                case null:
                    throw NullResult();
            }

            var shouldRetry = attempt < MaxAttempts;
            if (!shouldRetry)
                break;

            if (RetryPredicate is not null && !RetryPredicate(error))
                break;

            var delay = BackoffStrategy(attempt);
            PolicyTelemetry.RecordRetry(error);
            OnRetryCallback?.Invoke(attempt, error, delay);

            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, cancellationToken);
        }

        return PolicyTelemetry.CompleteRetry(activity, lastResult!, attemptCount);
    }

    private static InvalidOperationException NullResult() =>
        new("The retried function returned null instead of a result.");
}

/// <summary>
/// Entry point for building retry policies.
/// </summary>
public static class Retry
{
    /// <summary>
    /// Creates a retry policy with the specified maximum number of attempts.
    /// </summary>
    /// <param name="maxAttempts">The maximum number of attempts (must be at least 1).</param>
    public static RetryPolicy WithMaxAttempts(int maxAttempts)
    {
        if (maxAttempts < 1)
            throw new ArgumentOutOfRangeException(nameof(maxAttempts), "Must be at least 1.");

        return new RetryPolicy { MaxAttempts = maxAttempts };
    }
}

/// <summary>
/// Provides static factory methods for common backoff strategies.
/// </summary>
public static class Backoff
{
    /// <summary>
    /// No delay between retries.
    /// </summary>
    public static Func<int, TimeSpan> None => _ => TimeSpan.Zero;

    /// <summary>
    /// Constant delay between retries.
    /// </summary>
    public static Func<int, TimeSpan> Constant(TimeSpan delay) =>
        _ => delay;

    /// <summary>
    /// Linearly increasing delay: initial + (attempt - 1) * increment.
    /// </summary>
    public static Func<int, TimeSpan> Linear(TimeSpan initial, TimeSpan increment) =>
        attempt => initial + TimeSpan.FromTicks(increment.Ticks * (attempt - 1));

    /// <summary>
    /// Exponentially increasing delay: initial * multiplier^(attempt - 1).
    /// </summary>
    public static Func<int, TimeSpan> Exponential(TimeSpan initial, double multiplier = 2.0) =>
        attempt => TimeSpan.FromTicks((long)(initial.Ticks * Math.Pow(multiplier, attempt - 1)));

    /// <summary>
    /// Exponentially increasing delay with a maximum cap.
    /// </summary>
    public static Func<int, TimeSpan> Exponential(TimeSpan initial, double multiplier, TimeSpan maxDelay) =>
        attempt =>
        {
            var delay = TimeSpan.FromTicks((long)(initial.Ticks * Math.Pow(multiplier, attempt - 1)));
            return delay > maxDelay ? maxDelay : delay;
        };
}
