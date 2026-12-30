using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading.RateLimiting;
using DarkPeak.Functional.Extensions;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions.Enums;

namespace DarkPeak.Functional.Tests;

/// <summary>
/// Subscribes to the DarkPeak.Functional meter and activity source and records what they emit.
/// </summary>
internal sealed class TelemetryCapture : IDisposable
{
    private readonly MeterListener _meterListener = new();
    private readonly ActivityListener _activityListener;
    private readonly List<Measurement> _measurements = [];
    private readonly List<DoubleMeasurement> _doubleMeasurements = [];
    private readonly List<Activity> _activities = [];
    private readonly Lock _lock = new();

    public TelemetryCapture()
    {
        _meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == FunctionalTelemetry.MeterName)
                listener.EnableMeasurementEvents(instrument);
        };
        _meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            var tagMap = new Dictionary<string, object?>();
            foreach (var tag in tags)
                tagMap[tag.Key] = tag.Value;

            lock (_lock)
                _measurements.Add(new Measurement(instrument.Name, instrument.Unit, value, tagMap));
        });
        _meterListener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            var tagMap = new Dictionary<string, object?>();
            foreach (var tag in tags)
                tagMap[tag.Key] = tag.Value;

            lock (_lock)
                _doubleMeasurements.Add(new DoubleMeasurement(instrument.Name, instrument.Unit, value, tagMap));
        });
        _meterListener.Start();

        _activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == FunctionalTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (_lock)
                    _activities.Add(activity);
            },
        };
        ActivitySource.AddActivityListener(_activityListener);
    }

    public IReadOnlyList<Measurement> Measurements
    {
        get
        {
            lock (_lock)
                return [.. _measurements];
        }
    }

    public IReadOnlyList<Activity> Activities
    {
        get
        {
            lock (_lock)
                return [.. _activities];
        }
    }

    public IReadOnlyList<Measurement> For(string instrument) =>
        [.. Measurements.Where(measurement => measurement.Instrument == instrument)];

    public IReadOnlyList<DoubleMeasurement> ForDouble(string instrument)
    {
        lock (_lock)
            return [.. _doubleMeasurements.Where(measurement => measurement.Instrument == instrument)];
    }

    public Activity Span(string name) => Activities.Single(activity => activity.OperationName == name);

    public void Dispose()
    {
        _meterListener.Dispose();
        _activityListener.Dispose();
    }
}

internal sealed record Measurement(
    string Instrument, string? Unit, long Value, IReadOnlyDictionary<string, object?> Tags);

internal sealed record DoubleMeasurement(
    string Instrument, string? Unit, double Value, IReadOnlyDictionary<string, object?> Tags);

// Policies share one static meter and activity source, so these tests must not overlap with
// any other test that runs a policy while a listener is subscribed.
[NotInParallel]
public class TelemetryShould
{
    private static Error ServiceDown => new ExternalServiceError { Message = "service down" };

    #region Retry

    [Test]
    public async Task Count_each_retry_with_the_error_type()
    {
        using var capture = new TelemetryCapture();

        Retry.WithMaxAttempts(3).Execute(() => Result.Failure<int, Error>(ServiceDown));

        var retries = capture.For("darkpeak.functional.retry.attempts");
        await Assert.That(retries).Count().IsEqualTo(2);
        await Assert.That(retries[0].Value).IsEqualTo(1);
        await Assert.That(retries[0].Unit).IsEqualTo("{attempt}");
        await Assert.That(retries[0].Tags["error.type"]).IsEqualTo("ExternalServiceError");
    }

    [Test]
    public async Task Record_a_retry_span_with_attempt_count_and_error_after_exhaustion()
    {
        using var capture = new TelemetryCapture();

        await Retry.WithMaxAttempts(3)
            .ExecuteAsync(() => Task.FromResult(Result.Failure<int, Error>(ServiceDown)));

        var span = capture.Span("retry");
        await Assert.That(span.Source.Name).IsEqualTo(FunctionalTelemetry.ActivitySourceName);
        await Assert.That(span.Kind).IsEqualTo(ActivityKind.Internal);
        await Assert.That(span.GetTagItem("darkpeak.functional.retry.max_attempts")).IsEqualTo(3);
        await Assert.That(span.GetTagItem("darkpeak.functional.retry.attempt_count")).IsEqualTo(3);
        await Assert.That(span.Status).IsEqualTo(ActivityStatusCode.Error);
        await Assert.That(span.GetTagItem("error.type")).IsEqualTo("ExternalServiceError");
    }

    [Test]
    public async Task Leave_the_retry_span_unset_when_a_later_attempt_succeeds()
    {
        using var capture = new TelemetryCapture();
        var attempts = 0;

        await Retry.WithMaxAttempts(3).ExecuteAsync(
            _ => Task.FromResult(++attempts < 2
                ? Result.Failure<int, Error>(ServiceDown)
                : Result.Success<int, Error>(1)));

        var span = capture.Span("retry");
        await Assert.That(span.Status).IsEqualTo(ActivityStatusCode.Unset);
        await Assert.That(span.GetTagItem("error.type")).IsNull();
        await Assert.That(span.GetTagItem("darkpeak.functional.retry.attempt_count")).IsEqualTo(2);
        await Assert.That(capture.For("darkpeak.functional.retry.attempts")).Count().IsEqualTo(1);
    }

    #endregion

    #region Circuit breaker

    [Test]
    public async Task Count_circuit_breaker_transitions_with_from_and_to_state()
    {
        using var capture = new TelemetryCapture();

        var breaker = CircuitBreaker.WithFailureThreshold(1).WithResetTimeout(TimeSpan.FromSeconds(60));
        breaker.Execute(() => Result.Failure<int, Error>(ServiceDown));

        var transition = capture.For("darkpeak.functional.circuit_breaker.state_transitions").Single();
        await Assert.That(transition.Value).IsEqualTo(1);
        await Assert.That(transition.Unit).IsEqualTo("{transition}");
        await Assert.That(transition.Tags["darkpeak.functional.circuit_breaker.state.from"]).IsEqualTo("closed");
        await Assert.That(transition.Tags["darkpeak.functional.circuit_breaker.state.to"]).IsEqualTo("open");
    }

    [Test]
    public async Task Record_the_full_circuit_breaker_cycle_as_snake_case_states()
    {
        using var capture = new TelemetryCapture();

        var breaker = CircuitBreaker.WithFailureThreshold(1).WithResetTimeout(TimeSpan.FromMilliseconds(50));
        breaker.Execute(() => Result.Failure<int, Error>(ServiceDown));
        await Task.Delay(200);
        breaker.Execute(() => Result.Success<int, Error>(1));

        var transitions = capture.For("darkpeak.functional.circuit_breaker.state_transitions")
            .Select(measurement => (
                From: (string)measurement.Tags["darkpeak.functional.circuit_breaker.state.from"]!,
                To: (string)measurement.Tags["darkpeak.functional.circuit_breaker.state.to"]!))
            .ToList();

        await Assert.That(transitions).IsEquivalentTo(
            [("closed", "open"), ("open", "half_open"), ("half_open", "closed")], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Record_an_error_span_when_the_circuit_rejects_a_call()
    {
        var breaker = CircuitBreaker.WithFailureThreshold(1).WithResetTimeout(TimeSpan.FromSeconds(60));
        breaker.Execute(() => Result.Failure<int, Error>(ServiceDown));

        using var capture = new TelemetryCapture();
        var result = breaker.Execute(() => Result.Success<int, Error>(1));

        var span = capture.Span("circuit_breaker");
        await Assert.That(result.IsFailure).IsTrue();
        await Assert.That(span.GetTagItem("darkpeak.functional.circuit_breaker.state")).IsEqualTo("open");
        await Assert.That(span.Status).IsEqualTo(ActivityStatusCode.Error);
        await Assert.That(span.GetTagItem("error.type")).IsEqualTo("CircuitBreakerOpenError");
    }

    [Test]
    public async Task Record_the_circuit_state_on_a_successful_call()
    {
        using var capture = new TelemetryCapture();

        await CircuitBreaker.WithFailureThreshold(3)
            .ExecuteAsync(() => Task.FromResult(Result.Success<int, Error>(1)));

        var span = capture.Span("circuit_breaker");
        await Assert.That(span.GetTagItem("darkpeak.functional.circuit_breaker.state")).IsEqualTo("closed");
        await Assert.That(span.Status).IsEqualTo(ActivityStatusCode.Unset);
    }

    #endregion

    #region Bulkhead

    [Test]
    public async Task Count_bulkhead_rejections_and_record_an_error_span()
    {
        using var capture = new TelemetryCapture();
        var bulkhead = Bulkhead.WithMaxConcurrency(1).WithMaxQueueSize(0);

        var started = new SemaphoreSlim(0, 1);
        var release = new TaskCompletionSource();
        var first = bulkhead.ExecuteAsync<int>(async _ =>
        {
            started.Release();
            await release.Task;
            return Result.Success<int, Error>(1);
        });
        await started.WaitAsync();

        await bulkhead.ExecuteAsync<int>(_ => Task.FromResult(Result.Success<int, Error>(2)));

        release.SetResult();
        await first;

        var rejection = capture.For("darkpeak.functional.bulkhead.rejections").Single();
        await Assert.That(rejection.Value).IsEqualTo(1);
        await Assert.That(rejection.Unit).IsEqualTo("{rejection}");

        var spans = capture.Activities.Where(activity => activity.OperationName == "bulkhead").ToList();
        await Assert.That(spans).Count().IsEqualTo(2);
        await Assert.That(spans.Count(span => span.Status == ActivityStatusCode.Error)).IsEqualTo(1);
        await Assert.That(spans.Single(span => span.Status == ActivityStatusCode.Error).GetTagItem("error.type"))
            .IsEqualTo("BulkheadRejectedError");
    }

    [Test]
    public async Task Not_count_a_bulkhead_call_cancelled_while_queued_as_a_rejection()
    {
        using var capture = new TelemetryCapture();
        var bulkhead = Bulkhead.WithMaxConcurrency(1).WithMaxQueueSize(1);

        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var first = bulkhead.ExecuteAsync<int>(async _ =>
        {
            started.SetResult();
            await release.Task;
            return 1;
        });
        await started.Task;

        using var cts = new CancellationTokenSource();
        var queued = bulkhead.ExecuteAsync<int>(_ => Task.FromResult(2), cts.Token);
        await cts.CancelAsync();

        await Assert.That(async () => await queued).Throws<OperationCanceledException>();
        release.SetResult();
        await first;

        await Assert.That(capture.For("darkpeak.functional.bulkhead.rejections")).IsEmpty();
        var spans = capture.Activities.Where(activity => activity.OperationName == "bulkhead").ToList();
        await Assert.That(spans).Count().IsEqualTo(2);
        await Assert.That(spans.Any(span => span.Status == ActivityStatusCode.Error)).IsFalse();
    }

    #endregion

    #region Timeout

    [Test]
    public async Task Count_timeouts_and_record_an_error_span()
    {
        using var capture = new TelemetryCapture();

        var result = await TimeoutPolicy.Create()
            .WithTimeout(TimeSpan.FromMilliseconds(20))
            .ExecuteAsync<int>(async ct =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return Result.Success<int, Error>(1);
            });

        var expiration = capture.For("darkpeak.functional.timeout.expirations").Single();
        var span = capture.Span("timeout");
        await Assert.That(result.IsFailure).IsTrue();
        await Assert.That(expiration.Value).IsEqualTo(1);
        await Assert.That(expiration.Unit).IsEqualTo("{timeout}");
        await Assert.That(span.Status).IsEqualTo(ActivityStatusCode.Error);
        await Assert.That(span.GetTagItem("error.type")).IsEqualTo("TimeoutError");
    }

    [Test]
    public async Task Not_count_a_timeout_when_the_operation_completes_in_time()
    {
        using var capture = new TelemetryCapture();

        await TimeoutPolicy.Create().WithTimeout(TimeSpan.FromSeconds(5))
            .ExecuteAsync<int>(_ => Task.FromResult(Result.Success<int, Error>(1)));

        await Assert.That(capture.For("darkpeak.functional.timeout.expirations")).IsEmpty();
        await Assert.That(capture.Span("timeout").Status).IsEqualTo(ActivityStatusCode.Unset);
    }

    #endregion

    #region Rate limiting

    [Test]
    public async Task Record_admission_separately_from_the_operation_result()
    {
        using var capture = new TelemetryCapture();
        using var policy = RateLimit.WithSlidingWindow(1, TimeSpan.FromMinutes(5), 3).Build();
        policy.Execute(() => Result.Failure<int, Error>(ServiceDown));
        await policy.ExecuteAsync(_ => Task.FromResult(Result.Success<int, Error>(1)));

        var attempts = capture.For("darkpeak.functional.rate_limit.acquisitions");
        await Assert.That(attempts).Count().IsEqualTo(2);
        await Assert.That(attempts[0].Unit).IsEqualTo("{attempt}");
        await Assert.That(attempts[0].Tags["darkpeak.functional.rate_limit.outcome"]).IsEqualTo("acquired");
        await Assert.That(attempts[1].Tags["darkpeak.functional.rate_limit.outcome"]).IsEqualTo("rejected");
        await Assert.That(attempts[1].Tags["darkpeak.functional.rate_limit.strategy"]).IsEqualTo("sliding_window");
        await Assert.That(attempts[1].Tags.Count).IsEqualTo(2);
        await Assert.That(capture.ForDouble("darkpeak.functional.rate_limit.queue.duration")).IsEmpty();
        await Assert.That(capture.Activities[0].GetTagItem("error.type")).IsEqualTo("ExternalServiceError");
        await Assert.That(capture.Activities[1].Status).IsEqualTo(ActivityStatusCode.Error);
        await Assert.That(capture.Activities[1].GetTagItem("error.type")).IsEqualTo("RateLimitError");
    }

    [Test]
    [Arguments("acquired")]
    [Arguments("queue_timeout")]
    [Arguments("disposed")]
    [Arguments("cancelled")]
    public async Task Measure_pending_waits_once_without_including_operation_time(string outcome)
    {
        using var capture = new TelemetryCapture();
        var clock = new FakeTimeProvider();
        using var source = new CancellationTokenSource();
        using var limiter = new ConcurrencyLimiter(new ConcurrencyLimiterOptions { PermitLimit = 1, QueueLimit = 1 });
        using var held = limiter.AttemptAcquire();
        using var policy = new RateLimitPolicy(limiter, "fixed_window",
            TimeSpan.FromSeconds(outcome == "queue_timeout" ? 2 : 10), null, clock);
        var waiting = policy.ExecuteAsync(_ =>
        {
            clock.Advance(TimeSpan.FromSeconds(20));
            return Task.FromResult(Result.Success<int, Error>(1));
        }, source.Token);

        clock.Advance(TimeSpan.FromSeconds(2));
        var safety = TimeSpan.FromSeconds(5);
        switch (outcome)
        {
            case "disposed":
                policy.Dispose();
                await Assert.That(() => waiting.WaitAsync(safety)).Throws<ObjectDisposedException>();
                break;
            case "cancelled":
                source.Cancel();
                await Assert.That(() => waiting.WaitAsync(safety)).Throws<OperationCanceledException>();
                break;
            case "acquired":
                held.Dispose();
                await Assert.That((await waiting.WaitAsync(safety)).IsSuccess).IsTrue();
                break;
            case "queue_timeout":
                await Assert.That((await waiting.WaitAsync(safety)).IsFailure).IsTrue();
                break;
        }

        var duration = capture.ForDouble("darkpeak.functional.rate_limit.queue.duration").Single();
        await Assert.That(duration.Unit).IsEqualTo("s");
        await Assert.That(duration.Value).IsEqualTo(2d);
        const string outcomeTag = "darkpeak.functional.rate_limit.outcome";
        await Assert.That(duration.Tags[outcomeTag]).IsEqualTo(outcome);
        await Assert.That(capture.For("darkpeak.functional.rate_limit.acquisitions").Single().Tags[outcomeTag]).IsEqualTo(outcome);
        var span = capture.Span("rate_limit");
        await Assert.That(span.GetTagItem(outcomeTag)).IsEqualTo(outcome);
        await Assert.That(span.Status).IsEqualTo(outcome == "queue_timeout" ? ActivityStatusCode.Error : ActivityStatusCode.Unset);
    }

    [Test]
    public async Task Place_the_rate_limit_between_the_attempt_timeout_and_breaker()
    {
        using var capture = new TelemetryCapture();
        using var quota = RateLimit.WithTokenBucket(1, 1, TimeSpan.FromMinutes(1)).Build();
        var policy = ResiliencePolicy.Create<Error>()
            .WithCircuitBreaker(b => b.WithFailureThreshold(2))
            .WithRetry(r => r.WithTimeout(TimeSpan.FromSeconds(5)))
            .WithRateLimit(quota)
            .Build();

        await policy.ExecuteAsync<int>(_ => Task.FromResult(Result.Success<int, Error>(1)));

        var span = capture.Span("rate_limit");
        await Assert.That(capture.Span("circuit_breaker").Parent).IsSameReferenceAs(span);
        await Assert.That(span.Parent).IsSameReferenceAs(capture.Span("timeout"));
        await Assert.That(span.GetTagItem("darkpeak.functional.rate_limit.strategy")).IsEqualTo("token_bucket");
    }

    #endregion

    #region Composite policy

    [Test]
    public async Task Nest_the_composed_policy_spans_from_timeout_to_bulkhead()
    {
        using var capture = new TelemetryCapture();

        var policy = ResiliencePolicy.Create<Error>()
            .WithTimeout(TimeSpan.FromSeconds(5))
            .WithRetry(r => r.WithMaxAttempts(2).WithTimeout(TimeSpan.FromSeconds(1)))
            .WithCircuitBreaker(c => c.WithFailureThreshold(5))
            .WithBulkhead(b => b.WithMaxConcurrency(1))
            .Build();

        await policy.ExecuteAsync<int>(_ => Task.FromResult(Result.Success<int, Error>(1)));

        var bulkhead = capture.Span("bulkhead");
        var circuitBreaker = bulkhead.Parent!;
        var perAttemptTimeout = circuitBreaker.Parent!;
        var retry = perAttemptTimeout.Parent!;
        var overallTimeout = retry.Parent!;

        await Assert.That(circuitBreaker.OperationName).IsEqualTo("circuit_breaker");
        await Assert.That(perAttemptTimeout.OperationName).IsEqualTo("timeout");
        await Assert.That(retry.OperationName).IsEqualTo("retry");
        await Assert.That(overallTimeout.OperationName).IsEqualTo("timeout");
        await Assert.That(overallTimeout.Parent?.Source.Name).IsNotEqualTo(FunctionalTelemetry.ActivitySourceName);
    }

    #endregion

    #region Recording errors on activities

    [Test]
    public async Task RecordError_sets_error_status_and_the_error_type_name()
    {
        using var source = new ActivitySource("DarkPeak.Functional.Tests");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == source.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        using var activity = source.StartActivity("operation")!;

        var returned = activity.RecordError(new NotFoundError { Message = "User 42 not found" });

        await Assert.That(returned).IsSameReferenceAs(activity);
        await Assert.That(activity.Status).IsEqualTo(ActivityStatusCode.Error);
        await Assert.That(activity.GetTagItem("error.type")).IsEqualTo("NotFoundError");
        await Assert.That(activity.StatusDescription).IsNull();
    }

    [Test]
    public async Task RecordError_is_a_no_op_without_an_activity()
    {
        Activity? activity = null;

        await Assert.That(activity.RecordError(new NotFoundError { Message = "missing" })).IsNull();
    }

    [Test]
    public async Task RecordFailure_records_a_failed_result_on_the_current_activity()
    {
        using var source = new ActivitySource("DarkPeak.Functional.Tests");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == source.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        using var failed = source.StartActivity("failed")!;

        var failure = Result.Failure<int, Error>(new ConflictError { Message = "duplicate" });
        var returned = await Task.FromResult(failure).RecordFailure();

        await Assert.That(returned).IsSameReferenceAs(failure);
        await Assert.That(failed.Status).IsEqualTo(ActivityStatusCode.Error);
        await Assert.That(failed.GetTagItem("error.type")).IsEqualTo("ConflictError");
    }

    [Test]
    public async Task RecordFailure_leaves_a_successful_result_untouched()
    {
        using var source = new ActivitySource("DarkPeak.Functional.Tests");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == source.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        using var activity = source.StartActivity("operation")!;

        Result.Success<int, Error>(1).RecordFailure(activity);

        await Assert.That(activity.Status).IsEqualTo(ActivityStatusCode.Unset);
        await Assert.That(activity.GetTagItem("error.type")).IsNull();
    }

    [Test]
    public async Task RecordFailure_does_nothing_when_there_is_no_current_activity()
    {
        Activity.Current = null;

        var result = Result.Failure<int, Error>(ServiceDown).RecordFailure();

        await Assert.That(result.IsFailure).IsTrue();
    }

    #endregion
}
