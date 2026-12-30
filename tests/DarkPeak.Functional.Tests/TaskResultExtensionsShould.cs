using System.Runtime.CompilerServices;
using DarkPeak.Functional;
using DarkPeak.Functional.Extensions;

namespace DarkPeak.Functional.Tests;

public class TaskResultExtensionsShould
{
    private static Task<Result<T, TError>> SuccessAsync<T, TError>(T value) where TError : Error =>
        Task.FromResult<Result<T, TError>>(Result.Success<T, TError>(value));

    private static Task<Result<T, TError>> FailureAsync<T, TError>(TError error) where TError : Error =>
        Task.FromResult<Result<T, TError>>(Result.Failure<T, TError>(error));

    #region Map

    [Test]
    public async Task Map_transforms_success_value()
    {
        var result = await SuccessAsync<int, Error>(5).Map(x => x * 2);

        await Assert.That(result.IsSuccess).IsTrue();
        await Assert.That(result.GetValueOrThrow()).IsEqualTo(10);
    }

    [Test]
    public async Task Map_preserves_failure()
    {
        var result = await FailureAsync<int, Error>(new ValidationError { Message = "err" })
            .Map(x => x * 2);

        await Assert.That(result.IsFailure).IsTrue();
    }

    [Test]
    public async Task MapAsync_transforms_success_value()
    {
        var result = await SuccessAsync<int, Error>(5).MapAsync(async x =>
        {
            await Task.Delay(1);
            return x * 2;
        });

        await Assert.That(result.IsSuccess).IsTrue();
        await Assert.That(result.GetValueOrThrow()).IsEqualTo(10);
    }

    #endregion

    #region MapError

    [Test]
    public async Task MapError_transforms_failure_error()
    {
        var result = await FailureAsync<int, ValidationError>(
            new ValidationError { Message = "Invalid" })
            .MapError(e => new NotFoundError { Message = $"Not found: {e.Message}" });

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match(_ => (NotFoundError)null!, e => e);
        await Assert.That(error.Message).IsEqualTo("Not found: Invalid");
    }

    [Test]
    public async Task MapError_preserves_success()
    {
        var result = await SuccessAsync<int, ValidationError>(42)
            .MapError(e => new NotFoundError { Message = e.Message });

        await Assert.That(result.IsSuccess).IsTrue();
        await Assert.That(result.GetValueOrThrow()).IsEqualTo(42);
    }

    #endregion

    #region Bind

    [Test]
    public async Task Bind_chains_success_results()
    {
        var result = await SuccessAsync<int, Error>(42)
            .Bind(x => Result.Success<string, Error>($"Value: {x}"));

        await Assert.That(result.IsSuccess).IsTrue();
        await Assert.That(result.GetValueOrThrow()).IsEqualTo("Value: 42");
    }

    [Test]
    public async Task Bind_preserves_failure()
    {
        var result = await FailureAsync<int, Error>(new ValidationError { Message = "err" })
            .Bind(x => Result.Success<string, Error>($"Value: {x}"));

        await Assert.That(result.IsFailure).IsTrue();
    }

    [Test]
    public async Task BindAsync_chains_async_operations()
    {
        var result = await SuccessAsync<int, Error>(42).BindAsync(async x =>
        {
            await Task.Delay(1);
            return Result.Success<string, Error>($"Value: {x}");
        });

        await Assert.That(result.IsSuccess).IsTrue();
        await Assert.That(result.GetValueOrThrow()).IsEqualTo("Value: 42");
    }

    #endregion

    #region Match

    [Test]
    public async Task Match_success_calls_success_function()
    {
        var output = await SuccessAsync<int, Error>(42).Match(
            success: v => $"Success: {v}",
            failure: e => $"Failure: {e.Message}");

        await Assert.That(output).IsEqualTo("Success: 42");
    }

    [Test]
    public async Task Match_failure_calls_failure_function()
    {
        var output = await FailureAsync<int, Error>(new ValidationError { Message = "err" })
            .Match(
                success: v => $"Success: {v}",
                failure: e => $"Failure: {e.Message}");

        await Assert.That(output).IsEqualTo("Failure: err");
    }

    [Test]
    public async Task MatchAsync_success_calls_async_function()
    {
        var output = await SuccessAsync<int, Error>(42).MatchAsync(
            success: async v => { await Task.Delay(1); return $"Success: {v}"; },
            failure: async e => { await Task.Delay(1); return $"Failure: {e.Message}"; });

        await Assert.That(output).IsEqualTo("Success: 42");
    }

    #endregion

    #region Tap

    [Test]
    public async Task Tap_executes_action_on_success()
    {
        var executed = false;

        var result = await SuccessAsync<int, Error>(42).Tap(x => executed = true);

        await Assert.That(executed).IsTrue();
        await Assert.That(result.IsSuccess).IsTrue();
    }

    [Test]
    public async Task Tap_does_not_execute_on_failure()
    {
        var executed = false;

        await FailureAsync<int, Error>(new ValidationError { Message = "err" })
            .Tap(x => executed = true);

        await Assert.That(executed).IsFalse();
    }

    [Test]
    public async Task TapError_executes_action_on_failure()
    {
        var executed = false;

        await FailureAsync<int, Error>(new ValidationError { Message = "err" })
            .TapError(e => executed = true);

        await Assert.That(executed).IsTrue();
    }

    [Test]
    public async Task TapError_does_not_execute_on_success()
    {
        var executed = false;

        await SuccessAsync<int, Error>(42).TapError(e => executed = true);

        await Assert.That(executed).IsFalse();
    }

    #endregion

    #region GetValueOrDefault

    [Test]
    public async Task GetValueOrDefault_returns_value_on_success()
    {
        var value = await SuccessAsync<int, Error>(42).GetValueOrDefault(0);

        await Assert.That(value).IsEqualTo(42);
    }

    [Test]
    public async Task GetValueOrDefault_returns_default_on_failure()
    {
        var value = await FailureAsync<int, Error>(new ValidationError { Message = "err" })
            .GetValueOrDefault(99);

        await Assert.That(value).IsEqualTo(99);
    }

    [Test]
    public async Task GetValueOrDefault_with_factory_returns_value_on_success()
    {
        var value = await SuccessAsync<int, Error>(42).GetValueOrDefault(() => 0);

        await Assert.That(value).IsEqualTo(42);
    }

    [Test]
    public async Task GetValueOrDefault_with_factory_returns_default_on_failure()
    {
        var value = await FailureAsync<int, Error>(new ValidationError { Message = "err" })
            .GetValueOrDefault(() => 99);

        await Assert.That(value).IsEqualTo(99);
    }

    #endregion

    #region GetValueOrThrow

    [Test]
    public async Task GetValueOrThrow_returns_value_on_success()
    {
        var value = await SuccessAsync<int, Error>(42).GetValueOrThrow();

        await Assert.That(value).IsEqualTo(42);
    }

    [Test]
    public async Task GetValueOrThrow_throws_on_failure()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await FailureAsync<int, Error>(
                new ValidationError { Message = "err" }).GetValueOrThrow());
    }

    #endregion

    #region OrElse

    [Test]
    public async Task OrElse_returns_original_on_success()
    {
        var result = await SuccessAsync<int, Error>(42)
            .OrElse(Result.Success<int, Error>(99));

        await Assert.That(result.GetValueOrThrow()).IsEqualTo(42);
    }

    [Test]
    public async Task OrElse_returns_alternative_on_failure()
    {
        var result = await FailureAsync<int, Error>(new ValidationError { Message = "err" })
            .OrElse(Result.Success<int, Error>(99));

        await Assert.That(result.GetValueOrThrow()).IsEqualTo(99);
    }

    [Test]
    public async Task OrElse_with_factory_returns_original_on_success()
    {
        var result = await SuccessAsync<int, Error>(42)
            .OrElse(() => Result.Success<int, Error>(99));

        await Assert.That(result.GetValueOrThrow()).IsEqualTo(42);
    }

    [Test]
    public async Task OrElse_with_factory_returns_alternative_on_failure()
    {
        var result = await FailureAsync<int, Error>(new ValidationError { Message = "err" })
            .OrElse(() => Result.Success<int, Error>(99));

        await Assert.That(result.GetValueOrThrow()).IsEqualTo(99);
    }

    #endregion

    #region Chaining

    [Test]
    public async Task Fluent_chain_across_multiple_async_operations()
    {
        var output = await SuccessAsync<int, Error>(5)
            .Map(x => x * 2)
            .Bind(x => x > 5
                ? Result.Success<string, Error>($"Value: {x}")
                : Result.Failure<string, Error>(new ValidationError { Message = "Too small" }))
            .GetValueOrDefault("none");

        await Assert.That(output).IsEqualTo("Value: 10");
    }

    [Test]
    public async Task Fluent_chain_short_circuits_on_failure()
    {
        var output = await SuccessAsync<int, Error>(2)
            .Map(x => x * 2)
            .Bind(x => x > 5
                ? Result.Success<string, Error>($"Value: {x}")
                : Result.Failure<string, Error>(new ValidationError { Message = "Too small" }))
            .GetValueOrDefault("none");

        await Assert.That(output).IsEqualTo("none");
    }

    #endregion

    #region Join

    [Test]
    public async Task Join_two_successes_returns_tuple()
    {
        var result = await SuccessAsync<int, Error>(1).Join(SuccessAsync<string, Error>("two"));

        await Assert.That(result.IsSuccess).IsTrue();
        var (v1, v2) = result.GetValueOrThrow();
        await Assert.That(v1).IsEqualTo(1);
        await Assert.That(v2).IsEqualTo("two");
    }

    [Test]
    public async Task Join_first_failure_returns_failure()
    {
        var result = await FailureAsync<int, Error>(new ValidationError { Message = "err1" })
            .Join(SuccessAsync<string, Error>("two"));

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match<string>(_ => "", e => e.Message);
        await Assert.That(error).IsEqualTo("err1");
    }

    [Test]
    public async Task Join_second_failure_returns_failure()
    {
        var result = await SuccessAsync<int, Error>(1)
            .Join(FailureAsync<string, Error>(new ValidationError { Message = "err2" }));

        await Assert.That(result.IsFailure).IsTrue();
        var error = result.Match<string>(_ => "", e => e.Message);
        await Assert.That(error).IsEqualTo("err2");
    }

    [Test]
    public async Task Join_runs_tasks_concurrently()
    {
        var task1Started = new TaskCompletionSource();
        var task2Started = new TaskCompletionSource();

        var first = Task.Run(async () =>
        {
            task1Started.SetResult();
            await task2Started.Task; // Wait for task2 to have started
            return Result.Success<int, Error>(1);
        });

        var second = Task.Run(async () =>
        {
            task2Started.SetResult();
            await task1Started.Task; // Wait for task1 to have started
            return Result.Success<string, Error>("two");
        });

        var result = await first.Join(second);

        await Assert.That(result.IsSuccess).IsTrue();
    }

    [Test]
    public async Task Join_three_successes_returns_tuple()
    {
        var result = await SuccessAsync<int, Error>(1)
            .Join(SuccessAsync<string, Error>("two"), SuccessAsync<bool, Error>(true));

        await Assert.That(result.IsSuccess).IsTrue();
        var (v1, v2, v3) = result.GetValueOrThrow();
        await Assert.That(v1).IsEqualTo(1);
        await Assert.That(v2).IsEqualTo("two");
        await Assert.That(v3).IsTrue();
    }

    [Test]
    public async Task Join_three_any_failure_returns_failure()
    {
        var result = await SuccessAsync<int, Error>(1)
            .Join(
                FailureAsync<string, Error>(new ValidationError { Message = "err2" }),
                SuccessAsync<bool, Error>(true));

        await Assert.That(result.IsFailure).IsTrue();
    }

    [Test]
    public async Task Join_four_successes_returns_tuple()
    {
        var result = await SuccessAsync<int, Error>(1)
            .Join(
                SuccessAsync<string, Error>("two"),
                SuccessAsync<bool, Error>(true),
                SuccessAsync<double, Error>(4.0));

        await Assert.That(result.IsSuccess).IsTrue();
        var (v1, v2, v3, v4) = result.GetValueOrThrow();
        await Assert.That(v1).IsEqualTo(1);
        await Assert.That(v4).IsEqualTo(4.0);
    }

    [Test]
    public async Task Join_four_any_failure_returns_failure()
    {
        var result = await SuccessAsync<int, Error>(1)
            .Join(
                SuccessAsync<string, Error>("two"),
                FailureAsync<bool, Error>(new ValidationError { Message = "err3" }),
                SuccessAsync<double, Error>(4.0));

        await Assert.That(result.IsFailure).IsTrue();
    }

    [Test]
    public async Task Join_five_successes_returns_tuple()
    {
        var result = await SuccessAsync<int, Error>(1)
            .Join(
                SuccessAsync<string, Error>("two"),
                SuccessAsync<bool, Error>(true),
                SuccessAsync<double, Error>(4.0),
                SuccessAsync<char, Error>('e'));

        await Assert.That(result.IsSuccess).IsTrue();
        var (v1, v2, v3, v4, v5) = result.GetValueOrThrow();
        await Assert.That(v1).IsEqualTo(1);
        await Assert.That(v5).IsEqualTo('e');
    }

    [Test]
    public async Task Join_five_any_failure_returns_failure()
    {
        var result = await FailureAsync<int, Error>(new ValidationError { Message = "err1" })
            .Join(
                SuccessAsync<string, Error>("two"),
                SuccessAsync<bool, Error>(true),
                SuccessAsync<double, Error>(4.0),
                SuccessAsync<char, Error>('e'));

        await Assert.That(result.IsFailure).IsTrue();
    }

    [Test]
    public async Task Join_six_successes_returns_tuple()
    {
        var result = await SuccessAsync<int, Error>(1)
            .Join(
                SuccessAsync<string, Error>("two"),
                SuccessAsync<bool, Error>(true),
                SuccessAsync<double, Error>(4.0),
                SuccessAsync<char, Error>('e'),
                SuccessAsync<long, Error>(6L));

        await Assert.That(result.IsSuccess).IsTrue();
        var (v1, v2, v3, v4, v5, v6) = result.GetValueOrThrow();
        await Assert.That(v1).IsEqualTo(1);
        await Assert.That(v6).IsEqualTo(6L);
    }

    [Test]
    public async Task Join_six_any_failure_returns_failure()
    {
        var result = await SuccessAsync<int, Error>(1)
            .Join(
                SuccessAsync<string, Error>("two"),
                SuccessAsync<bool, Error>(true),
                SuccessAsync<double, Error>(4.0),
                SuccessAsync<char, Error>('e'),
                FailureAsync<long, Error>(new ValidationError { Message = "err6" }));

        await Assert.That(result.IsFailure).IsTrue();
    }

    [Test]
    public async Task Join_seven_successes_returns_tuple()
    {
        var result = await SuccessAsync<int, Error>(1)
            .Join(
                SuccessAsync<string, Error>("two"),
                SuccessAsync<bool, Error>(true),
                SuccessAsync<double, Error>(4.0),
                SuccessAsync<char, Error>('e'),
                SuccessAsync<long, Error>(6L),
                SuccessAsync<float, Error>(7.0f));

        await Assert.That(result.IsSuccess).IsTrue();
        var (v1, v2, v3, v4, v5, v6, v7) = result.GetValueOrThrow();
        await Assert.That(v1).IsEqualTo(1);
        await Assert.That(v7).IsEqualTo(7.0f);
    }

    [Test]
    public async Task Join_seven_any_failure_returns_failure()
    {
        var result = await SuccessAsync<int, Error>(1)
            .Join(
                SuccessAsync<string, Error>("two"),
                FailureAsync<bool, Error>(new ValidationError { Message = "err3" }),
                SuccessAsync<double, Error>(4.0),
                SuccessAsync<char, Error>('e'),
                SuccessAsync<long, Error>(6L),
                SuccessAsync<float, Error>(7.0f));

        await Assert.That(result.IsFailure).IsTrue();
    }

    [Test]
    public async Task Join_eight_successes_returns_tuple()
    {
        var result = await SuccessAsync<int, Error>(1)
            .Join(
                SuccessAsync<string, Error>("two"),
                SuccessAsync<bool, Error>(true),
                SuccessAsync<double, Error>(4.0),
                SuccessAsync<char, Error>('e'),
                SuccessAsync<long, Error>(6L),
                SuccessAsync<float, Error>(7.0f),
                SuccessAsync<byte, Error>((byte)8));

        await Assert.That(result.IsSuccess).IsTrue();
        var (v1, v2, v3, v4, v5, v6, v7, v8) = result.GetValueOrThrow();
        await Assert.That(v1).IsEqualTo(1);
        await Assert.That(v8).IsEqualTo((byte)8);
    }

    [Test]
    public async Task Join_eight_any_failure_returns_failure()
    {
        var result = await SuccessAsync<int, Error>(1)
            .Join(
                SuccessAsync<string, Error>("two"),
                SuccessAsync<bool, Error>(true),
                FailureAsync<double, Error>(new ValidationError { Message = "err4" }),
                SuccessAsync<char, Error>('e'),
                SuccessAsync<long, Error>(6L),
                SuccessAsync<float, Error>(7.0f),
                SuccessAsync<byte, Error>((byte)8));

        await Assert.That(result.IsFailure).IsTrue();
    }

    [Test]
    public async Task Join_three_runs_tasks_concurrently()
    {
        var task1Started = new TaskCompletionSource();
        var task2Started = new TaskCompletionSource();
        var task3Started = new TaskCompletionSource();

        var first = Task.Run(async () =>
        {
            task1Started.SetResult();
            await task2Started.Task;
            await task3Started.Task;
            return Result.Success<int, Error>(1);
        });

        var second = Task.Run(async () =>
        {
            task2Started.SetResult();
            await task1Started.Task;
            await task3Started.Task;
            return Result.Success<string, Error>("two");
        });

        var third = Task.Run(async () =>
        {
            task3Started.SetResult();
            await task1Started.Task;
            await task2Started.Task;
            return Result.Success<bool, Error>(true);
        });

        var result = await first.Join(second, third);

        await Assert.That(result.IsSuccess).IsTrue();
    }

    [Test]
    public async Task Join_returns_a_failure_without_waiting_for_the_other_tasks_at_every_arity_and_position()
    {
        var pending = new TaskCompletionSource<Result<int, Error>>().Task;
        var failure = new NotFoundError { Message = "missing" };
        var failed = FailureAsync<int, Error>(failure);
        var incomplete = new List<string>();

        for (var position = 0; position < 8; position++)
        {
            var p = position;
            Task<Result<int, Error>> At(int index) => index == p ? failed : pending;
            var joins = new List<(int Arity, Task Task, Func<Error?> Error)>();
            if (p < 2)
            {
                var join = At(0).Join(At(1));
                joins.Add((2, join, () => join.Result.Match<Error?>(_ => null, e => e)));
            }
            if (p < 3)
            {
                var join = At(0).Join(At(1), At(2));
                joins.Add((3, join, () => join.Result.Match<Error?>(_ => null, e => e)));
            }
            if (p < 4)
            {
                var join = At(0).Join(At(1), At(2), At(3));
                joins.Add((4, join, () => join.Result.Match<Error?>(_ => null, e => e)));
            }
            if (p < 5)
            {
                var join = At(0).Join(At(1), At(2), At(3), At(4));
                joins.Add((5, join, () => join.Result.Match<Error?>(_ => null, e => e)));
            }
            if (p < 6)
            {
                var join = At(0).Join(At(1), At(2), At(3), At(4), At(5));
                joins.Add((6, join, () => join.Result.Match<Error?>(_ => null, e => e)));
            }
            if (p < 7)
            {
                var join = At(0).Join(At(1), At(2), At(3), At(4), At(5), At(6));
                joins.Add((7, join, () => join.Result.Match<Error?>(_ => null, e => e)));
            }
            var eight = At(0).Join(At(1), At(2), At(3), At(4), At(5), At(6), At(7));
            joins.Add((8, eight, () => eight.Result.Match<Error?>(_ => null, e => e)));

            incomplete.AddRange(joins
                .Where(join => !join.Task.IsCompletedSuccessfully || !ReferenceEquals(join.Error(), failure))
                .Select(join => $"arity {join.Arity}, failure at {p + 1}"));
        }

        await Assert.That(incomplete).IsEmpty();
    }

    [Test]
    public async Task Join_returns_the_failure_that_completes_first_rather_than_the_first_argument()
    {
        var first = new TaskCompletionSource<Result<int, Error>>();
        var second = new TaskCompletionSource<Result<string, Error>>();
        var third = new TaskCompletionSource<Result<bool, Error>>();
        var joined = first.Task.Join(second.Task, third.Task);

        third.SetResult(Result.Failure<bool, Error>(new ConflictError { Message = "third" }));
        await Assert.That(joined.IsCompleted).IsTrue();
        first.SetResult(Result.Failure<int, Error>(new NotFoundError { Message = "first" }));

        await Assert.That((await joined).Match(_ => "", e => e.Message)).IsEqualTo("third");
    }

    [Test]
    public async Task Join_returns_the_first_argument_when_several_tasks_had_already_failed()
    {
        var result = await FailureAsync<int, Error>(new NotFoundError { Message = "first" })
            .Join(FailureAsync<string, Error>(new ConflictError { Message = "second" }));

        await Assert.That(result.Match(_ => "", e => e.Message)).IsEqualTo("first");
    }

    [Test]
    public async Task Join_throws_without_waiting_for_the_other_tasks_when_a_task_throws()
    {
        var pending = new TaskCompletionSource<Result<int, Error>>();

        var joined = pending.Task.Join(Task.FromException<Result<string, Error>>(new InvalidOperationException("boom")));

        await Assert.That(joined.IsFaulted).IsTrue();
        await Assert.That(async () => await joined).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Join_returns_the_failure_that_completed_first_when_several_complete_before_it_resumes()
    {
        var first = new TaskCompletionSource<Result<int, Error>>();
        var second = new TaskCompletionSource<Result<string, Error>>();
        var context = new ManualSynchronizationContext();
        var previous = SynchronizationContext.Current;

        // Join captures the context, so it resumes only when the context runs its queue.
        SynchronizationContext.SetSynchronizationContext(context);
        var joined = first.Task.Join(second.Task);
        SynchronizationContext.SetSynchronizationContext(previous);

        second.SetResult(Result.Failure<string, Error>(new ConflictError { Message = "second" }));
        first.SetResult(Result.Failure<int, Error>(new NotFoundError { Message = "first" }));
        context.RunAll();

        await Assert.That(joined.IsCompleted).IsTrue();
        await Assert.That((await joined).Match(_ => "", e => e.Message)).IsEqualTo("second");
    }

    public enum EarlyExit { Failure, Exception, Cancellation }

    [Test]
    [NotInParallel]
    [Arguments(EarlyExit.Failure, false)]
    [Arguments(EarlyExit.Failure, true)]
    [Arguments(EarlyExit.Exception, false)]
    [Arguments(EarlyExit.Exception, true)]
    [Arguments(EarlyExit.Cancellation, false)]
    [Arguments(EarlyExit.Cancellation, true)]
    public Task Join_observes_the_fault_of_a_task_it_did_not_wait_for(EarlyExit exit, bool alreadyFaulted) =>
        AssertNoUnobservedFaults(marker => JoinThenFaultTheOtherTaskAsync(exit, alreadyFaulted, marker));

    [Test]
    [NotInParallel]
    public Task Parallel_operations_observe_later_faults_after_an_early_return_or_a_synchronous_throw() =>
        AssertNoUnobservedFaults(FaultAfterEarlyExitAsync);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task FaultAfterEarlyExitAsync(string marker)
    {
        var joinSibling = new TaskCompletionSource<Option<string>>();
        var sequenceSibling = new TaskCompletionSource<Result<int, Error>>();
        var traversalSibling = new TaskCompletionSource<Option<int>>();
        var enumerated = new TaskCompletionSource<Result<int, Error>>();

        IEnumerable<Task<Result<int, Error>>> ThrowingSource()
        {
            yield return enumerated.Task;
            throw new FormatException();
        }

        var join = Task.FromResult(Option.None<int>()).Join(joinSibling.Task);
        var sequence = new[] { sequenceSibling.Task, FailureAsync<int, Error>(new ConflictError { Message = "failed" }) }
            .SequenceParallel();
        await Assert.That(join.IsCompletedSuccessfully).IsTrue();
        await Assert.That(sequence.IsCompletedSuccessfully).IsTrue();
        await Assert.That(async () => await ThrowingSource().SequenceParallel()).Throws<FormatException>();
        await Assert.That(async () => await new[] { 1, 2 }.TraverseParallel(i =>
            i == 1 ? traversalSibling.Task : throw new InvalidOperationException())).Throws<InvalidOperationException>();

        joinSibling.SetException(new Exception(marker));
        sequenceSibling.SetException(new Exception(marker));
        traversalSibling.SetException(new Exception(marker));
        enumerated.SetException(new Exception(marker));
    }

    private static async Task AssertNoUnobservedFaults(Func<string, Task> run)
    {
        var marker = Guid.NewGuid().ToString();
        var unobserved = 0;
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, args) =>
        {
            if (args.Exception.Flatten().InnerExceptions.Any(e => e.Message == marker))
                Interlocked.Increment(ref unobserved);
        };

        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            await run(marker);
            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }

        await Assert.That(unobserved).IsEqualTo(0);
    }

    // A separate method, so that nothing in the test keeps the faulted task reachable for the garbage collector.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task JoinThenFaultTheOtherTaskAsync(EarlyExit exit, bool alreadyFaulted, string marker)
    {
        var early = exit switch
        {
            EarlyExit.Failure => FailureAsync<int, Error>(new ConflictError { Message = "early" }),
            EarlyExit.Exception => Task.FromException<Result<int, Error>>(new InvalidOperationException("early")),
            _ => Task.FromCanceled<Result<int, Error>>(new CancellationToken(canceled: true)),
        };
        var other = new TaskCompletionSource<Result<string, Error>>();
        if (alreadyFaulted)
            other.SetException(new InvalidOperationException(marker));

        try
        {
            var result = await early.Join(other.Task);
            if (exit != EarlyExit.Failure || result.IsSuccess)
                throw new InvalidOperationException($"Join returned {result} for {exit}");
        }
        catch (Exception ex) when ((exit, ex) is (EarlyExit.Exception, InvalidOperationException { Message: "early" })
                                       or (EarlyExit.Cancellation, OperationCanceledException))
        {
        }

        if (!alreadyFaulted)
            other.SetException(new InvalidOperationException(marker));
    }

    private sealed class ManualSynchronizationContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();

        public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue((d, state));

        public void RunAll()
        {
            while (_queue.TryDequeue(out var item))
                item.Callback(item.State);
        }
    }

    #endregion
}
