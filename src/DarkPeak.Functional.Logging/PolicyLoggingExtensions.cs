using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Logging;

/// <summary>
/// <c>WithLogging</c> extensions that log retry attempts, circuit breaker state transitions and
/// bulkhead and rate limit rejections through an <see cref="ILogger"/>.
/// </summary>
/// <remarks>
/// <para>
/// Each extension registers an additional hook (<c>OnRetry</c>, <c>OnStateChange</c>, <c>OnRejected</c>),
/// so it composes with hooks you add yourself instead of replacing them. Hooks run in the order they were added.
/// </para>
/// <para>
/// Every event has a stable <see cref="EventId"/> and name so it can be filtered or alerted on:
/// 1 <c>RetryAttemptFailed</c> (Warning), 2 <c>CircuitBreakerStateChanged</c>
/// (Warning when the circuit opens, Information otherwise), 3 <c>BulkheadRejected</c> (Warning)
/// and 10 <c>RateLimitRejected</c> (Warning).
/// </para>
/// </remarks>
public static class PolicyLoggingExtensions
{
    /// <summary>
    /// Logs each retry attempt with the attempt number, the delay before the next attempt and the error.
    /// </summary>
    /// <param name="policy">The retry policy.</param>
    /// <param name="logger">The logger to write to.</param>
    /// <returns>A new policy that also logs retries.</returns>
    public static RetryPolicy WithLogging(this RetryPolicy policy, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(logger);

        return policy.OnRetry(RetryLogger(logger));
    }

    /// <summary>
    /// Logs each retry attempt with the attempt number, the delay before the next attempt and the error.
    /// </summary>
    /// <param name="builder">The retry policy builder.</param>
    /// <param name="logger">The logger to write to.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static RetryPolicyBuilder WithLogging(this RetryPolicyBuilder builder, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(logger);

        return builder.OnRetry(RetryLogger(logger));
    }

    /// <summary>
    /// Logs each circuit breaker state transition (for example Closed to Open, Open to HalfOpen).
    /// </summary>
    /// <param name="policy">The circuit breaker policy.</param>
    /// <param name="logger">The logger to write to.</param>
    /// <returns>A new policy that also logs state transitions.</returns>
    public static CircuitBreakerPolicy WithLogging(this CircuitBreakerPolicy policy, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(logger);

        return policy.OnStateChange(StateChangeLogger(logger));
    }

    /// <summary>
    /// Logs each circuit breaker state transition (for example Closed to Open, Open to HalfOpen).
    /// </summary>
    /// <param name="builder">The circuit breaker policy builder.</param>
    /// <param name="logger">The logger to write to.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static CircuitBreakerPolicyBuilder WithLogging(this CircuitBreakerPolicyBuilder builder, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(logger);

        return builder.OnStateChange(StateChangeLogger(logger));
    }

    /// <summary>
    /// Logs each request the bulkhead rejects, with the configured concurrency and queue limits.
    /// </summary>
    /// <param name="policy">The bulkhead policy.</param>
    /// <param name="logger">The logger to write to.</param>
    /// <returns>A new policy that also logs rejections.</returns>
    public static BulkheadPolicy WithLogging(this BulkheadPolicy policy, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(logger);

        return policy.OnRejected(RejectionLogger(logger));
    }

    /// <summary>
    /// Logs each request the bulkhead rejects, with the configured concurrency and queue limits.
    /// </summary>
    /// <param name="builder">The bulkhead policy builder.</param>
    /// <param name="logger">The logger to write to.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static BulkheadPolicyBuilder WithLogging(this BulkheadPolicyBuilder builder, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(logger);

        return builder.OnRejected(RejectionLogger(logger));
    }

    /// <summary>Adds a warning for rate limit denials and queue timeouts before building the policy.</summary>
    public static RateLimitPolicyBuilder WithLogging(this RateLimitPolicyBuilder builder, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(logger);
        return builder.OnRejected(error =>
            LogMessages.RateLimitRejected(logger, error.Code, error.RetryAfter?.TotalMilliseconds));
    }

    private static Action<int, Error, TimeSpan> RetryLogger(ILogger logger) =>
        (attempt, error, delay) => LogMessages.RetryAttemptFailed(
            logger, attempt, delay.TotalMilliseconds, LogMessages.ErrorType(error), error.Message);

    private static Action<CircuitBreakerState, CircuitBreakerState> StateChangeLogger(ILogger logger) =>
        (previous, current) => LogMessages.CircuitBreakerStateChanged(
            logger,
            current == CircuitBreakerState.Open ? LogLevel.Warning : LogLevel.Information,
            previous,
            current);

    private static Action<BulkheadRejectedError> RejectionLogger(ILogger logger) =>
        rejection => LogMessages.BulkheadRejected(logger, rejection.MaxConcurrency, rejection.MaxQueueSize);
}
