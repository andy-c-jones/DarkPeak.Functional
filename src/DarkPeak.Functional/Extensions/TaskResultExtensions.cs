namespace DarkPeak.Functional.Extensions;

/// <summary>
/// Extension methods for working with Task&lt;Result&lt;T, TError&gt;&gt; to enable fluent async chaining.
/// </summary>
public static class TaskResultExtensions
{
    /// <summary>
    /// Asynchronously transforms the success value using the specified mapping function.
    /// </summary>
    /// <typeparam name="T">The source success type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <typeparam name="TResult">The result success type.</typeparam>
    /// <param name="task">The task producing a result.</param>
    /// <param name="mapper">The function to apply to the success value.</param>
    /// <returns>A new result with the mapped value, or the original failure.</returns>
    public static async Task<Result<TResult, TError>> Map<T, TError, TResult>(
        this Task<Result<T, TError>> task, Func<T, TResult> mapper) where TError : Error =>
        (await task).Map(mapper);

    /// <summary>
    /// Asynchronously transforms the success value using an async mapping function.
    /// </summary>
    /// <typeparam name="T">The source success type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <typeparam name="TResult">The result success type.</typeparam>
    /// <param name="task">The task producing a result.</param>
    /// <param name="mapper">The async function to apply to the success value.</param>
    /// <returns>A new result with the mapped value, or the original failure.</returns>
    public static async Task<Result<TResult, TError>> MapAsync<T, TError, TResult>(
        this Task<Result<T, TError>> task, Func<T, Task<TResult>> mapper) where TError : Error =>
        await (await task).MapAsync(mapper);

    /// <summary>
    /// Asynchronously transforms the error value using the specified mapping function.
    /// </summary>
    /// <typeparam name="T">The success type.</typeparam>
    /// <typeparam name="TError">The source error type.</typeparam>
    /// <typeparam name="TErrorResult">The result error type.</typeparam>
    /// <param name="task">The task producing a result.</param>
    /// <param name="mapper">The function to apply to the error value.</param>
    /// <returns>A new result with the mapped error, or the original success.</returns>
    public static async Task<Result<T, TErrorResult>> MapError<T, TError, TErrorResult>(
        this Task<Result<T, TError>> task, Func<TError, TErrorResult> mapper)
        where TError : Error where TErrorResult : Error =>
        (await task).MapError(mapper);

    /// <summary>
    /// Asynchronously applies a function that returns a result to the success value.
    /// </summary>
    /// <typeparam name="T">The source success type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <typeparam name="TResult">The result success type.</typeparam>
    /// <param name="task">The task producing a result.</param>
    /// <param name="binder">The function to apply to the success value.</param>
    /// <returns>The result returned by the binder, or the original failure.</returns>
    public static async Task<Result<TResult, TError>> Bind<T, TError, TResult>(
        this Task<Result<T, TError>> task, Func<T, Result<TResult, TError>> binder) where TError : Error =>
        (await task).Bind(binder);

    /// <summary>
    /// Asynchronously applies an async function that returns a result to the success value.
    /// </summary>
    /// <typeparam name="T">The source success type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <typeparam name="TResult">The result success type.</typeparam>
    /// <param name="task">The task producing a result.</param>
    /// <param name="binder">The async function to apply to the success value.</param>
    /// <returns>The result returned by the binder, or the original failure.</returns>
    public static async Task<Result<TResult, TError>> BindAsync<T, TError, TResult>(
        this Task<Result<T, TError>> task, Func<T, Task<Result<TResult, TError>>> binder) where TError : Error =>
        await (await task).BindAsync(binder);

    /// <summary>
    /// Asynchronously pattern matches on the result, returning the output of the appropriate function.
    /// </summary>
    /// <typeparam name="T">The success type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <typeparam name="TResult">The result type.</typeparam>
    /// <param name="task">The task producing a result.</param>
    /// <param name="success">The function to invoke on success.</param>
    /// <param name="failure">The function to invoke on failure.</param>
    /// <returns>The output of the matched function.</returns>
    public static async Task<TResult> Match<T, TError, TResult>(
        this Task<Result<T, TError>> task, Func<T, TResult> success, Func<TError, TResult> failure) where TError : Error =>
        (await task).Match(success, failure);

    /// <summary>
    /// Asynchronously pattern matches on the result using async handler functions.
    /// </summary>
    /// <typeparam name="T">The success type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <typeparam name="TResult">The result type.</typeparam>
    /// <param name="task">The task producing a result.</param>
    /// <param name="success">The async function to invoke on success.</param>
    /// <param name="failure">The async function to invoke on failure.</param>
    /// <returns>The output of the matched async function.</returns>
    public static async Task<TResult> MatchAsync<T, TError, TResult>(
        this Task<Result<T, TError>> task, Func<T, Task<TResult>> success, Func<TError, Task<TResult>> failure) where TError : Error =>
        await (await task).MatchAsync(success, failure);

    /// <summary>
    /// Asynchronously executes a side-effect action on the success value.
    /// </summary>
    /// <typeparam name="T">The success type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <param name="task">The task producing a result.</param>
    /// <param name="action">The action to execute on the success value.</param>
    /// <returns>The original result, unchanged.</returns>
    public static async Task<Result<T, TError>> Tap<T, TError>(
        this Task<Result<T, TError>> task, Action<T> action) where TError : Error =>
        (await task).Tap(action);

    /// <summary>
    /// Asynchronously executes a side-effect action on the error value.
    /// </summary>
    /// <typeparam name="T">The success type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <param name="task">The task producing a result.</param>
    /// <param name="action">The action to execute on the error value.</param>
    /// <returns>The original result, unchanged.</returns>
    public static async Task<Result<T, TError>> TapError<T, TError>(
        this Task<Result<T, TError>> task, Action<TError> action) where TError : Error =>
        (await task).TapError(action);

    /// <summary>
    /// Asynchronously extracts the success value, or returns the specified default on failure.
    /// </summary>
    /// <typeparam name="T">The success type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <param name="task">The task producing a result.</param>
    /// <param name="defaultValue">The value to return on failure.</param>
    /// <returns>The success value, or <paramref name="defaultValue"/> on failure.</returns>
    public static async Task<T> GetValueOrDefault<T, TError>(
        this Task<Result<T, TError>> task, T defaultValue) where TError : Error =>
        (await task).GetValueOrDefault(defaultValue);

    /// <summary>
    /// Asynchronously extracts the success value, or invokes a factory to produce a default on failure.
    /// </summary>
    /// <typeparam name="T">The success type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <param name="task">The task producing a result.</param>
    /// <param name="defaultFactory">The factory function invoked on failure.</param>
    /// <returns>The success value, or the result of <paramref name="defaultFactory"/> on failure.</returns>
    public static async Task<T> GetValueOrDefault<T, TError>(
        this Task<Result<T, TError>> task, Func<T> defaultFactory) where TError : Error =>
        (await task).GetValueOrDefault(defaultFactory);

    /// <summary>
    /// Asynchronously extracts the success value, or throws <see cref="InvalidOperationException"/> on failure.
    /// </summary>
    /// <typeparam name="T">The success type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <param name="task">The task producing a result.</param>
    /// <returns>The success value.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the result is a failure.</exception>
    public static async Task<T> GetValueOrThrow<T, TError>(
        this Task<Result<T, TError>> task) where TError : Error =>
        (await task).GetValueOrThrow();

    /// <summary>
    /// Asynchronously returns the result if it is a success; otherwise returns the specified alternative.
    /// </summary>
    /// <typeparam name="T">The success type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <param name="task">The task producing a result.</param>
    /// <param name="alternative">The alternative result to return on failure.</param>
    /// <returns>The original result if success; otherwise <paramref name="alternative"/>.</returns>
    public static async Task<Result<T, TError>> OrElse<T, TError>(
        this Task<Result<T, TError>> task, Result<T, TError> alternative) where TError : Error =>
        (await task).OrElse(alternative);

    /// <summary>
    /// Asynchronously returns the result if it is a success; otherwise invokes a factory to produce an alternative.
    /// </summary>
    /// <typeparam name="T">The success type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <param name="task">The task producing a result.</param>
    /// <param name="alternativeFactory">The factory function invoked on failure.</param>
    /// <returns>The original result if success; otherwise the result of <paramref name="alternativeFactory"/>.</returns>
    public static async Task<Result<T, TError>> OrElse<T, TError>(
        this Task<Result<T, TError>> task, Func<Result<T, TError>> alternativeFactory) where TError : Error =>
        (await task).OrElse(alternativeFactory);

    /// <summary>
    /// Asynchronously combines two independent Result-producing tasks into a tuple.
    /// Both tasks run concurrently. Fails fast: see the remarks.
    /// </summary>
    /// <remarks>
    /// Returns as soon as a task completes with a failure, and throws as soon as a task throws or is canceled, without
    /// waiting for the other tasks. Tasks that have already completed when <c>Join</c> is called are checked in argument
    /// order; after that, the first to complete wins, and any others that complete before <c>Join</c> resumes follow it
    /// in argument order. The other tasks keep running, because <c>Join</c> has no cancellation token to stop them.
    /// <c>Join</c> observes an exception they throw later, so it does not raise
    /// <see cref="TaskScheduler.UnobservedTaskException"/>, but it does not report it. If they should stop, pass a token
    /// to the operations you start and cancel it when the join fails.
    /// </remarks>
    public static async Task<Result<(T1, T2), TError>> Join<T1, T2, TError>(
        this Task<Result<T1, TError>> first, Task<Result<T2, TError>> second) where TError : Error
    {
        return await FirstFailureAsync(Watch(first), Watch(second)) is { } error
            ? Result.Failure<(T1, T2), TError>(error)
            : first.Result.Join(second.Result);
    }

    /// <summary>
    /// Asynchronously combines three independent Result-producing tasks into a tuple.
    /// All tasks run concurrently. Fails fast: see the remarks.
    /// </summary>
    /// <remarks>
    /// Returns as soon as a task completes with a failure, and throws as soon as a task throws or is canceled, without
    /// waiting for the other tasks. Tasks that have already completed when <c>Join</c> is called are checked in argument
    /// order; after that, the first to complete wins, and any others that complete before <c>Join</c> resumes follow it
    /// in argument order. The other tasks keep running, because <c>Join</c> has no cancellation token to stop them.
    /// <c>Join</c> observes an exception they throw later, so it does not raise
    /// <see cref="TaskScheduler.UnobservedTaskException"/>, but it does not report it. If they should stop, pass a token
    /// to the operations you start and cancel it when the join fails.
    /// </remarks>
    public static async Task<Result<(T1, T2, T3), TError>> Join<T1, T2, T3, TError>(
        this Task<Result<T1, TError>> first, Task<Result<T2, TError>> second,
        Task<Result<T3, TError>> third) where TError : Error
    {
        return await FirstFailureAsync(Watch(first), Watch(second), Watch(third)) is { } error
            ? Result.Failure<(T1, T2, T3), TError>(error)
            : first.Result.Join(second.Result, third.Result);
    }

    /// <summary>
    /// Asynchronously combines four independent Result-producing tasks into a tuple.
    /// All tasks run concurrently. Fails fast: see the remarks.
    /// </summary>
    /// <remarks>
    /// Returns as soon as a task completes with a failure, and throws as soon as a task throws or is canceled, without
    /// waiting for the other tasks. Tasks that have already completed when <c>Join</c> is called are checked in argument
    /// order; after that, the first to complete wins, and any others that complete before <c>Join</c> resumes follow it
    /// in argument order. The other tasks keep running, because <c>Join</c> has no cancellation token to stop them.
    /// <c>Join</c> observes an exception they throw later, so it does not raise
    /// <see cref="TaskScheduler.UnobservedTaskException"/>, but it does not report it. If they should stop, pass a token
    /// to the operations you start and cancel it when the join fails.
    /// </remarks>
    public static async Task<Result<(T1, T2, T3, T4), TError>> Join<T1, T2, T3, T4, TError>(
        this Task<Result<T1, TError>> first, Task<Result<T2, TError>> second,
        Task<Result<T3, TError>> third, Task<Result<T4, TError>> fourth) where TError : Error
    {
        return await FirstFailureAsync(Watch(first), Watch(second), Watch(third), Watch(fourth)) is { } error
            ? Result.Failure<(T1, T2, T3, T4), TError>(error)
            : first.Result.Join(second.Result, third.Result, fourth.Result);
    }

    /// <summary>
    /// Asynchronously combines five independent Result-producing tasks into a tuple.
    /// All tasks run concurrently. Fails fast: see the remarks.
    /// </summary>
    /// <remarks>
    /// Returns as soon as a task completes with a failure, and throws as soon as a task throws or is canceled, without
    /// waiting for the other tasks. Tasks that have already completed when <c>Join</c> is called are checked in argument
    /// order; after that, the first to complete wins, and any others that complete before <c>Join</c> resumes follow it
    /// in argument order. The other tasks keep running, because <c>Join</c> has no cancellation token to stop them.
    /// <c>Join</c> observes an exception they throw later, so it does not raise
    /// <see cref="TaskScheduler.UnobservedTaskException"/>, but it does not report it. If they should stop, pass a token
    /// to the operations you start and cancel it when the join fails.
    /// </remarks>
    public static async Task<Result<(T1, T2, T3, T4, T5), TError>> Join<T1, T2, T3, T4, T5, TError>(
        this Task<Result<T1, TError>> first, Task<Result<T2, TError>> second,
        Task<Result<T3, TError>> third, Task<Result<T4, TError>> fourth,
        Task<Result<T5, TError>> fifth) where TError : Error
    {
        return await FirstFailureAsync(Watch(first), Watch(second), Watch(third), Watch(fourth), Watch(fifth)) is { } error
            ? Result.Failure<(T1, T2, T3, T4, T5), TError>(error)
            : first.Result.Join(second.Result, third.Result, fourth.Result, fifth.Result);
    }

    /// <summary>
    /// Asynchronously combines six independent Result-producing tasks into a tuple.
    /// All tasks run concurrently. Fails fast: see the remarks.
    /// </summary>
    /// <remarks>
    /// Returns as soon as a task completes with a failure, and throws as soon as a task throws or is canceled, without
    /// waiting for the other tasks. Tasks that have already completed when <c>Join</c> is called are checked in argument
    /// order; after that, the first to complete wins, and any others that complete before <c>Join</c> resumes follow it
    /// in argument order. The other tasks keep running, because <c>Join</c> has no cancellation token to stop them.
    /// <c>Join</c> observes an exception they throw later, so it does not raise
    /// <see cref="TaskScheduler.UnobservedTaskException"/>, but it does not report it. If they should stop, pass a token
    /// to the operations you start and cancel it when the join fails.
    /// </remarks>
    public static async Task<Result<(T1, T2, T3, T4, T5, T6), TError>> Join<T1, T2, T3, T4, T5, T6, TError>(
        this Task<Result<T1, TError>> first, Task<Result<T2, TError>> second,
        Task<Result<T3, TError>> third, Task<Result<T4, TError>> fourth,
        Task<Result<T5, TError>> fifth, Task<Result<T6, TError>> sixth) where TError : Error
    {
        return await FirstFailureAsync(Watch(first), Watch(second), Watch(third), Watch(fourth), Watch(fifth), Watch(sixth)) is { } error
            ? Result.Failure<(T1, T2, T3, T4, T5, T6), TError>(error)
            : first.Result.Join(second.Result, third.Result, fourth.Result, fifth.Result, sixth.Result);
    }

    /// <summary>
    /// Asynchronously combines seven independent Result-producing tasks into a tuple.
    /// All tasks run concurrently. Fails fast: see the remarks.
    /// </summary>
    /// <remarks>
    /// Returns as soon as a task completes with a failure, and throws as soon as a task throws or is canceled, without
    /// waiting for the other tasks. Tasks that have already completed when <c>Join</c> is called are checked in argument
    /// order; after that, the first to complete wins, and any others that complete before <c>Join</c> resumes follow it
    /// in argument order. The other tasks keep running, because <c>Join</c> has no cancellation token to stop them.
    /// <c>Join</c> observes an exception they throw later, so it does not raise
    /// <see cref="TaskScheduler.UnobservedTaskException"/>, but it does not report it. If they should stop, pass a token
    /// to the operations you start and cancel it when the join fails.
    /// </remarks>
    public static async Task<Result<(T1, T2, T3, T4, T5, T6, T7), TError>> Join<T1, T2, T3, T4, T5, T6, T7, TError>(
        this Task<Result<T1, TError>> first, Task<Result<T2, TError>> second,
        Task<Result<T3, TError>> third, Task<Result<T4, TError>> fourth,
        Task<Result<T5, TError>> fifth, Task<Result<T6, TError>> sixth,
        Task<Result<T7, TError>> seventh) where TError : Error
    {
        return await FirstFailureAsync(Watch(first), Watch(second), Watch(third), Watch(fourth), Watch(fifth), Watch(sixth), Watch(seventh)) is { } error
            ? Result.Failure<(T1, T2, T3, T4, T5, T6, T7), TError>(error)
            : first.Result.Join(second.Result, third.Result, fourth.Result, fifth.Result, sixth.Result, seventh.Result);
    }

    /// <summary>
    /// Asynchronously combines eight independent Result-producing tasks into a tuple.
    /// All tasks run concurrently. Fails fast: see the remarks.
    /// </summary>
    /// <remarks>
    /// Returns as soon as a task completes with a failure, and throws as soon as a task throws or is canceled, without
    /// waiting for the other tasks. Tasks that have already completed when <c>Join</c> is called are checked in argument
    /// order; after that, the first to complete wins, and any others that complete before <c>Join</c> resumes follow it
    /// in argument order. The other tasks keep running, because <c>Join</c> has no cancellation token to stop them.
    /// <c>Join</c> observes an exception they throw later, so it does not raise
    /// <see cref="TaskScheduler.UnobservedTaskException"/>, but it does not report it. If they should stop, pass a token
    /// to the operations you start and cancel it when the join fails.
    /// </remarks>
    public static async Task<Result<(T1, T2, T3, T4, T5, T6, T7, T8), TError>> Join<T1, T2, T3, T4, T5, T6, T7, T8, TError>(
        this Task<Result<T1, TError>> first, Task<Result<T2, TError>> second,
        Task<Result<T3, TError>> third, Task<Result<T4, TError>> fourth,
        Task<Result<T5, TError>> fifth, Task<Result<T6, TError>> sixth,
        Task<Result<T7, TError>> seventh, Task<Result<T8, TError>> eighth) where TError : Error
    {
        return await FirstFailureAsync(Watch(first), Watch(second), Watch(third), Watch(fourth), Watch(fifth), Watch(sixth), Watch(seventh), Watch(eighth)) is { } error
            ? Result.Failure<(T1, T2, T3, T4, T5, T6, T7, T8), TError>(error)
            : first.Result.Join(second.Result, third.Result, fourth.Result, fifth.Result, sixth.Result, seventh.Result, eighth.Result);
    }

    // Waits until every task has completed with a success, or until one completes with a failure, throws or is
    // canceled, whichever comes first. The task that Task.WhenAny reports is checked first; tasks that are already
    // complete when Join starts, or that complete before it resumes, are checked in argument order. The tasks are
    // watched directly rather than through wrapper tasks, so Join leaves no faulted task of its own unobserved, and
    // when it returns or throws early it observes the faults of the tasks it has not checked, without awaiting them.
    private static async Task<TError?> FirstFailureAsync<TError>(params (Task Task, Func<TError?> Failure)[] watched)
        where TError : Error
    {
        var pending = new List<(Task Task, Func<TError?> Failure)>(watched);
        Task? reported = null;
        while (pending.Count > 0)
        {
            var completed = pending
                .Where(entry => entry.Task.IsCompleted)
                .OrderBy(entry => ReferenceEquals(entry.Task, reported) ? 0 : 1)
                .ToList();

            foreach (var entry in completed)
            {
                pending.Remove(entry);
                if (!entry.Task.IsCompletedSuccessfully)
                {
                    ObserveFaults(pending);
                    await entry.Task;
                }

                if (entry.Failure() is { } error)
                {
                    ObserveFaults(pending);
                    return error;
                }
            }

            if (pending.Count > 0)
                reported = await Task.WhenAny(pending.Select(entry => entry.Task));
        }

        return null;
    }

    // Reading Exception marks a faulted task as observed. The continuation only runs if the task faults.
    private static void ObserveFaults<TError>(List<(Task Task, Func<TError?> Failure)> entries)
        where TError : Error
    {
        foreach (var (task, _) in entries)
        {
            _ = task.ContinueWith(
                static faulted => _ = faulted.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private static (Task Task, Func<TError?> Failure) Watch<T, TError>(Task<Result<T, TError>> task)
        where TError : Error =>
        (task, () => task.Result is Failure<T, TError>(var error) ? error : null);
}
