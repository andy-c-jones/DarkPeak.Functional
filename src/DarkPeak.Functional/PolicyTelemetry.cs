using System.Diagnostics;
using System.Diagnostics.Metrics;
using DarkPeak.Functional.Extensions;

namespace DarkPeak.Functional;

/// <summary>
/// The metrics and spans emitted by the resilience policies. Everything is guarded so that nothing is
/// computed or allocated while no listener is subscribed.
/// </summary>
internal static class PolicyTelemetry
{
    private static readonly string? Version = typeof(PolicyTelemetry).Assembly.GetName().Version?.ToString();

    private static readonly ActivitySource Source = new(FunctionalTelemetry.ActivitySourceName, Version);
    private static readonly Meter Meter = new(FunctionalTelemetry.MeterName, Version);

    private static readonly Counter<long> RetryAttempts = Meter.CreateCounter<long>(
        "darkpeak.functional.retry.attempts",
        unit: "{attempt}",
        description: "Number of retries started after a failed attempt.");

    private static readonly Counter<long> StateTransitions = Meter.CreateCounter<long>(
        "darkpeak.functional.circuit_breaker.state_transitions",
        unit: "{transition}",
        description: "Number of circuit breaker state transitions.");

    private static readonly Counter<long> BulkheadRejections = Meter.CreateCounter<long>(
        "darkpeak.functional.bulkhead.rejections",
        unit: "{rejection}",
        description: "Number of requests rejected because the bulkhead was full.");

    private static readonly Counter<long> TimeoutExpirations = Meter.CreateCounter<long>(
        "darkpeak.functional.timeout.expirations",
        unit: "{timeout}",
        description: "Number of operations that exceeded their timeout.");

    private const string MaxAttemptsTag = "darkpeak.functional.retry.max_attempts";
    private const string AttemptCountTag = "darkpeak.functional.retry.attempt_count";
    private const string CircuitStateTag = "darkpeak.functional.circuit_breaker.state";
    private const string FromStateTag = "darkpeak.functional.circuit_breaker.state.from";
    private const string ToStateTag = "darkpeak.functional.circuit_breaker.state.to";

    internal static Activity? StartRetry(int maxAttempts)
    {
        var activity = Source.StartActivity("retry");
        activity?.SetTag(MaxAttemptsTag, maxAttempts);
        return activity;
    }

    internal static Activity? StartCircuitBreaker() => Source.StartActivity("circuit_breaker");

    internal static Activity? StartTimeout() => Source.StartActivity("timeout");

    internal static Activity? StartBulkhead() => Source.StartActivity("bulkhead");

    internal static void RecordCircuitState(Activity? activity, CircuitBreakerState state) =>
        activity?.SetTag(CircuitStateTag, StateName(state));

    internal static void RecordRetry(Error error)
    {
        if (RetryAttempts.Enabled)
            RetryAttempts.Add(1, new KeyValuePair<string, object?>(ActivityExtensions.ErrorTypeTag, error.GetType().Name));
    }

    internal static void RecordStateTransition(CircuitBreakerState from, CircuitBreakerState to)
    {
        if (StateTransitions.Enabled)
        {
            StateTransitions.Add(
                1,
                new KeyValuePair<string, object?>(FromStateTag, StateName(from)),
                new KeyValuePair<string, object?>(ToStateTag, StateName(to)));
        }
    }

    internal static void RecordBulkheadRejection()
    {
        if (BulkheadRejections.Enabled)
            BulkheadRejections.Add(1);
    }

    internal static void RecordTimeout()
    {
        if (TimeoutExpirations.Enabled)
            TimeoutExpirations.Add(1);
    }

    internal static Result<T, TError> Complete<T, TError>(Activity? activity, Result<T, TError> result)
        where TError : Error
    {
        if (activity is not null && result is Failure<T, TError>(var error))
            activity.RecordError(error);

        return result;
    }

    internal static Result<T, TError> CompleteRetry<T, TError>(
        Activity? activity, Result<T, TError> result, int attemptCount)
        where TError : Error
    {
        activity?.SetTag(AttemptCountTag, attemptCount);
        return Complete(activity, result);
    }

    private static string StateName(CircuitBreakerState state) => state switch
    {
        CircuitBreakerState.Closed => "closed",
        CircuitBreakerState.Open => "open",
        CircuitBreakerState.HalfOpen => "half_open",
        _ => "unknown",
    };
}
