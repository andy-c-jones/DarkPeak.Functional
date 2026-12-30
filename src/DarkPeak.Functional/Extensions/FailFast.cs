namespace DarkPeak.Functional.Extensions;

internal static class FailFast
{
    // Join has at most eight heterogeneous tasks. Check the one reported by WhenAny first,
    // then any others already complete in argument order. Never wrap the input tasks.
    internal static async Task<TFailure?> FirstFailureAsync<TFailure>(
        params (Task Task, Func<TFailure?> Failure)[] tasks) where TFailure : class
    {
        var pending = new List<(Task Task, Func<TFailure?> Failure)>(tasks);
        Task? reported = null;
        try
        {
            if (pending.Any(entry => entry.Task is null))
                throw new ArgumentException("The sequence contains a null task.", nameof(tasks));

            while (pending.Count > 0)
            {
                var completed = pending
                    .Where(entry => entry.Task.IsCompleted)
                    .OrderBy(entry => ReferenceEquals(entry.Task, reported) ? 0 : 1)
                    .ToList();

                foreach (var entry in completed)
                {
                    pending.Remove(entry);
                    await entry.Task;
                    if (entry.Failure() is { } failure)
                        return failure;
                }

                if (pending.Count > 0)
                    reported = await Task.WhenAny(pending.Select(entry => entry.Task));
            }

            return null;
        }
        finally
        {
            foreach (var entry in pending)
            {
                if (entry.Task is not null)
                    ObserveFault(entry.Task);
            }
        }
    }

    internal static async Task<TSequence> SequenceAsync<T, TSequence>(
        IEnumerable<Task<T>> tasks, Func<T, TSequence?> failure, Func<IEnumerable<T>, TSequence> sequence)
        where TSequence : class
    {
        ArgumentNullException.ThrowIfNull(tasks);
        var started = new List<Task<T>>();
        var succeeded = false;
        try
        {
            // Retain the partial fan-out even if enumeration or a synchronous selector throws.
            foreach (var task in tasks)
            {
                if (task is null)
                    throw new ArgumentException("The sequence contains a null task.", nameof(tasks));
                started.Add(task);
            }

            // Check ready tasks in input order. WhenEach avoids repeated scans for large fan-outs.
            List<Task<T>>? pending = null;
            foreach (var task in started)
            {
                if (!task.IsCompleted)
                    (pending ??= []).Add(task);
                else if (failure(await task) is { } early)
                    return early;
            }

            if (pending is not null)
            {
                await foreach (var task in Task.WhenEach(pending))
                {
                    if (failure(await task) is { } early)
                        return early;
                }
            }

            succeeded = true;
            return sequence(started.Select(task => task.Result));
        }
        finally
        {
            if (!succeeded)
            {
                foreach (var task in started)
                    ObserveFault(task);
            }
        }
    }

    private static void ObserveFault(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }

        _ = task.ContinueWith(
            static faulted => _ = faulted.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
