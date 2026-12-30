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
    private static ActivitySource Source => TelemetryHub.Source;

    private static readonly Counter<long> RetryAttempts = TelemetryHub.Meter.CreateCounter<long>(
        "darkpeak.functional.retry.attempts",
        unit: "{attempt}",
        description: "Number of retries started after a failed attempt.");

    private static readonly Counter<long> StateTransitions = TelemetryHub.Meter.CreateCounter<long>(
        "darkpeak.functional.circuit_breaker.state_transitions",
        unit: "{transition}",
        description: "Number of circuit breaker state transitions.");

    private static readonly Counter<long> BulkheadRejections = TelemetryHub.Meter.CreateCounter<long>(
        "darkpeak.functional.bulkhead.rejections",
        unit: "{rejection}",
        description: "Number of requests rejected because the bulkhead was full.");

    private static readonly Counter<long> TimeoutExpirations = TelemetryHub.Meter.CreateCounter<long>(
        "darkpeak.functional.timeout.expirations",
        unit: "{timeout}",
        description: "Number of operations that exceeded their timeout.");

    private static readonly Counter<long> RateAcquisitions = TelemetryHub.Meter.CreateCounter<long>(
        "darkpeak.functional.rate_limit.acquisitions", unit: "{attempt}",
        description: "Number of rate limit acquisition attempts, by outcome.");

    private static readonly Histogram<double> RateQueueDuration = TelemetryHub.Meter.CreateHistogram<double>(
        "darkpeak.functional.rate_limit.queue.duration", unit: "s",
        description: "Time spent waiting for a rate limit permit.",
        advice: new InstrumentAdvice<double>
        {
            HistogramBucketBoundaries = [0.001, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10],
        });

    private const string RateStrategyTag = "darkpeak.functional.rate_limit.strategy";
    private const string RateOutcomeTag = "darkpeak.functional.rate_limit.outcome";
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

    internal static Activity? StartRateLimit() => Source.StartActivity("rate_limit");

    internal static long? StartRateQueue(TimeProvider clock) =>
        RateQueueDuration.Enabled ? clock.GetTimestamp() : null;

    internal static void RecordRateAcquisition(Activity? activity, string strategy, string outcome,
        TimeProvider clock, long? queuedAt)
    {
        activity?.SetTag(RateStrategyTag, strategy).SetTag(RateOutcomeTag, outcome);
        if (RateAcquisitions.Enabled)
            RateAcquisitions.Add(1, new KeyValuePair<string, object?>(RateStrategyTag, strategy),
                new KeyValuePair<string, object?>(RateOutcomeTag, outcome));

        if (queuedAt is { } start && RateQueueDuration.Enabled)
            RateQueueDuration.Record(clock.GetElapsedTime(start).TotalSeconds,
                new KeyValuePair<string, object?>(RateStrategyTag, strategy),
                new KeyValuePair<string, object?>(RateOutcomeTag, outcome));
    }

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
