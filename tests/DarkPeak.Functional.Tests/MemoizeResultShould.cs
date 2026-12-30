using DarkPeak.Functional;

namespace DarkPeak.Functional.Tests;

public class MemoizeResultShould
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FuncAsync_keeps_one_computation_per_key_after_the_callers_of_a_failed_one_finish(bool withOptions)
    {
        var calls = 0;
        var gates = new List<TaskCompletionSource<Result<int, Error>>>();
        Func<string, Task<Result<int, Error>>> load = _ =>
        {
            calls++;
            var gate = new TaskCompletionSource<Result<int, Error>>();
            gates.Add(gate);
            return gate.Task;
        };
        var cached = withOptions
            ? MemoizeResult.FuncAsync<string, int, Error>(load, options => options.WithMaxSize(10))
            : MemoizeResult.FuncAsync<string, int, Error>(load);

        var first = cached("k");
        var second = cached("k");
        Task<Result<int, Error>>? retry = null;
        var retried = first.ContinueWith(_ => retry = cached("k"), TaskContinuationOptions.ExecuteSynchronously);

        gates[0].SetResult(Result.Failure<int, Error>(new ExternalServiceError { Message = "down" }));
        await Assert.That((await first).IsFailure).IsTrue();
        await Assert.That((await second).IsFailure).IsTrue();
        await retried;
        var joined = cached("k");

        await Assert.That(calls).IsEqualTo(2);
        gates[1].SetResult(Result.Success<int, Error>(5));
        await Assert.That((await retry!).GetValueOrThrow()).IsEqualTo(5);
        await Assert.That((await joined).GetValueOrThrow()).IsEqualTo(5);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FuncAsync_cancels_every_caller_of_a_canceled_computation_and_runs_it_again_next_time(bool withOptions)
    {
        using var cts = new CancellationTokenSource();
        var calls = 0;
        var gate = new TaskCompletionSource<Result<int, Error>>();
        Func<string, Task<Result<int, Error>>> load = _ =>
            ++calls == 1 ? gate.Task : Task.FromResult(Result.Success<int, Error>(5));
        var cached = withOptions
            ? MemoizeResult.FuncAsync<string, int, Error>(load, options => options.WithMaxSize(10))
            : MemoizeResult.FuncAsync<string, int, Error>(load);

        var leader = cached("k");
        var joined = cached("k");
        cts.Cancel();
        gate.SetCanceled(cts.Token);
        var leaderException = await CancellationOf(leader);
        var joinedException = await CancellationOf(joined);

        await Assert.That(leader.IsCanceled).IsTrue();
        await Assert.That(joined.IsCanceled).IsTrue();
        await Assert.That(leaderException?.CancellationToken).IsEqualTo(cts.Token);
        await Assert.That(joinedException?.CancellationToken).IsEqualTo(cts.Token);
        await Assert.That((await cached("k")).GetValueOrThrow()).IsEqualTo(5);
        await Assert.That(calls).IsEqualTo(2);
    }

    private static async Task<OperationCanceledException?> CancellationOf(Task task)
    {
        try
        {
            await task;
            return null;
        }
        catch (OperationCanceledException exception)
        {
            return exception;
        }
    }

    #region FuncAsync (no options)

    [Test]
    public async Task FuncAsync_caches_successful_result()
    {
        var callCount = 0;

        var cached = MemoizeResult.FuncAsync<string, int, Error>(async key =>
        {
            callCount++;
            return Result.Success<int, Error>(42);
        });

        var result1 = await cached("key");
        var result2 = await cached("key");

        await Assert.That(result1.IsSuccess).IsTrue();
        await Assert.That(result2.IsSuccess).IsTrue();
        await Assert.That(result1.GetValueOrThrow()).IsEqualTo(42);
        await Assert.That(callCount).IsEqualTo(1);
    }

    [Test]
    public async Task FuncAsync_does_not_cache_failed_result()
    {
        var callCount = 0;

        var cached = MemoizeResult.FuncAsync<string, int, Error>(async key =>
        {
            callCount++;
            return callCount == 1
                ? Result.Failure<int, Error>(new ExternalServiceError { Message = "fail" })
                : Result.Success<int, Error>(42);
        });

        var result1 = await cached("key");
        var result2 = await cached("key");

        await Assert.That(result1.IsFailure).IsTrue();
        await Assert.That(result2.IsSuccess).IsTrue();
        await Assert.That(result2.GetValueOrThrow()).IsEqualTo(42);
        await Assert.That(callCount).IsEqualTo(2);
    }

    [Test]
    public async Task FuncAsync_caches_per_key()
    {
        var callCount = 0;

        var cached = MemoizeResult.FuncAsync<string, int, Error>(async key =>
        {
            callCount++;
            return Result.Success<int, Error>(key.Length);
        });

        var result1 = await cached("abc");
        var result2 = await cached("abcdef");
        var result3 = await cached("abc");

        await Assert.That(result1.GetValueOrThrow()).IsEqualTo(3);
        await Assert.That(result2.GetValueOrThrow()).IsEqualTo(6);
        await Assert.That(callCount).IsEqualTo(2);
    }

    #endregion

    #region FuncAsync (with options)

    [Test]
    public async Task FuncAsync_with_ttl_caches_successful_result()
    {
        var callCount = 0;

        var cached = MemoizeResult.FuncAsync<string, int, Error>(
            async key =>
            {
                callCount++;
                return Result.Success<int, Error>(42);
            },
            opts => opts.WithExpiration(TimeSpan.FromMinutes(5)));

        var result1 = await cached("key");
        var result2 = await cached("key");

        await Assert.That(result1.IsSuccess).IsTrue();
        await Assert.That(result2.IsSuccess).IsTrue();
        await Assert.That(callCount).IsEqualTo(1);
    }

    [Test]
    public async Task FuncAsync_with_ttl_does_not_cache_failure()
    {
        var callCount = 0;

        var cached = MemoizeResult.FuncAsync<string, int, Error>(
            async key =>
            {
                callCount++;
                return callCount == 1
                    ? Result.Failure<int, Error>(new ExternalServiceError { Message = "fail" })
                    : Result.Success<int, Error>(99);
            },
            opts => opts.WithExpiration(TimeSpan.FromMinutes(5)));

        var result1 = await cached("key");
        var result2 = await cached("key");

        await Assert.That(result1.IsFailure).IsTrue();
        await Assert.That(result2.IsSuccess).IsTrue();
        await Assert.That(result2.GetValueOrThrow()).IsEqualTo(99);
        await Assert.That(callCount).IsEqualTo(2);
    }

    [Test]
    public async Task FuncAsync_with_ttl_expires_cached_success()
    {
        var callCount = 0;

        var cached = MemoizeResult.FuncAsync<string, int, Error>(
            async key =>
            {
                callCount++;
                return Result.Success<int, Error>(callCount * 10);
            },
            opts => opts.WithExpiration(TimeSpan.FromMilliseconds(300)));

        var result1 = await cached("key");
        await Assert.That(result1.GetValueOrThrow()).IsEqualTo(10);

        await Task.Delay(1000);

        var result2 = await cached("key");
        await Assert.That(result2.GetValueOrThrow()).IsEqualTo(20);
        await Assert.That(callCount).IsEqualTo(2);
    }

    [Test]
    public async Task FuncAsync_with_max_size_evicts_lru()
    {
        var callCount = 0;

        var cached = MemoizeResult.FuncAsync<int, string, Error>(
            async key =>
            {
                callCount++;
                return Result.Success<string, Error>($"value-{key}");
            },
            opts => opts.WithMaxSize(2));

        await cached(1);
        await cached(2);
        await cached(3); // evicts key 1

        callCount = 0;

        await cached(2); // cache hit
        await cached(3); // cache hit
        await cached(1); // cache miss, recomputed

        await Assert.That(callCount).IsEqualTo(1);
    }

    #endregion

    #region Func (sync, no options)

    [Test]
    public async Task Func_caches_successful_result()
    {
        var callCount = 0;

        var cached = MemoizeResult.Func<string, int, Error>(key =>
        {
            callCount++;
            return Result.Success<int, Error>(42);
        });

        var result1 = cached("key");
        var result2 = cached("key");

        await Assert.That(result1.IsSuccess).IsTrue();
        await Assert.That(result2.IsSuccess).IsTrue();
        await Assert.That(callCount).IsEqualTo(1);
    }

    [Test]
    public async Task Func_does_not_cache_failed_result()
    {
        var callCount = 0;

        var cached = MemoizeResult.Func<string, int, Error>(key =>
        {
            callCount++;
            return callCount == 1
                ? Result.Failure<int, Error>(new NotFoundError { Message = "not found" })
                : Result.Success<int, Error>(42);
        });

        var result1 = cached("key");
        var result2 = cached("key");

        await Assert.That(result1.IsFailure).IsTrue();
        await Assert.That(result2.IsSuccess).IsTrue();
        await Assert.That(callCount).IsEqualTo(2);
    }

    #endregion

    #region Func (sync, with options)

    [Test]
    public async Task Func_with_ttl_caches_successful_result()
    {
        var callCount = 0;

        var cached = MemoizeResult.Func<string, int, Error>(
            key =>
            {
                callCount++;
                return Result.Success<int, Error>(42);
            },
            opts => opts.WithExpiration(TimeSpan.FromMinutes(5)));

        var result1 = cached("key");
        var result2 = cached("key");

        await Assert.That(result1.IsSuccess).IsTrue();
        await Assert.That(result2.IsSuccess).IsTrue();
        await Assert.That(callCount).IsEqualTo(1);
    }

    [Test]
    public async Task Func_with_ttl_does_not_cache_failure()
    {
        var callCount = 0;

        var cached = MemoizeResult.Func<string, int, Error>(
            key =>
            {
                callCount++;
                return callCount == 1
                    ? Result.Failure<int, Error>(new ExternalServiceError { Message = "fail" })
                    : Result.Success<int, Error>(99);
            },
            opts => opts.WithExpiration(TimeSpan.FromMinutes(5)));

        var result1 = cached("key");
        var result2 = cached("key");

        await Assert.That(result1.IsFailure).IsTrue();
        await Assert.That(result2.IsSuccess).IsTrue();
        await Assert.That(callCount).IsEqualTo(2);
    }

    #endregion
}
