using DarkPeak.Functional;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions.Enums;

namespace DarkPeak.Functional.Tests;

public class CircuitBreakerShould
{
    #region Execute (sync)

    [Test]
    public async Task Execute_returns_success_when_circuit_is_closed()
    {
        var breaker = CircuitBreaker.WithFailureThreshold(3);

        var result = breaker.Execute(() => Result.Success<int, Error>(42));

        await Assert.That(result.IsSuccess).IsTrue();
        await Assert.That(result.GetValueOrThrow()).IsEqualTo(42);
    }

    [Test]
    public async Task Execute_returns_failure_and_counts_toward_threshold()
    {
        var breaker = CircuitBreaker.WithFailureThreshold(3);

        var result = breaker.Execute(
            () => Result.Failure<int, Error>(new ExternalServiceError { Message = "fail" }));

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<ExternalServiceError>();
    }

    [Test]
    public async Task Execute_opens_circuit_after_failure_threshold()
    {
        var breaker = CircuitBreaker.WithFailureThreshold(3)
            .WithResetTimeout(TimeSpan.FromSeconds(60));

        for (var i = 0; i < 3; i++)
        {
            breaker.Execute(
                () => Result.Failure<int, Error>(new ExternalServiceError { Message = $"fail {i}" }));
        }

        var result = breaker.Execute(() => Result.Success<int, Error>(42));

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<CircuitBreakerOpenError>();
    }

    [Test]
    public async Task Execute_resets_failure_count_on_success()
    {
        var breaker = CircuitBreaker.WithFailureThreshold(3);

        breaker.Execute(() => Result.Failure<int, Error>(new ExternalServiceError { Message = "fail 1" }));
        breaker.Execute(() => Result.Failure<int, Error>(new ExternalServiceError { Message = "fail 2" }));
        breaker.Execute(() => Result.Success<int, Error>(42));

        // Should not be open because success reset the counter
        var result = breaker.Execute(() => Result.Success<int, Error>(99));
        await Assert.That(result.IsSuccess).IsTrue();
        await Assert.That(result.GetValueOrThrow()).IsEqualTo(99);
    }

    [Test]
    public async Task Execute_respects_break_predicate()
    {
        var breaker = CircuitBreaker.WithFailureThreshold(2)
            .WithResetTimeout(TimeSpan.FromSeconds(60))
            .WithBreakWhen(error => error is ExternalServiceError);

        // These failures don't match the predicate — should not trip
        for (var i = 0; i < 5; i++)
        {
            breaker.Execute(
                () => Result.Failure<int, Error>(new NotFoundError { Message = "not found" }));
        }

        var result = breaker.Execute(() => Result.Success<int, Error>(42));
        await Assert.That(result.IsSuccess).IsTrue();
    }

    [Test]
    public async Task Execute_trips_only_on_matching_predicate_errors()
    {
        var breaker = CircuitBreaker.WithFailureThreshold(2)
            .WithResetTimeout(TimeSpan.FromSeconds(60))
            .WithBreakWhen(error => error is ExternalServiceError);

        breaker.Execute(() => Result.Failure<int, Error>(new ExternalServiceError { Message = "fail 1" }));
        breaker.Execute(() => Result.Failure<int, Error>(new ExternalServiceError { Message = "fail 2" }));

        var result = breaker.Execute(() => Result.Success<int, Error>(42));
        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<CircuitBreakerOpenError>();
    }

    #endregion

    #region ExecuteAsync

    [Test]
    public async Task ExecuteAsync_returns_success_when_circuit_is_closed()
    {
        var breaker = CircuitBreaker.WithFailureThreshold(3);

        var result = await breaker.ExecuteAsync(
            () => Task.FromResult(Result.Success<int, Error>(42)));

        await Assert.That(result.IsSuccess).IsTrue();
        await Assert.That(result.GetValueOrThrow()).IsEqualTo(42);
    }

    [Test]
    public async Task ExecuteAsync_opens_circuit_after_failure_threshold()
    {
        var breaker = CircuitBreaker.WithFailureThreshold(2)
            .WithResetTimeout(TimeSpan.FromSeconds(60));

        for (var i = 0; i < 2; i++)
        {
            await breaker.ExecuteAsync(
                () => Task.FromResult(Result.Failure<int, Error>(
                    new ExternalServiceError { Message = $"fail {i}" })));
        }

        var result = await breaker.ExecuteAsync(
            () => Task.FromResult(Result.Success<int, Error>(42)));

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<CircuitBreakerOpenError>();
    }

    [Test]
    public async Task ExecuteAsync_resets_failure_count_on_success()
    {
        var breaker = CircuitBreaker.WithFailureThreshold(3);

        await breaker.ExecuteAsync(
            () => Task.FromResult(Result.Failure<int, Error>(
                new ExternalServiceError { Message = "fail" })));
        await breaker.ExecuteAsync(
            () => Task.FromResult(Result.Success<int, Error>(42)));

        // Counter should be reset — two more failures should not trip
        await breaker.ExecuteAsync(
            () => Task.FromResult(Result.Failure<int, Error>(
                new ExternalServiceError { Message = "fail" })));
        await breaker.ExecuteAsync(
            () => Task.FromResult(Result.Failure<int, Error>(
                new ExternalServiceError { Message = "fail" })));

        var result = await breaker.ExecuteAsync(
            () => Task.FromResult(Result.Success<int, Error>(99)));
        await Assert.That(result.IsSuccess).IsTrue();
    }

    #endregion

    #region State Transitions

    [Test]
    public async Task Circuit_transitions_to_half_open_after_reset_timeout()
    {
        var breaker = CircuitBreaker.WithFailureThreshold(1)
            .WithResetTimeout(TimeSpan.FromMilliseconds(200));

        breaker.Execute(() => Result.Failure<int, Error>(
            new ExternalServiceError { Message = "fail" }));

        // Circuit should be open
        var openResult = breaker.Execute(() => Result.Success<int, Error>(42));
        await Assert.That(openResult.IsFailure).IsTrue();

        // Wait for reset timeout
        await Task.Delay(500);

        // Circuit should be half-open — allow one request through
        var halfOpenResult = breaker.Execute(() => Result.Success<int, Error>(42));
        await Assert.That(halfOpenResult.IsSuccess).IsTrue();
        await Assert.That(halfOpenResult.GetValueOrThrow()).IsEqualTo(42);
    }

    [Test]
    public async Task Circuit_closes_on_success_in_half_open()
    {
        var breaker = CircuitBreaker.WithFailureThreshold(1)
            .WithResetTimeout(TimeSpan.FromMilliseconds(200));

        breaker.Execute(() => Result.Failure<int, Error>(
            new ExternalServiceError { Message = "fail" }));
        await Task.Delay(500);

        // Half-open: success should close
        breaker.Execute(() => Result.Success<int, Error>(42));

        // Should now be closed — multiple successes should work
        var result1 = breaker.Execute(() => Result.Success<int, Error>(1));
        var result2 = breaker.Execute(() => Result.Success<int, Error>(2));
        await Assert.That(result1.IsSuccess).IsTrue();
        await Assert.That(result2.IsSuccess).IsTrue();
    }

    [Test]
    public async Task Circuit_reopens_on_failure_in_half_open()
    {
        var breaker = CircuitBreaker.WithFailureThreshold(1)
            .WithResetTimeout(TimeSpan.FromMilliseconds(200));

        breaker.Execute(() => Result.Failure<int, Error>(
            new ExternalServiceError { Message = "fail" }));
        await Task.Delay(500);

        // Half-open: failure should reopen
        breaker.Execute(() => Result.Failure<int, Error>(
            new ExternalServiceError { Message = "fail again" }));

        // Should be open again
        var result = breaker.Execute(() => Result.Success<int, Error>(42));
        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<CircuitBreakerOpenError>();
    }

    private static (CircuitBreakerPolicy Breaker, FakeTimeProvider Clock) OpenBreaker(
        Func<Error, bool>? breakWhen = null)
    {
        var clock = new FakeTimeProvider();
        var breaker = CircuitBreaker.WithFailureThreshold(1).WithResetTimeout(TimeSpan.FromMinutes(1)) with { Clock = clock };
        if (breakWhen is not null)
            breaker = breaker.WithBreakWhen(breakWhen);

        breaker.Execute(() => Result.Failure<int, Error>(new ExternalServiceError { Message = "down" }));
        clock.Advance(TimeSpan.FromMinutes(1));
        return (breaker, clock);
    }

    [Test]
    public async Task Allow_one_half_open_probe_and_reject_concurrent_calls_fast()
    {
        var (breaker, _) = OpenBreaker();
        var probeStarted = new TaskCompletionSource();
        var releaseProbe = new TaskCompletionSource();

        var probe = breaker.ExecuteAsync(async _ =>
        {
            probeStarted.SetResult();
            await releaseProbe.Task;
            return Result.Success<int, Error>(1);
        });
        await probeStarted.Task;

        var calls = 0;
        var asyncCall = await breaker.ExecuteAsync(_ =>
        {
            calls++;
            return Task.FromResult(Result.Success<int, Error>(2));
        });
        var syncCall = breaker.Execute(() =>
        {
            calls++;
            return Result.Success<int, Error>(3);
        });

        await Assert.That(calls).IsEqualTo(0);
        await Assert.That(asyncCall.Match(_ => null!, error => error)).IsTypeOf<CircuitBreakerOpenError>();
        await Assert.That(syncCall.Match(_ => null!, error => error)).IsTypeOf<CircuitBreakerOpenError>();
        await Assert.That(breaker.GetSnapshot().State).IsEqualTo(CircuitBreakerState.HalfOpen);

        releaseProbe.SetResult();
        await Assert.That((await probe).GetValueOrThrow()).IsEqualTo(1);
        await Assert.That(breaker.GetSnapshot().State).IsEqualTo(CircuitBreakerState.Closed);
        await Assert.That(breaker.Execute(() => Result.Success<int, Error>(4)).GetValueOrThrow()).IsEqualTo(4);
    }

    [Test]
    public async Task Admit_a_new_probe_after_the_half_open_probe_throws()
    {
        var (breaker, _) = OpenBreaker();

        await Assert.That(async () => await breaker.ExecuteAsync<int>(_ => throw new InvalidOperationException("boom")))
            .Throws<InvalidOperationException>();

        var next = await breaker.ExecuteAsync(_ => Task.FromResult(Result.Success<int, Error>(5)));
        await Assert.That(next.GetValueOrThrow()).IsEqualTo(5);
        await Assert.That(breaker.GetSnapshot().State).IsEqualTo(CircuitBreakerState.Closed);
    }

    [Test]
    public async Task Admit_a_new_probe_after_the_half_open_probe_fails_with_an_ignored_error()
    {
        var (breaker, _) = OpenBreaker(error => error is ExternalServiceError);

        var ignored = breaker.Execute(() => Result.Failure<int, Error>(new NotFoundError { Message = "missing" }));
        var next = breaker.Execute(() => Result.Success<int, Error>(6));

        await Assert.That(ignored.Match(_ => null!, error => error)).IsTypeOf<NotFoundError>();
        await Assert.That(next.GetValueOrThrow()).IsEqualTo(6);
    }

    [Test]
    public async Task Reopen_and_reject_after_the_half_open_probe_fails()
    {
        var (breaker, clock) = OpenBreaker();

        breaker.Execute(() => Result.Failure<int, Error>(new ExternalServiceError { Message = "still down" }));
        var rejected = breaker.Execute(() => Result.Success<int, Error>(7));

        await Assert.That(rejected.Match(_ => null!, error => error)).IsTypeOf<CircuitBreakerOpenError>();
        await Assert.That(breaker.GetSnapshot().State).IsEqualTo(CircuitBreakerState.Open);

        clock.Advance(TimeSpan.FromMinutes(1));
        await Assert.That(breaker.Execute(() => Result.Success<int, Error>(8)).GetValueOrThrow()).IsEqualTo(8);
    }

    private static Task<Result<int, Error>> Gated(
        CircuitBreakerPolicy breaker, TaskCompletionSource started, Task<Result<int, Error>> outcome) =>
        breaker.ExecuteAsync(async _ =>
        {
            started.SetResult();
            return await outcome;
        });

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Ignore_a_call_admitted_while_closed_that_completes_during_the_half_open_probe(bool staleSucceeds)
    {
        var clock = new FakeTimeProvider();
        var transitions = new List<(CircuitBreakerState From, CircuitBreakerState To)>();
        var breaker = (CircuitBreaker.WithFailureThreshold(1).WithResetTimeout(TimeSpan.FromMinutes(1)) with { Clock = clock })
            .OnStateChange((from, to) => transitions.Add((from, to)));

        var staleStarted = new TaskCompletionSource();
        var staleOutcome = new TaskCompletionSource<Result<int, Error>>();
        var stale = Gated(breaker, staleStarted, staleOutcome.Task);
        await staleStarted.Task;

        breaker.Execute(() => Result.Failure<int, Error>(new ExternalServiceError { Message = "down" }));
        clock.Advance(TimeSpan.FromMinutes(1));

        var probeStarted = new TaskCompletionSource();
        var probeOutcome = new TaskCompletionSource<Result<int, Error>>();
        var probe = Gated(breaker, probeStarted, probeOutcome.Task);
        await probeStarted.Task;

        staleOutcome.SetResult(staleSucceeds
            ? Result.Success<int, Error>(1)
            : Result.Failure<int, Error>(new ExternalServiceError { Message = "late" }));
        await stale;

        var calls = 0;
        var duringProbe = breaker.Execute(() =>
        {
            calls++;
            return Result.Success<int, Error>(2);
        });

        await Assert.That(breaker.GetSnapshot().State).IsEqualTo(CircuitBreakerState.HalfOpen);
        await Assert.That(calls).IsEqualTo(0);
        await Assert.That(duringProbe.Match(_ => null!, error => error)).IsTypeOf<CircuitBreakerOpenError>();

        probeOutcome.SetResult(Result.Success<int, Error>(3));
        await Assert.That((await probe).GetValueOrThrow()).IsEqualTo(3);
        await Assert.That(transitions).IsEquivalentTo(new[]
        {
            (CircuitBreakerState.Closed, CircuitBreakerState.Open),
            (CircuitBreakerState.Open, CircuitBreakerState.HalfOpen),
            (CircuitBreakerState.HalfOpen, CircuitBreakerState.Closed),
        });
    }

    [Test]
    public async Task Ignore_a_call_admitted_before_the_circuit_opened_that_fails_after_it_closed_again()
    {
        var clock = new FakeTimeProvider();
        var breaker = CircuitBreaker.WithFailureThreshold(1).WithResetTimeout(TimeSpan.FromMinutes(1)) with { Clock = clock };

        var staleStarted = new TaskCompletionSource();
        var staleOutcome = new TaskCompletionSource<Result<int, Error>>();
        var stale = Gated(breaker, staleStarted, staleOutcome.Task);
        await staleStarted.Task;

        breaker.Execute(() => Result.Failure<int, Error>(new ExternalServiceError { Message = "down" }));
        clock.Advance(TimeSpan.FromMinutes(1));
        breaker.Execute(() => Result.Success<int, Error>(1));

        staleOutcome.SetResult(Result.Failure<int, Error>(new ExternalServiceError { Message = "late" }));
        await stale;

        await Assert.That(breaker.GetSnapshot().State).IsEqualTo(CircuitBreakerState.Closed);
        await Assert.That(breaker.GetSnapshot().ConsecutiveFailures).IsEqualTo(0);
        await Assert.That(breaker.Execute(() => Result.Success<int, Error>(2)).GetValueOrThrow()).IsEqualTo(2);
    }

    [Test]
    public async Task Admit_a_new_probe_after_the_break_predicate_throws_for_the_probe()
    {
        var (breaker, _) = OpenBreaker(error => error is NotFoundError
            ? throw new InvalidOperationException("predicate")
            : true);

        await Assert.That(() => breaker.Execute(() => Result.Failure<int, Error>(new NotFoundError { Message = "sync" })))
            .Throws<InvalidOperationException>();
        await Assert.That(async () => await breaker.ExecuteAsync(_ =>
                Task.FromResult(Result.Failure<int, Error>(new NotFoundError { Message = "async" }))))
            .Throws<InvalidOperationException>();

        var next = breaker.Execute(() => Result.Success<int, Error>(9));
        await Assert.That(next.GetValueOrThrow()).IsEqualTo(9);
        await Assert.That(breaker.GetSnapshot().State).IsEqualTo(CircuitBreakerState.Closed);
    }

    #endregion

    #region OnStateChange Callback

    [Test]
    public async Task OnStateChange_is_invoked_on_transition_to_open()
    {
        var transitions = new List<(CircuitBreakerState From, CircuitBreakerState To)>();

        var breaker = CircuitBreaker.WithFailureThreshold(2)
            .WithResetTimeout(TimeSpan.FromSeconds(60))
            .OnStateChange((from, to) => transitions.Add((from, to)));

        breaker.Execute(() => Result.Failure<int, Error>(
            new ExternalServiceError { Message = "fail 1" }));
        breaker.Execute(() => Result.Failure<int, Error>(
            new ExternalServiceError { Message = "fail 2" }));

        await Assert.That(transitions).Count().IsEqualTo(1);
        await Assert.That(transitions[0].From).IsEqualTo(CircuitBreakerState.Closed);
        await Assert.That(transitions[0].To).IsEqualTo(CircuitBreakerState.Open);
    }

    [Test]
    public async Task OnStateChange_is_invoked_through_full_cycle()
    {
        var transitions = new List<(CircuitBreakerState From, CircuitBreakerState To)>();

        var breaker = CircuitBreaker.WithFailureThreshold(1)
            .WithResetTimeout(TimeSpan.FromMilliseconds(200))
            .OnStateChange((from, to) => transitions.Add((from, to)));

        // Closed -> Open
        breaker.Execute(() => Result.Failure<int, Error>(
            new ExternalServiceError { Message = "fail" }));
        await Task.Delay(500);

        // Open -> HalfOpen -> Closed (on success in half-open)
        breaker.Execute(() => Result.Success<int, Error>(42));

        await Assert.That(transitions).Count().IsEqualTo(3);
        await Assert.That(transitions[0]).IsEqualTo((CircuitBreakerState.Closed, CircuitBreakerState.Open));
        await Assert.That(transitions[1]).IsEqualTo((CircuitBreakerState.Open, CircuitBreakerState.HalfOpen));
        await Assert.That(transitions[2]).IsEqualTo((CircuitBreakerState.HalfOpen, CircuitBreakerState.Closed));
    }

    [Test]
    public async Task OnStateChange_callbacks_are_additive_and_run_in_order()
    {
        var calls = new List<string>();

        var breaker = CircuitBreaker.WithFailureThreshold(1)
            .WithResetTimeout(TimeSpan.FromSeconds(60))
            .OnStateChange((_, to) => calls.Add($"first:{to}"))
            .OnStateChange((_, to) => calls.Add($"second:{to}"));

        breaker.Execute(() => Result.Failure<int, Error>(
            new ExternalServiceError { Message = "fail" }));

        await Assert.That(calls).IsEquivalentTo(["first:Open", "second:Open"], CollectionOrdering.Matching);
    }

    #endregion

    #region CircuitBreakerOpenError

    [Test]
    public async Task CircuitBreakerOpenError_contains_retry_after()
    {
        var breaker = CircuitBreaker.WithFailureThreshold(1)
            .WithResetTimeout(TimeSpan.FromSeconds(30));

        breaker.Execute(() => Result.Failure<int, Error>(
            new ExternalServiceError { Message = "fail" }));

        var result = breaker.Execute(() => Result.Success<int, Error>(42));
        var error = result.Match(_ => null!, e => e);
        await Assert.That(error).IsAssignableTo<CircuitBreakerOpenError>();

        var cbError = (CircuitBreakerOpenError)error;
        await Assert.That(cbError.RetryAfter).IsNotNull();
        await Assert.That(cbError.RetryAfter!.Value).IsGreaterThan(TimeSpan.Zero);
    }

    #endregion

    #region Validation

    [Test]
    public async Task WithFailureThreshold_throws_on_zero()
    {
        await Assert.That(() => CircuitBreaker.WithFailureThreshold(0))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task WithFailureThreshold_throws_on_negative()
    {
        await Assert.That(() => CircuitBreaker.WithFailureThreshold(-1))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task WithResetTimeout_throws_on_zero()
    {
        await Assert.That(() => CircuitBreaker.WithFailureThreshold(3)
            .WithResetTimeout(TimeSpan.Zero))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task WithResetTimeout_throws_on_negative()
    {
        await Assert.That(() => CircuitBreaker.WithFailureThreshold(3)
            .WithResetTimeout(TimeSpan.FromSeconds(-1)))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Execute_throws_when_function_returns_null_without_recording_an_outcome()
    {
        var breaker = CircuitBreaker.WithFailureThreshold(1);

        await Assert.That(() => breaker.Execute<int>(() => null!))
            .Throws<InvalidOperationException>();
        await Assert.That(breaker.GetSnapshot().State).IsEqualTo(CircuitBreakerState.Closed);
        await Assert.That(breaker.GetSnapshot().ConsecutiveFailures).IsEqualTo(0);
    }

    #endregion

    #region GetSnapshot

    [Test]
    public async Task GetSnapshot_returns_closed_state_initially()
    {
        var breaker = CircuitBreaker.WithFailureThreshold(3)
            .WithResetTimeout(TimeSpan.FromSeconds(30));

        var snapshot = breaker.GetSnapshot();

        await Assert.That(snapshot.State).IsEqualTo(CircuitBreakerState.Closed);
        await Assert.That(snapshot.ConsecutiveFailures).IsEqualTo(0);
        await Assert.That(snapshot.LastFailureTime).IsNull();
        await Assert.That(snapshot.ResetTimeout).IsEqualTo(TimeSpan.FromSeconds(30));
    }

    [Test]
    public async Task GetSnapshot_reflects_failure_count()
    {
        var breaker = CircuitBreaker.WithFailureThreshold(5);

        breaker.Execute(() => Result.Failure<int, Error>(
            new ExternalServiceError { Message = "fail 1" }));
        breaker.Execute(() => Result.Failure<int, Error>(
            new ExternalServiceError { Message = "fail 2" }));

        var snapshot = breaker.GetSnapshot();

        await Assert.That(snapshot.ConsecutiveFailures).IsEqualTo(2);
        await Assert.That(snapshot.LastFailureTime).IsNotNull();
    }

    [Test]
    public async Task GetSnapshot_returns_open_state_after_threshold()
    {
        var breaker = CircuitBreaker.WithFailureThreshold(2)
            .WithResetTimeout(TimeSpan.FromSeconds(60));

        breaker.Execute(() => Result.Failure<int, Error>(
            new ExternalServiceError { Message = "fail 1" }));
        breaker.Execute(() => Result.Failure<int, Error>(
            new ExternalServiceError { Message = "fail 2" }));

        var snapshot = breaker.GetSnapshot();

        await Assert.That(snapshot.State).IsEqualTo(CircuitBreakerState.Open);
        await Assert.That(snapshot.ConsecutiveFailures).IsEqualTo(2);
    }

    [Test]
    public async Task GetSnapshot_returns_half_open_after_reset_timeout_elapses()
    {
        var breaker = CircuitBreaker.WithFailureThreshold(1)
            .WithResetTimeout(TimeSpan.FromMilliseconds(200));

        breaker.Execute(() => Result.Failure<int, Error>(
            new ExternalServiceError { Message = "fail" }));

        await Assert.That(breaker.GetSnapshot().State).IsEqualTo(CircuitBreakerState.Open);

        await Task.Delay(500);

        var snapshot = breaker.GetSnapshot();
        await Assert.That(snapshot.State).IsEqualTo(CircuitBreakerState.HalfOpen);
    }

    [Test]
    public async Task GetSnapshot_returns_configured_reset_timeout()
    {
        var timeout = TimeSpan.FromMinutes(5);
        var breaker = CircuitBreaker.WithFailureThreshold(3)
            .WithResetTimeout(timeout);

        var snapshot = breaker.GetSnapshot();

        await Assert.That(snapshot.ResetTimeout).IsEqualTo(timeout);
    }

    #endregion
}
