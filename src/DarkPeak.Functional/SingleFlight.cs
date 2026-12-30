using System.Collections.Concurrent;

namespace DarkPeak.Functional;

// Only the active attempt is shared. Remove it before Lazy publishes its outcome so a waiter
// can retry immediately, without an older waiter accidentally removing the new attempt.
internal sealed class SyncSingleFlight<TKey, TResult> where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, Lazy<TResult>> _running = new();

    internal Lazy<TResult> GetOrStart(TKey key, Func<TResult> run, out bool joined)
    {
        var attempt = new Lazy<TResult>(() =>
        {
            try
            {
                return run();
            }
            finally
            {
                _running.TryRemove(key, out _);
            }
        });
        var load = _running.GetOrAdd(key, attempt);
        joined = !ReferenceEquals(load, attempt);
        return load;
    }
}

// Runs at most one computation per key at a time. Calls that arrive while it is running share its task,
// including its exception or cancellation. No lock is held while the computation runs, and its entry is removed
// before the shared task completes, so a call that arrives afterwards starts a new computation (or finds the
// cached value). The leading call receives the original exception.
internal sealed class SingleFlight<TKey, TResult> where TKey : notnull
{
    private readonly Dictionary<TKey, Task<TResult>> _running = new();
    private readonly Lock _lock = new();

    internal Task<TResult> RunAsync(TKey key, Func<TKey, Task<TResult>> run, out bool joined)
    {
        TaskCompletionSource<TResult> leader;
        lock (_lock)
        {
            if (_running.TryGetValue(key, out var running))
            {
                joined = true;
                return running;
            }

            leader = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _running.Add(key, leader.Task);
        }

        joined = false;
        return LeadAsync(key, run, leader);
    }

    private async Task<TResult> LeadAsync(TKey key, Func<TKey, Task<TResult>> run, TaskCompletionSource<TResult> leader)
    {
        try
        {
            var result = await run(key);
            Finish(key);
            leader.SetResult(result);
            return result;
        }
        catch (OperationCanceledException exception)
        {
            // The shared task is canceled with the same token, so every caller sees a canceled task.
            Finish(key);
            leader.SetCanceled(exception.CancellationToken);
            throw;
        }
        catch (Exception exception)
        {
            Finish(key);
            leader.SetException(exception);
            _ = leader.Task.Exception; // Observed here, in case no other call joined.
            throw;
        }
    }

    private void Finish(TKey key)
    {
        lock (_lock)
        {
            _running.Remove(key);
        }
    }
}
