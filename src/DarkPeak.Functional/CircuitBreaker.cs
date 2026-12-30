using System.Diagnostics;

namespace DarkPeak.Functional;

/// <summary>
/// Represents the state of a circuit breaker.
/// </summary>
public enum CircuitBreakerState
{
    /// <summary>
    /// Requests flow through normally. Failures are counted toward the threshold.
    /// </summary>
    Closed,

    /// <summary>
    /// Requests are immediately rejected. The circuit waits for the reset timeout before
    /// transitioning to <see cref="HalfOpen"/>.
    /// </summary>
    Open,

    /// <summary>
    /// A single probe request is allowed through; concurrent requests are rejected with
    /// <see cref="CircuitBreakerOpenError"/> until it completes. Success transitions to <see cref="Closed"/>,
    /// failure transitions back to <see cref="Open"/>. A probe that throws, or fails with an error that
    /// <see cref="CircuitBreakerPolicy.WithBreakWhen"/> ignores, leaves the circuit half-open for the next probe.
    /// </summary>
    HalfOpen
}

/// <summary>
/// Error returned when a circuit breaker rejects a request without executing it: the circuit is
/// <see cref="CircuitBreakerState.Open"/>, or it is <see cref="CircuitBreakerState.HalfOpen"/> and its single
/// trial request is still in progress.
/// </summary>
public sealed record CircuitBreakerOpenError : Error
{
    /// <summary>
    /// Gets or sets the time remaining until the circuit breaker transitions to half-open,
    /// or <see langword="null"/> when that time is unknown, for example while a half-open trial request is in progress.
    /// </summary>
    public TimeSpan? RetryAfter { get; init; }
}

/// <summary>
/// A point-in-time snapshot of a circuit breaker's state.
/// </summary>
/// <param name="State">The current state of the circuit breaker.</param>
/// <param name="ConsecutiveFailures">The number of consecutive failures recorded.</param>
/// <param name="LastFailureTime">The timestamp of the most recent failure, or null if no failures have occurred.</param>
/// <param name="ResetTimeout">The configured duration the circuit stays open before transitioning to half-open.</param>
public sealed record CircuitBreakerSnapshot(
    CircuitBreakerState State,
    int ConsecutiveFailures,
    DateTimeOffset? LastFailureTime,
    TimeSpan ResetTimeout);

/// <summary>
/// Immutable circuit breaker policy built via fluent API.
/// </summary>
/// <remarks>
/// <para>
/// The circuit breaker prevents cascading failures by short-circuiting requests to a failing
/// dependency. It tracks consecutive failures and transitions between three states:
/// </para>
/// <list type="bullet">
///   <item><term>Closed</term><description>Normal operation. Failures increment a counter. When the counter reaches the failure threshold, the circuit opens.</description></item>
///   <item><term>Open</term><description>All requests are immediately rejected with <see cref="CircuitBreakerOpenError"/>. After the reset timeout, the circuit transitions to half-open.</description></item>
///   <item><term>HalfOpen</term><description>One probe request is allowed through, and concurrent requests are rejected until it completes. On success the circuit closes; on failure it reopens.</description></item>
/// </list>
/// <para>
/// The policy configuration is immutable. Internal state (failure count, current state, timestamps)
/// is managed by a shared <see cref="CircuitBreakerStateTracker"/> allocated when the policy is created.
/// Multiple calls to Execute and ExecuteAsync share
/// this state, making the policy instance safe to reuse across threads.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var breaker = CircuitBreaker
///     .WithFailureThreshold(5)
///     .WithResetTimeout(TimeSpan.FromSeconds(30))
///     .WithBreakWhen(error => error is ExternalServiceError)
///     .OnStateChange((from, to) =>
///         logger.LogWarning("Circuit breaker: {From} -> {To}", from, to));
///
/// var result = await breaker.ExecuteAsync(
///     () => httpClient.GetResultAsync&lt;Data&gt;("/api/data"));
/// </code>
/// </example>
public sealed record CircuitBreakerPolicy : IAttemptPolicy<Error>
{
    internal int FailureThreshold { get; init; } = 5;
    internal TimeSpan ResetTimeout { get; init; } = TimeSpan.FromSeconds(30);
    internal Func<Error, bool>? BreakPredicate { get; init; }
    internal Action<CircuitBreakerState, CircuitBreakerState>? OnStateChangeCallback { get; init; }
    internal CircuitBreakerStateTracker StateTracker { get; init; } = new();
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>
    /// Returns a point-in-time snapshot of the circuit breaker's current state.
    /// The snapshot is read under the internal lock, so it is consistent at the moment of capture.
    /// </summary>
    public CircuitBreakerSnapshot GetSnapshot()
    {
        lock (StateTracker.Lock)
        {
            var effectiveState = StateTracker.State;
            if (effectiveState == CircuitBreakerState.Open
                && StateTracker.LastFailureTime.HasValue)
            {
                var elapsed = Clock.GetUtcNow() - StateTracker.LastFailureTime.Value;
                if (elapsed >= ResetTimeout)
                    effectiveState = CircuitBreakerState.HalfOpen;
            }

            return new CircuitBreakerSnapshot(
                effectiveState,
                StateTracker.ConsecutiveFailures,
                StateTracker.LastFailureTime,
                ResetTimeout);
        }
    }

    /// <summary>
    /// Sets the duration the circuit stays open before transitioning to half-open.
    /// </summary>
    /// <param name="timeout">The reset timeout duration.</param>
    public CircuitBreakerPolicy WithResetTimeout(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), "Must be greater than zero.");

        return this with { ResetTimeout = timeout };
    }

    /// <summary>
    /// Sets a predicate to determine which errors count toward the failure threshold.
    /// If not set, all errors count as failures.
    /// </summary>
    /// <param name="predicate">A function that returns true for errors that should trip the breaker.</param>
    public CircuitBreakerPolicy WithBreakWhen(Func<Error, bool> predicate) =>
        this with { BreakPredicate = predicate };

    /// <summary>
    /// Adds a callback invoked when the circuit breaker changes state, for logging or observability.
    /// </summary>
    /// <remarks>
    /// Callbacks are additive: calling this method more than once keeps every callback, and they run
    /// in the order they were added. If a callback throws, callbacks added after it are not invoked.
    /// Callbacks run while the circuit breaker holds its internal lock, so keep them fast.
    /// </remarks>
    /// <param name="callback">A function receiving the previous and new state.</param>
    public CircuitBreakerPolicy OnStateChange(Action<CircuitBreakerState, CircuitBreakerState> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return this with { OnStateChangeCallback = OnStateChangeCallback + callback };
    }

    /// <summary>
    /// Executes a function through the circuit breaker.
    /// Returns the function's result if the circuit admits the call,
    /// or a <see cref="CircuitBreakerOpenError"/> if the circuit is open or its half-open trial call is in progress.
    /// </summary>
    /// <remarks>
    /// The operation must return <c>Result&lt;T, Error&gt;</c>, because the policy adds its own error.
    /// Widen a narrower error with <c>MapError&lt;Error&gt;(error =&gt; error)</c>.
    /// </remarks>
    public Result<T, Error> Execute<T>(Func<Result<T, Error>> func)
    {
        using var activity = PolicyTelemetry.StartCircuitBreaker();
        var admission = Admit(activity);
        if (!admission.Admitted)
            return PolicyTelemetry.Complete(activity, Rejected<T>(admission));

        Result<T, Error> result;
        try
        {
            result = func();
        }
        catch
        {
            Release(admission);
            throw;
        }

        return PolicyTelemetry.Complete(activity, RecordOutcome(result, admission));
    }

    /// <summary>
    /// Executes an async function through the circuit breaker.
    /// Returns the function's result if the circuit admits the call,
    /// or a <see cref="CircuitBreakerOpenError"/> if the circuit is open or its half-open trial call is in progress.
    /// </summary>
    public Task<Result<T, Error>> ExecuteAsync<T>(Func<Task<Result<T, Error>>> func) =>
        ExecuteAsync(_ => func());

    /// <summary>
    /// Executes an async function through the circuit breaker with cancellation support.
    /// Returns the function's result if the circuit admits the call,
    /// or a <see cref="CircuitBreakerOpenError"/> if the circuit is open or its half-open trial call is in progress.
    /// </summary>
    /// <param name="func">The async function to execute. Receives a <see cref="CancellationToken"/>.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    public async Task<Result<T, Error>> ExecuteAsync<T>(
        Func<CancellationToken, Task<Result<T, Error>>> func,
        CancellationToken cancellationToken = default)
    {
        using var activity = PolicyTelemetry.StartCircuitBreaker();
        var admission = Admit(activity);
        if (!admission.Admitted)
            return PolicyTelemetry.Complete(activity, Rejected<T>(admission));

        Result<T, Error> result;
        try
        {
            result = await func(cancellationToken);
        }
        catch
        {
            Release(admission);
            throw;
        }

        return PolicyTelemetry.Complete(activity, RecordOutcome(result, admission));
    }

    private static Result<T, Error> Rejected<T>(Admission admission) =>
        Result.Failure<T, Error>(new CircuitBreakerOpenError
        {
            Message = admission.State == CircuitBreakerState.HalfOpen
                ? "Circuit breaker is half-open and its trial request is in progress. Requests are being rejected."
                : "Circuit breaker is open. Requests are being rejected.",
            RetryAfter = admission.RetryAfter
        });

    private Result<T, Error> RecordOutcome<T>(Result<T, Error> result, Admission admission)
    {
        switch (result)
        {
            case Success<T, Error>:
                OnSuccess(admission);
                break;
            case Failure<T, Error>(var error):
                OnFailure(error, admission);
                break;
            case null:
                Release(admission);
                throw new InvalidOperationException("The protected function returned null instead of a result.");
        }

        return result;
    }

    // Decides under the lock whether a call may run. While half-open, exactly one call (the probe) runs;
    // the probe's outcome, or its exception, releases the slot for the next probe.
    // Every admission records the period (Generation) it was admitted in. Only calls whose period is still
    // current change the state, so a call admitted while closed that completes after the circuit opened
    // cannot close, reopen or count against a later period.
    private Admission Admit(Activity? activity)
    {
        Admission admission;
        lock (StateTracker.Lock)
        {
            admission = Decide();
        }

        PolicyTelemetry.RecordCircuitState(activity, admission.State);
        return admission;
    }

    private Admission Decide()
    {
        if (StateTracker.State == CircuitBreakerState.Open)
        {
            var elapsed = Clock.GetUtcNow() - StateTracker.LastFailureTime;
            if (!(elapsed >= ResetTimeout))
            {
                var retryAfter = ResetTimeout - elapsed;
                return new(CircuitBreakerState.Open, Admitted: false, Probe: false,
                    retryAfter > TimeSpan.Zero ? retryAfter : null, StateTracker.Generation);
            }

            TransitionTo(CircuitBreakerState.HalfOpen);
        }

        if (StateTracker.State == CircuitBreakerState.HalfOpen)
        {
            if (StateTracker.ProbeInFlight)
                return new(CircuitBreakerState.HalfOpen, Admitted: false, Probe: false, RetryAfter: null, StateTracker.Generation);

            StateTracker.ProbeInFlight = true;
            return new(CircuitBreakerState.HalfOpen, Admitted: true, Probe: true, RetryAfter: null, StateTracker.Generation);
        }

        return new(CircuitBreakerState.Closed, Admitted: true, Probe: false, RetryAfter: null, StateTracker.Generation);
    }

    // Must be called under the lock.
    private bool IsCurrent(Admission admission) => admission.Generation == StateTracker.Generation;

    // Frees the half-open slot when the probe ends without an outcome that counts
    // (an exception, a null result, an error WithBreakWhen ignores, or a throwing WithBreakWhen predicate).
    private void Release(Admission admission)
    {
        if (!admission.Probe)
            return;

        lock (StateTracker.Lock)
        {
            if (IsCurrent(admission))
                StateTracker.ProbeInFlight = false;
        }
    }

    private void OnSuccess(Admission admission)
    {
        lock (StateTracker.Lock)
        {
            if (!IsCurrent(admission))
                return;

            StateTracker.ConsecutiveFailures = 0;
            if (admission.Probe)
            {
                StateTracker.ProbeInFlight = false;
                TransitionTo(CircuitBreakerState.Closed);
            }
        }
    }

    private void OnFailure(Error error, Admission admission)
    {
        bool counts;
        try
        {
            counts = BreakPredicate is null || BreakPredicate(error);
        }
        catch
        {
            Release(admission);
            throw;
        }

        if (!counts)
        {
            Release(admission);
            return;
        }

        lock (StateTracker.Lock)
        {
            if (!IsCurrent(admission))
                return;

            StateTracker.ConsecutiveFailures++;
            StateTracker.LastFailureTime = Clock.GetUtcNow();

            if (admission.Probe)
            {
                StateTracker.ProbeInFlight = false;
                TransitionTo(CircuitBreakerState.Open);
            }
            else if (StateTracker.ConsecutiveFailures >= FailureThreshold)
            {
                TransitionTo(CircuitBreakerState.Open);
            }
        }
    }

    private readonly record struct Admission(
        CircuitBreakerState State, bool Admitted, bool Probe, TimeSpan? RetryAfter, long Generation);

    private void TransitionTo(CircuitBreakerState newState)
    {
        var previousState = StateTracker.State;
        StateTracker.State = newState;
        StateTracker.Generation++;

        if (newState == CircuitBreakerState.Closed)
            StateTracker.ConsecutiveFailures = 0;

        PolicyTelemetry.RecordStateTransition(previousState, newState);
        OnStateChangeCallback?.Invoke(previousState, newState);
    }
}

/// <summary>
/// Mutable state tracker for a circuit breaker, shared across all executions of a policy instance.
/// Thread safety is ensured via the <see cref="Lock"/> object.
/// </summary>
internal sealed class CircuitBreakerStateTracker
{
    internal readonly Lock Lock = new();
    internal CircuitBreakerState State = CircuitBreakerState.Closed;
    internal int ConsecutiveFailures;
    internal DateTimeOffset? LastFailureTime;
    internal bool ProbeInFlight;
    internal long Generation;
}

/// <summary>
/// Entry point for building circuit breaker policies.
/// </summary>
/// <example>
/// <code>
/// var breaker = CircuitBreaker.WithFailureThreshold(3)
///     .WithResetTimeout(TimeSpan.FromSeconds(60));
/// </code>
/// </example>
public static class CircuitBreaker
{
    /// <summary>
    /// Creates a circuit breaker policy with the specified failure threshold.
    /// The circuit opens after this many consecutive failures.
    /// </summary>
    /// <param name="threshold">The number of consecutive failures before the circuit opens (must be at least 1).</param>
    public static CircuitBreakerPolicy WithFailureThreshold(int threshold)
    {
        if (threshold < 1)
            throw new ArgumentOutOfRangeException(nameof(threshold), "Must be at least 1.");

        return new CircuitBreakerPolicy { FailureThreshold = threshold };
    }
}
