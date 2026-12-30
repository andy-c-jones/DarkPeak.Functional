using System.Threading.RateLimiting;
using Microsoft.Extensions.Time.Testing;

namespace DarkPeak.Functional.Tests;

public class RateLimitPolicyShould
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Safety = TimeSpan.FromSeconds(5);

    private static Task<Result<int, Error>> Success(CancellationToken _) =>
        Task.FromResult(Result.Success<int, Error>(42));

    // A held lease lets the test choose exactly when the next waiter is admitted.
    private static ConcurrencyLimiter ControlledLimiter() => new(new ConcurrencyLimiterOptions
    {
        PermitLimit = 1,
        QueueLimit = 2,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst
    });

    [Test]
    [Arguments("fixed")]
    [Arguments("sliding")]
    [Arguments("bucket")]
    public async Task Each_build_has_an_independent_budget_shared_by_sync_and_async_calls(string strategy)
    {
        var window = TimeSpan.FromHours(1);
        var settings = strategy switch
        {
            "fixed" => RateLimit.WithFixedWindow(2, window),
            "sliding" => RateLimit.WithSlidingWindow(2, window, 4),
            "bucket" => RateLimit.WithTokenBucket(2, 1, window),
            _ => throw new ArgumentException(nameof(strategy))
        };
        var rejected = new List<RateLimitError>();
        using var first = settings.OnRejected(rejected.Add).Build();
        using var second = settings.Build();
        var failure = Result.Failure<int, Error>(new NotFoundError { Message = "missing" });

        await Assert.That(first.Execute(() => failure)).IsSameReferenceAs(failure);
        await Assert.That((await first.ExecuteAsync(Success)).GetValueOrThrow()).IsEqualTo(42);
        var denied = await first.ExecuteAsync<int>(_ => throw new InvalidOperationException());
        await Assert.That(denied).IsEqualTo(Result.Failure<int, Error>(rejected.Single()));
        await Assert.That(rejected.Single().Code).IsEqualTo("RATE_LIMITED");
        if (strategy == "bucket")
            await Assert.That(rejected.Single().RetryAfter).IsEqualTo(window);
        await Assert.That(first.Execute<int>(() => throw new InvalidOperationException()).IsFailure).IsTrue();
        await Assert.That((await second.ExecuteAsync(Success)).IsSuccess).IsTrue();
    }

    [Test]
    public async Task Reject_invalid_limits_and_unrepresentable_timer_intervals()
    {
        await Assert.That(() => RateLimit.WithFixedWindow(0, Deadline)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => RateLimit.WithFixedWindow(1, TimeSpan.Zero)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => RateLimit.WithSlidingWindow(1, Deadline, 0)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => RateLimit.WithSlidingWindow(1, TimeSpan.FromMilliseconds(1), 2)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => RateLimit.WithTokenBucket(1, 0, Deadline)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => RateLimit.WithTokenBucket(1, 1, TimeSpan.MaxValue)).Throws<ArgumentOutOfRangeException>();
        var settings = RateLimit.WithFixedWindow(1, Deadline);
        await Assert.That(() => settings.WithQueueing(0, Deadline)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => settings.WithQueueing(1, TimeSpan.Zero)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Pre_cancelled_calls_do_not_spend_a_permit_but_thrown_operations_do()
    {
        using var policy = RateLimit.WithFixedWindow(1, TimeSpan.FromHours(1)).Build();
        await Assert.That(() => policy.ExecuteAsync(Success, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(() => policy.ExecuteAsync<int>(_ => throw new InvalidOperationException()))
            .Throws<InvalidOperationException>();
        await Assert.That((await policy.ExecuteAsync(Success)).IsFailure).IsTrue();
    }

    [Test]
    public async Task Share_one_budget_across_concurrent_callers()
    {
        using var quota = RateLimit.WithFixedWindow(8, TimeSpan.FromHours(1)).Build();
        var calls = 0;
        var results = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(() =>
            quota.Execute(() => Result.Success<int, Error>(Interlocked.Increment(ref calls))))));

        await Assert.That(calls).IsEqualTo(8);
        await Assert.That(results.Count(result => result is Failure<int, Error>(RateLimitError))).IsEqualTo(56);
    }

    [Test]
    public async Task Operation_cancellation_does_not_refund_an_admitted_permit()
    {
        using var source = new CancellationTokenSource();
        var rejected = 0;
        using var policy = RateLimit.WithTokenBucket(1, 1, TimeSpan.FromHours(1))
            .OnRejected(() => rejected++).Build();

        var operation = policy.ExecuteAsync<int>(token =>
        {
            source.Cancel();
            return Task.FromCanceled<Result<int, Error>>(token);
        }, source.Token);

        await Assert.That(() => operation).Throws<OperationCanceledException>();
        await Assert.That(rejected).IsEqualTo(0);
        await Assert.That(await policy.ExecuteAsync(Success) is Failure<int, Error>(RateLimitError)).IsTrue();
        await Assert.That(rejected).IsEqualTo(1);
    }

    [Test]
    public async Task Only_async_calls_can_queue_and_overflow_is_rejected_immediately()
    {
        using var policy = RateLimit.WithFixedWindow(1, TimeSpan.FromHours(1)).WithQueueing(1, Deadline).Build();
        await policy.ExecuteAsync(Success);
        await Assert.That(policy.Execute(() => Result.Success<int, Error>(0)).IsFailure).IsTrue();
        var waiting = policy.ExecuteAsync(Success);
        await Assert.That(waiting.IsCompleted).IsFalse();
        var overflow = await policy.ExecuteAsync(Success).WaitAsync(Safety);
        await Assert.That(overflow is Failure<int, Error>(RateLimitError { Code: "RATE_LIMITED" })).IsTrue();
        policy.Dispose();
        await Assert.That(() => waiting.WaitAsync(Safety)).Throws<ObjectDisposedException>();
        await Assert.That(() => policy.Execute(() => Result.Success<int, Error>(0))).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task Grant_queued_permits_in_order_and_skip_cancelled_waiters()
    {
        using var limiter = ControlledLimiter();
        using var held = limiter.AttemptAcquire();
        using var policy = new RateLimitPolicy(limiter, "fixed_window", Deadline, null, new FakeTimeProvider());
        using var source = new CancellationTokenSource();
        var order = new List<int>();
        Task<Result<int, Error>> Record(int value, CancellationToken token)
        {
            order.Add(value);
            return Success(token);
        }

        var cancelled = policy.ExecuteAsync(ct => Record(0, ct), source.Token);
        var first = policy.ExecuteAsync(ct => Record(1, ct));
        source.Cancel();
        await Assert.That(() => cancelled.WaitAsync(Safety)).Throws<OperationCanceledException>();
        var second = policy.ExecuteAsync(ct => Record(2, ct));
        held.Dispose();

        await Task.WhenAll(first, second).WaitAsync(Safety);
        await Assert.That(order).IsEquivalentTo([1, 2], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Automatic_refill_admits_another_call()
    {
        using var policy = RateLimit.WithTokenBucket(1, 1, TimeSpan.FromMilliseconds(200))
            .WithQueueing(1, Deadline).Build();
        await Assert.That((await policy.ExecuteAsync(Success)).IsSuccess).IsTrue();
        await Assert.That((await policy.ExecuteAsync(Success).WaitAsync(Safety)).IsSuccess).IsTrue();
    }

    [Test]
    public async Task Dispose_wakes_waiters_without_reporting_a_rejection()
    {
        var rejections = new List<RateLimitError>();
        using var limiter = ControlledLimiter();
        using var held = limiter.AttemptAcquire();
        using var policy = new RateLimitPolicy(limiter, "fixed_window", Deadline, rejections.Add, new FakeTimeProvider());

        var waiting = policy.ExecuteAsync(Success);
        await Assert.That(waiting.IsCompleted).IsFalse();
        policy.Dispose();

        await Assert.That(() => waiting.WaitAsync(Safety)).Throws<ObjectDisposedException>();
        await Assert.That(() => policy.ExecuteAsync(Success)).Throws<ObjectDisposedException>();
        await Assert.That(rejections).IsEmpty();
    }

    [Test]
    public async Task Caller_cancellation_removes_the_waiter_and_preserves_the_callers_token()
    {
        var clock = new FakeTimeProvider();
        using var source = new CancellationTokenSource(Deadline / 2, clock);
        var rejections = new List<RateLimitError>();
        using var limiter = ControlledLimiter();
        using var held = limiter.AttemptAcquire();
        using var policy = new RateLimitPolicy(limiter, "fixed_window", Deadline, rejections.Add, clock);

        var waiting = policy.ExecuteAsync(Success, source.Token);
        clock.Advance(Deadline);

        var error = await Assert.That(() => waiting.WaitAsync(Safety)).Throws<OperationCanceledException>();
        await Assert.That(error?.CancellationToken == source.Token).IsTrue();
        await Assert.That(limiter.GetStatistics()?.CurrentQueuedCount).IsEqualTo(0L);
        await Assert.That(rejections).IsEmpty();
    }

    [Test]
    public async Task Deadline_cancels_only_the_queued_acquisition_and_reports_one_rejection()
    {
        var clock = new FakeTimeProvider();
        var rejections = new List<RateLimitError>();
        using var limiter = ControlledLimiter();
        using var held = limiter.AttemptAcquire();
        using var policy = new RateLimitPolicy(limiter, "fixed_window", Deadline, rejections.Add, clock);

        var waiting = policy.ExecuteAsync(Success);
        clock.Advance(Deadline - TimeSpan.FromMilliseconds(1));
        await Assert.That(waiting.IsCompleted).IsFalse();
        clock.Advance(TimeSpan.FromMilliseconds(1));

        var result = await waiting.WaitAsync(Safety);
        await Assert.That(result).IsEqualTo(Result.Failure<int, Error>(rejections.Single()));
        await Assert.That(rejections.Single().Code).IsEqualTo("RATE_LIMIT_QUEUE_TIMEOUT");
        await Assert.That(rejections.Single().RetryAfter).IsNull();
        await Assert.That(limiter.GetStatistics()?.CurrentQueuedCount).IsEqualTo(0L);
    }

    [Test]
    public async Task Admission_wins_over_later_expiry_and_disposal()
    {
        var clock = new FakeTimeProvider();
        using var source = new CancellationTokenSource();
        using var limiter = ControlledLimiter();
        using var held = limiter.AttemptAcquire();
        using var policy = new RateLimitPolicy(limiter, "fixed_window", Deadline, null, clock);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<Result<int, Error>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = policy.ExecuteAsync(token =>
        {
            started.SetResult(token);
            return finish.Task;
        }, source.Token);

        held.Dispose();
        var operationToken = await started.Task.WaitAsync(Safety);
        clock.Advance(Deadline);
        policy.Dispose();
        finish.SetResult(Result.Success<int, Error>(42));

        await Assert.That(operationToken).IsEqualTo(source.Token);
        await Assert.That((await waiting.WaitAsync(Safety)).GetValueOrThrow()).IsEqualTo(42);
    }
}
