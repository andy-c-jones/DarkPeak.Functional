using Microsoft.Extensions.Logging;
using TUnit.Assertions.Enums;

namespace DarkPeak.Functional.Logging.Tests;

public class PolicyLoggingExtensionsShould
{
    private static Error ServiceDown => new ExternalServiceError { Message = "service down" };

    [Test]
    public async Task Log_rate_denials_between_the_users_callbacks_without_replacing_them()
    {
        var logger = new TestLogger();
        var counts = new List<int>();
        using var policy = RateLimit.WithTokenBucket(1, 1, TimeSpan.FromSeconds(30))
            .OnRejected(() => counts.Add(logger.Entries.Count))
            .WithLogging(logger)
            .OnRejected(_ => counts.Add(logger.Entries.Count))
            .Build();

        policy.Execute(() => Result.Success<int, Error>(1));
        await policy.ExecuteAsync(_ => Task.FromResult(Result.Success<int, Error>(2)));

        await Assert.That(counts).IsEquivalentTo([0, 1], CollectionOrdering.Matching);
        var entry = logger.Entries.Single();
        await Assert.That(entry.Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(entry.EventId.Id).IsEqualTo(10);
        await Assert.That(entry.EventId.Name).IsEqualTo("RateLimitRejected");
        await Assert.That(entry.Properties["ErrorCode"]).IsEqualTo("RATE_LIMITED");
        await Assert.That(entry.Properties["RetryAfterMs"]).IsEqualTo(30000d);
    }

    #region Retry

    [Test]
    public async Task Log_each_retry_with_attempt_delay_and_error()
    {
        var logger = new TestLogger();

        Retry.WithMaxAttempts(3)
            .WithBackoff(Backoff.Constant(TimeSpan.FromMilliseconds(2)))
            .WithLogging(logger)
            .Execute(() => Result.Failure<int, Error>(ServiceDown));

        await Assert.That(logger.Entries).Count().IsEqualTo(2);

        var entry = logger.Entries[0];
        await Assert.That(entry.Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(entry.EventId.Id).IsEqualTo(1);
        await Assert.That(entry.EventId.Name).IsEqualTo("RetryAttemptFailed");
        await Assert.That(entry.Message).IsEqualTo(
            "Attempt 1 failed with ExternalServiceError: service down. Retrying in 2 ms");
        await Assert.That(entry.Properties["Attempt"]).IsEqualTo(1);
        await Assert.That(entry.Properties["DelayMs"]).IsEqualTo(2.0);
        await Assert.That(entry.Properties["ErrorType"]).IsEqualTo("ExternalServiceError");
        await Assert.That(entry.Properties["ErrorMessage"]).IsEqualTo("service down");
        await Assert.That(logger.Entries[1].Properties["Attempt"]).IsEqualTo(2);
    }

    [Test]
    public async Task Not_log_a_retry_when_the_first_attempt_succeeds()
    {
        var logger = new TestLogger();

        Retry.WithMaxAttempts(3)
            .WithLogging(logger)
            .Execute(() => Result.Success<int, Error>(1));

        await Assert.That(logger.Entries).IsEmpty();
    }

    [Test]
    public async Task Keep_a_users_own_retry_callback_when_logging_is_added()
    {
        var logger = new TestLogger();
        var attempts = new List<int>();

        await Retry.WithMaxAttempts(2)
            .OnRetry((attempt, _) => attempts.Add(attempt))
            .WithLogging(logger)
            .ExecuteAsync(() => Task.FromResult(Result.Failure<int, Error>(ServiceDown)));

        await Assert.That(attempts).IsEquivalentTo([1]);
        await Assert.That(logger.Entries).Count().IsEqualTo(1);
    }

    [Test]
    public async Task Keep_a_users_own_retry_callback_when_logging_is_added_before_it()
    {
        var logger = new TestLogger();
        var attempts = new List<int>();

        await Retry.WithMaxAttempts(2)
            .WithLogging(logger)
            .OnRetry((attempt, _) => attempts.Add(attempt))
            .ExecuteAsync(() => Task.FromResult(Result.Failure<int, Error>(ServiceDown)));

        await Assert.That(attempts).IsEquivalentTo([1]);
        await Assert.That(logger.Entries).Count().IsEqualTo(1);
    }

    #endregion

    #region Circuit breaker

    [Test]
    public async Task Log_a_warning_when_the_circuit_opens()
    {
        var logger = new TestLogger();

        var breaker = CircuitBreaker.WithFailureThreshold(1)
            .WithResetTimeout(TimeSpan.FromSeconds(60))
            .WithLogging(logger);

        breaker.Execute(() => Result.Failure<int, Error>(ServiceDown));

        var entry = logger.Entries.Single();
        await Assert.That(entry.Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(entry.EventId.Id).IsEqualTo(2);
        await Assert.That(entry.EventId.Name).IsEqualTo("CircuitBreakerStateChanged");
        await Assert.That(entry.Message).IsEqualTo("Circuit breaker state changed from Closed to Open");
        await Assert.That(entry.Properties["PreviousState"]).IsEqualTo(CircuitBreakerState.Closed);
        await Assert.That(entry.Properties["NewState"]).IsEqualTo(CircuitBreakerState.Open);
    }

    [Test]
    public async Task Log_the_full_circuit_cycle_with_information_for_recovery()
    {
        var logger = new TestLogger();
        var userTransitions = new List<CircuitBreakerState>();

        var breaker = CircuitBreaker.WithFailureThreshold(1)
            .WithResetTimeout(TimeSpan.FromMilliseconds(50))
            .WithLogging(logger)
            .OnStateChange((_, to) => userTransitions.Add(to));

        breaker.Execute(() => Result.Failure<int, Error>(ServiceDown));
        await Task.Delay(200);
        breaker.Execute(() => Result.Success<int, Error>(1));

        await Assert.That(logger.Entries.Select(entry => entry.Level)).IsEquivalentTo(
            [LogLevel.Warning, LogLevel.Information, LogLevel.Information], CollectionOrdering.Matching);
        await Assert.That(logger.Entries.Select(entry => entry.Message)).IsEquivalentTo(
        [
            "Circuit breaker state changed from Closed to Open",
            "Circuit breaker state changed from Open to HalfOpen",
            "Circuit breaker state changed from HalfOpen to Closed",
        ], CollectionOrdering.Matching);
        await Assert.That(userTransitions).IsEquivalentTo(
            [CircuitBreakerState.Open, CircuitBreakerState.HalfOpen, CircuitBreakerState.Closed],
            CollectionOrdering.Matching);
    }

    #endregion

    #region Bulkhead

    [Test]
    public async Task Log_a_bulkhead_rejection_with_its_limits()
    {
        var logger = new TestLogger();
        var rejections = 0;

        var bulkhead = Bulkhead.WithMaxConcurrency(1)
            .WithMaxQueueSize(0)
            .OnRejected(() => rejections++)
            .WithLogging(logger);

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

        var entry = logger.Entries.Single();
        await Assert.That(rejections).IsEqualTo(1);
        await Assert.That(entry.Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(entry.EventId.Id).IsEqualTo(3);
        await Assert.That(entry.EventId.Name).IsEqualTo("BulkheadRejected");
        await Assert.That(entry.Message).IsEqualTo(
            "Bulkhead rejected a request (max concurrency 1, max queue size 0)");
    }

    [Test]
    public async Task Not_log_a_bulkhead_call_cancelled_while_queued()
    {
        var logger = new TestLogger();
        var bulkhead = Bulkhead.WithMaxConcurrency(1)
            .WithMaxQueueSize(1)
            .WithLogging(logger);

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

        await Assert.That(logger.Entries).IsEmpty();
    }

    #endregion

    #region Resilience policy builder

    [Test]
    public async Task Log_through_the_composed_resilience_policy_builders()
    {
        var logger = new TestLogger();

        var policy = ResiliencePolicy.Create<Error>()
            .WithRetry(r => r.WithMaxAttempts(2).WithLogging(logger))
            .WithCircuitBreaker(c => c.WithFailureThreshold(2).WithLogging(logger))
            .WithBulkhead(b => b.WithMaxConcurrency(1).WithLogging(logger))
            .Build();

        await policy.ExecuteAsync<int>(_ => Task.FromResult(Result.Failure<int, Error>(ServiceDown)));

        await Assert.That(logger.Entries.Select(entry => entry.EventId.Name!)).IsEquivalentTo(
            ["RetryAttemptFailed", "CircuitBreakerStateChanged"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Log_a_bulkhead_rejection_through_the_composed_policy_builder()
    {
        var logger = new TestLogger();

        var policy = ResiliencePolicy.Create<Error>()
            .WithBulkhead(b => b.WithMaxConcurrency(1).WithMaxQueueSize(0).WithLogging(logger))
            .Build();

        var started = new SemaphoreSlim(0, 1);
        var release = new TaskCompletionSource();

        var first = policy.ExecuteAsync<int>(async _ =>
        {
            started.Release();
            await release.Task;
            return Result.Success<int, Error>(1);
        });
        await started.WaitAsync();

        await policy.ExecuteAsync<int>(_ => Task.FromResult(Result.Success<int, Error>(2)));

        release.SetResult();
        await first;

        await Assert.That(logger.Entries.Single().EventId.Name).IsEqualTo("BulkheadRejected");
    }

    #endregion

    #region Argument validation

    [Test]
    public async Task Throw_for_a_null_logger()
    {
        await Assert.That(() => Retry.WithMaxAttempts(2).WithLogging(null!))
            .Throws<ArgumentNullException>();
        await Assert.That(() => CircuitBreaker.WithFailureThreshold(2).WithLogging(null!))
            .Throws<ArgumentNullException>();
        await Assert.That(() => Bulkhead.WithMaxConcurrency(2).WithLogging(null!))
            .Throws<ArgumentNullException>();
    }

    #endregion
}
