using System.ComponentModel;

namespace DarkPeak.Functional;

// Policies that create their own errors run Result<T, Error> operations only, so only an Error builder can hold them.
internal interface IAttemptPolicy<TError> where TError : Error
{
    Task<Result<T, TError>> ExecuteAsync<T>(
        Func<CancellationToken, Task<Result<T, TError>>> func, CancellationToken cancellationToken);
}

// A hidden overload that binds a narrower Result before the plain-value overload can wrap it as a value.
internal static class NarrowErrorGuard
{
    internal const string Message =
        "This policy creates its own errors, so the operation must return Result<T, Error>. " +
        "Widen a narrower error with MapError<Error>(error => error) and pass one type argument at most.";

    internal static NotSupportedException Rejected() => new(Message);
}

/// <summary>
/// Composite resilience policy that chains multiple resilience strategies
/// (Timeout, Retry, Rate Limit, Circuit Breaker, Bulkhead) in a unified, composable way.
/// </summary>
/// <remarks>
/// <para>
/// The resilience policy applies strategies in the following order:
/// <list type="number">
///   <item><description>Overall Timeout (wraps everything)</description></item>
///   <item><description>Retry (with optional per-attempt timeout)</description></item>
///   <item><description>Rate Limit (charges each attempt)</description></item>
///   <item><description>Circuit Breaker (protects downstream)</description></item>
///   <item><description>Bulkhead (limits concurrency)</description></item>
/// </list>
/// </para>
/// <para>
/// This ordering ensures that:
/// - The overall timeout prevents infinite retries
/// - Retries can have their own per-attempt timeout
/// - Circuit breaker prevents cascading failures even during retries
/// - Bulkhead protects resources at the innermost level
/// </para>
/// <para>
/// Every policy except retry can return its own error (<see cref="TimeoutError"/>, <see cref="RateLimitError"/>,
/// <see cref="CircuitBreakerOpenError"/>, <see cref="BulkheadRejectedError"/>), so the builder methods exist only on
/// <see cref="ResiliencePolicyBuilder{TError}"/> for <see cref="Error"/>. Create the builder with
/// <c>ResiliencePolicy.Create&lt;Error&gt;()</c> and widen narrower operation errors with
/// <c>MapError&lt;Error&gt;(error =&gt; error)</c>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var policy = ResiliencePolicy.Create&lt;Error&gt;()
///     .WithTimeout(TimeSpan.FromSeconds(30))
///     .WithRetry(r => r
///         .WithMaxAttempts(3)
///         .WithBackoff(Backoff.Exponential(TimeSpan.FromMilliseconds(200)))
///         .WithTimeout(TimeSpan.FromSeconds(5)))
///     .WithCircuitBreaker(cb => cb
///         .WithFailureThreshold(5)
///         .WithResetTimeout(TimeSpan.FromMinutes(1)))
///     .WithBulkhead(b => b
///         .WithMaxConcurrency(10)
///         .WithMaxQueueSize(20))
///     .Build();
///
/// var result = await policy.ExecuteAsync(
///     async ct => await httpClient.GetResultAsync&lt;Data&gt;("/api/data", ct));
/// </code>
/// </example>
/// <typeparam name="TError">The error type of the operations. Only <see cref="Error"/> can be configured with policies.</typeparam>
public sealed class ResiliencePolicy<TError> where TError : Error
{
    private readonly IAttemptPolicy<TError>? _overallTimeout;
    private readonly RetryPolicy? _retry;
    private readonly IAttemptPolicy<TError>? _perAttemptTimeout;
    private readonly IAttemptPolicy<TError>? _rateLimit;
    private readonly IAttemptPolicy<TError>? _circuitBreaker;
    private readonly IAttemptPolicy<TError>? _bulkhead;

    internal ResiliencePolicy(
        IAttemptPolicy<TError>? overallTimeout,
        RetryPolicy? retry,
        IAttemptPolicy<TError>? perAttemptTimeout,
        IAttemptPolicy<TError>? rateLimit,
        IAttemptPolicy<TError>? circuitBreaker,
        IAttemptPolicy<TError>? bulkhead)
    {
        _overallTimeout = overallTimeout;
        _retry = retry;
        _perAttemptTimeout = perAttemptTimeout;
        _rateLimit = rateLimit;
        _circuitBreaker = circuitBreaker;
        _bulkhead = bulkhead;
    }

    /// <summary>
    /// Executes an async function through all configured resilience policies.
    /// </summary>
    /// <param name="func">The async function to execute. Receives a <see cref="CancellationToken"/>.</param>
    /// <param name="cancellationToken">Optional cancellation token to cancel the operation externally.</param>
    public Task<Result<T, TError>> ExecuteAsync<T>(
        Func<CancellationToken, Task<Result<T, TError>>> func,
        CancellationToken cancellationToken = default)
    {
        // Built from the innermost policy outwards. A local rate limit denial sits outside the circuit breaker,
        // so it never counts as a downstream failure, and the per-attempt timeout includes the wait for a permit.
        var attempt = Wrap(_perAttemptTimeout, Wrap(_rateLimit, Wrap(_circuitBreaker, Wrap(_bulkhead, func))));
        var retried = _retry is { } retry
            ? ct => retry.ExecuteAsync(attempt, ct)
            : attempt;

        return Wrap(_overallTimeout, retried)(cancellationToken);
    }

    private static Func<CancellationToken, Task<Result<T, TError>>> Wrap<T>(
        IAttemptPolicy<TError>? policy, Func<CancellationToken, Task<Result<T, TError>>> inner) =>
        policy is null ? inner : ct => policy.ExecuteAsync(inner, ct);
}

/// <summary>
/// Builder for constructing composite resilience policies.
/// </summary>
/// <remarks>
/// The configuration methods (<c>WithTimeout</c>, <c>WithRetry</c>, <c>WithRateLimit</c>, <c>WithCircuitBreaker</c>
/// and <c>WithBulkhead</c>) are extension methods on <c>ResiliencePolicyBuilder&lt;Error&gt;</c> in
/// <see cref="ResiliencePolicy"/>, because each of those policies can return its own error.
/// </remarks>
/// <typeparam name="TError">The error type of the operations.</typeparam>
public sealed class ResiliencePolicyBuilder<TError> where TError : Error
{
    internal IAttemptPolicy<TError>? OverallTimeout { get; set; }
    internal RetryPolicy? Retries { get; set; }
    internal IAttemptPolicy<TError>? AttemptTimeout { get; set; }
    internal IAttemptPolicy<TError>? RateLimit { get; set; }
    internal IAttemptPolicy<TError>? Breaker { get; set; }
    internal IAttemptPolicy<TError>? Concurrency { get; set; }

    /// <summary>
    /// Builds the composite resilience policy.
    /// </summary>
    public ResiliencePolicy<TError> Build() =>
        new(OverallTimeout, Retries, AttemptTimeout, RateLimit, Breaker, Concurrency);
}

/// <summary>
/// Helper builder for configuring retry policies within a resilience policy.
/// Extends the standard retry configuration with per-attempt timeout support.
/// </summary>
public sealed class RetryPolicyBuilder
{
    private RetryPolicy _policy = new() { MaxAttempts = 3 };
    internal TimeoutPolicy? PerAttemptTimeout { get; private set; }

    /// <summary>
    /// Sets the maximum number of retry attempts.
    /// </summary>
    public RetryPolicyBuilder WithMaxAttempts(int maxAttempts)
    {
        if (maxAttempts < 1)
            throw new ArgumentOutOfRangeException(nameof(maxAttempts), "Must be at least 1.");

        _policy = _policy with { MaxAttempts = maxAttempts };
        return this;
    }

    /// <summary>
    /// Sets the backoff strategy for delays between retry attempts.
    /// </summary>
    public RetryPolicyBuilder WithBackoff(Func<int, TimeSpan> backoffStrategy)
    {
        _policy = _policy.WithBackoff(backoffStrategy);
        return this;
    }

    /// <summary>
    /// Sets a predicate to determine which errors are retryable.
    /// </summary>
    public RetryPolicyBuilder WithRetryWhen(Func<Error, bool> predicate)
    {
        _policy = _policy.WithRetryWhen(predicate);
        return this;
    }

    /// <summary>
    /// Adds a callback invoked before each retry attempt.
    /// Callbacks are additive; see <see cref="RetryPolicy.OnRetry(Action{int, Error})"/>.
    /// </summary>
    public RetryPolicyBuilder OnRetry(Action<int, Error> callback)
    {
        _policy = _policy.OnRetry(callback);
        return this;
    }

    /// <summary>
    /// Adds a callback invoked before each retry attempt that also receives the delay before the next attempt.
    /// Callbacks are additive; see <see cref="RetryPolicy.OnRetry(Action{int, Error, TimeSpan})"/>.
    /// </summary>
    public RetryPolicyBuilder OnRetry(Action<int, Error, TimeSpan> callback)
    {
        _policy = _policy.OnRetry(callback);
        return this;
    }

    /// <summary>
    /// Sets a per-attempt timeout that applies to each individual retry attempt.
    /// This is different from the overall timeout which applies to all attempts combined.
    /// </summary>
    public RetryPolicyBuilder WithTimeout(TimeSpan timeout)
    {
        PerAttemptTimeout = TimeoutPolicy.Create().WithTimeout(timeout);
        return this;
    }

    /// <summary>
    /// Sets a per-attempt timeout with a custom error factory.
    /// </summary>
    public RetryPolicyBuilder WithTimeout(TimeSpan timeout, Func<TimeSpan, Error> errorFactory)
    {
        PerAttemptTimeout = TimeoutPolicy.Create().WithTimeout(timeout).WithTimeoutError(errorFactory);
        return this;
    }

    /// <summary>Builds the configured retry policy.</summary>
    public RetryPolicy Build() => _policy;
}

/// <summary>
/// Helper builder for configuring circuit breaker policies within a resilience policy.
/// </summary>
public sealed class CircuitBreakerPolicyBuilder
{
    private CircuitBreakerPolicy _policy = new() { FailureThreshold = 5 };

    /// <summary>
    /// Sets the number of consecutive failures before the circuit opens.
    /// </summary>
    public CircuitBreakerPolicyBuilder WithFailureThreshold(int threshold)
    {
        if (threshold < 1)
            throw new ArgumentOutOfRangeException(nameof(threshold), "Must be at least 1.");

        _policy = _policy with { FailureThreshold = threshold };
        return this;
    }

    /// <summary>
    /// Sets the duration the circuit stays open before transitioning to half-open.
    /// </summary>
    public CircuitBreakerPolicyBuilder WithResetTimeout(TimeSpan timeout)
    {
        _policy = _policy.WithResetTimeout(timeout);
        return this;
    }

    /// <summary>
    /// Sets a predicate to determine which errors count toward the failure threshold.
    /// </summary>
    public CircuitBreakerPolicyBuilder WithBreakWhen(Func<Error, bool> predicate)
    {
        _policy = _policy.WithBreakWhen(predicate);
        return this;
    }

    /// <summary>
    /// Adds a callback invoked when the circuit breaker changes state.
    /// Callbacks are additive; see <see cref="CircuitBreakerPolicy.OnStateChange"/>.
    /// </summary>
    public CircuitBreakerPolicyBuilder OnStateChange(Action<CircuitBreakerState, CircuitBreakerState> callback)
    {
        _policy = _policy.OnStateChange(callback);
        return this;
    }

    internal CircuitBreakerPolicy Build() => _policy;
}

/// <summary>
/// Helper builder for configuring bulkhead policies within a resilience policy.
/// </summary>
public sealed class BulkheadPolicyBuilder
{
    private BulkheadPolicy _policy = new() { MaxConcurrency = 10 };

    /// <summary>
    /// Sets the maximum number of concurrent operations.
    /// </summary>
    public BulkheadPolicyBuilder WithMaxConcurrency(int maxConcurrency)
    {
        if (maxConcurrency < 1)
            throw new ArgumentOutOfRangeException(nameof(maxConcurrency), "Must be at least 1.");

        _policy = _policy with { MaxConcurrency = maxConcurrency };
        return this;
    }

    /// <summary>
    /// Sets the maximum queue size for waiting requests.
    /// </summary>
    public BulkheadPolicyBuilder WithMaxQueueSize(int maxQueueSize)
    {
        _policy = _policy.WithMaxQueueSize(maxQueueSize);
        return this;
    }

    /// <summary>
    /// Adds a callback invoked when a request is rejected.
    /// Callbacks are additive; see <see cref="BulkheadPolicy.OnRejected(Action)"/>.
    /// </summary>
    public BulkheadPolicyBuilder OnRejected(Action callback)
    {
        _policy = _policy.OnRejected(callback);
        return this;
    }

    /// <summary>
    /// Adds a callback invoked when a request is rejected that receives the <see cref="BulkheadRejectedError"/>.
    /// Callbacks are additive; see <see cref="BulkheadPolicy.OnRejected(Action{BulkheadRejectedError})"/>.
    /// </summary>
    public BulkheadPolicyBuilder OnRejected(Action<BulkheadRejectedError> callback)
    {
        _policy = _policy.OnRejected(callback);
        return this;
    }

    internal BulkheadPolicy Build() => _policy;
}

/// <summary>
/// Entry point for building composite resilience policies, and the configuration methods of its builder.
/// </summary>
/// <remarks>
/// The configuration methods extend <c>ResiliencePolicyBuilder&lt;Error&gt;</c> only. Timeout, rate limit, circuit breaker
/// and bulkhead policies return their own errors, so a builder for a narrower error type cannot add them, and the
/// compiler rejects the call instead of the policy failing with an <see cref="InvalidCastException"/> at run time.
/// </remarks>
public static class ResiliencePolicy
{
    /// <summary>
    /// Creates a new resilience policy builder.
    /// </summary>
    /// <remarks>
    /// Use <see cref="Error"/> as <typeparamref name="TError"/>: the configuration methods are only defined for
    /// <c>ResiliencePolicyBuilder&lt;Error&gt;</c>. Widen operations that return a narrower error with
    /// <c>MapError&lt;Error&gt;(error =&gt; error)</c>.
    /// </remarks>
    /// <typeparam name="TError">The error type of the operations.</typeparam>
    public static ResiliencePolicyBuilder<TError> Create<TError>() where TError : Error => new();

    /// <summary>
    /// Executes an async function that returns a plain value (not wrapped in Result) through all configured resilience policies.
    /// </summary>
    /// <param name="policy">The composite policy.</param>
    /// <param name="func">The async function to execute. Receives a <see cref="CancellationToken"/>.</param>
    /// <param name="cancellationToken">Optional cancellation token to cancel the operation externally.</param>
    public static Task<Result<T, Error>> ExecuteAsync<T>(
        this ResiliencePolicy<Error> policy,
        Func<CancellationToken, Task<T>> func,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(func);
        return policy.ExecuteAsync<T>(async ct => Result.Success<T, Error>(await func(ct)), cancellationToken);
    }

    /// <summary>
    /// Not supported: an operation returning a narrower error type would otherwise be wrapped as a plain value.
    /// </summary>
    [Obsolete(NarrowErrorGuard.Message, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static Task<Result<T, Error>> ExecuteAsync<T, TError>(
        this ResiliencePolicy<Error> policy,
        Func<CancellationToken, Task<Result<T, TError>>> func,
        CancellationToken cancellationToken = default)
        where TError : Error =>
        throw NarrowErrorGuard.Rejected();

    /// <summary>
    /// Configures an overall timeout that wraps the entire operation.
    /// This timeout applies across all retry attempts.
    /// </summary>
    /// <param name="builder">The builder to configure.</param>
    /// <param name="timeout">The maximum duration for the entire operation.</param>
    public static ResiliencePolicyBuilder<Error> WithTimeout(this ResiliencePolicyBuilder<Error> builder, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.OverallTimeout = TimeoutPolicy.Create().WithTimeout(timeout);
        return builder;
    }

    /// <summary>
    /// Configures an overall timeout using a reusable timeout policy.
    /// </summary>
    public static ResiliencePolicyBuilder<Error> WithTimeout(
        this ResiliencePolicyBuilder<Error> builder, TimeoutPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(policy);
        builder.OverallTimeout = policy;
        return builder;
    }

    /// <summary>
    /// Configures an overall timeout with a custom error factory.
    /// </summary>
    /// <param name="builder">The builder to configure.</param>
    /// <param name="timeout">The maximum duration for the entire operation.</param>
    /// <param name="errorFactory">A function to create the timeout error.</param>
    public static ResiliencePolicyBuilder<Error> WithTimeout(
        this ResiliencePolicyBuilder<Error> builder, TimeSpan timeout, Func<TimeSpan, Error> errorFactory)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.OverallTimeout = TimeoutPolicy.Create().WithTimeout(timeout).WithTimeoutError(errorFactory);
        return builder;
    }

    /// <summary>
    /// Configures a retry policy with an optional per-attempt timeout.
    /// The retry policy wraps the rate limit, circuit breaker and bulkhead.
    /// </summary>
    /// <param name="builder">The builder to configure.</param>
    /// <param name="configure">A function to configure the retry policy.</param>
    public static ResiliencePolicyBuilder<Error> WithRetry(
        this ResiliencePolicyBuilder<Error> builder, Func<RetryPolicyBuilder, RetryPolicyBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        var retry = configure(new RetryPolicyBuilder());
        builder.Retries = retry.Build();
        builder.AttemptTimeout = retry.PerAttemptTimeout;
        return builder;
    }

    /// <summary>
    /// Configures retries using a reusable policy, optionally with a per-attempt timeout.
    /// </summary>
    public static ResiliencePolicyBuilder<Error> WithRetry(
        this ResiliencePolicyBuilder<Error> builder,
        RetryPolicy policy,
        TimeoutPolicy? perAttemptTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(policy);
        builder.Retries = policy;
        builder.AttemptTimeout = perAttemptTimeout;
        return builder;
    }

    /// <summary>
    /// Borrows a shared rate limit for each attempt, inside both timeouts and outside the circuit breaker.
    /// The caller retains ownership. Use <see cref="RetryPolicyBuilder.WithRetryWhen"/> to exclude local denials.
    /// </summary>
    public static ResiliencePolicyBuilder<Error> WithRateLimit(this ResiliencePolicyBuilder<Error> builder, RateLimitPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(policy);
        builder.RateLimit = policy;
        return builder;
    }

    /// <summary>
    /// Configures a circuit breaker policy.
    /// The circuit breaker sits inside the rate limit and outside the bulkhead.
    /// </summary>
    /// <param name="builder">The builder to configure.</param>
    /// <param name="configure">A function to configure the circuit breaker starting with a default configuration.</param>
    public static ResiliencePolicyBuilder<Error> WithCircuitBreaker(
        this ResiliencePolicyBuilder<Error> builder, Func<CircuitBreakerPolicyBuilder, CircuitBreakerPolicyBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        builder.Breaker = configure(new CircuitBreakerPolicyBuilder()).Build();
        return builder;
    }

    /// <summary>
    /// Configures a composite policy to use a shared circuit breaker policy.
    /// </summary>
    public static ResiliencePolicyBuilder<Error> WithCircuitBreaker(
        this ResiliencePolicyBuilder<Error> builder, CircuitBreakerPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(policy);
        builder.Breaker = policy;
        return builder;
    }

    /// <summary>
    /// Configures a bulkhead policy to limit concurrency.
    /// The bulkhead is the innermost policy, closest to the actual operation.
    /// </summary>
    /// <param name="builder">The builder to configure.</param>
    /// <param name="configure">A function to configure the bulkhead starting with a default configuration.</param>
    public static ResiliencePolicyBuilder<Error> WithBulkhead(
        this ResiliencePolicyBuilder<Error> builder, Func<BulkheadPolicyBuilder, BulkheadPolicyBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        builder.Concurrency = configure(new BulkheadPolicyBuilder()).Build();
        return builder;
    }

    /// <summary>
    /// Configures a composite policy to use a shared bulkhead policy.
    /// </summary>
    public static ResiliencePolicyBuilder<Error> WithBulkhead(
        this ResiliencePolicyBuilder<Error> builder, BulkheadPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(policy);
        builder.Concurrency = policy;
        return builder;
    }
}
