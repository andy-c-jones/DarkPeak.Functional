using System.ComponentModel;
using System.Diagnostics;

namespace DarkPeak.Functional;

/// <summary>
/// Immutable bulkhead policy built via fluent API.
/// </summary>
/// <remarks>
/// <para>
/// The bulkhead policy limits the number of concurrent operations to prevent resource exhaustion.
/// When the maximum concurrency is reached, new requests are queued up to the configured queue size.
/// If the queue is also full, requests are immediately rejected with <see cref="BulkheadRejectedError"/>.
/// </para>
/// <para>
/// The policy configuration is immutable. Internal state (current concurrency, queue)
/// is managed by a shared <see cref="BulkheadStateTracker"/> allocated when the policy is created.
/// Multiple calls to <see cref="ExecuteAsync{T}(Func{CancellationToken, Task{Result{T, Error}}}, CancellationToken)"/>
/// share this state, making the policy instance safe to reuse across threads.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var bulkhead = Bulkhead.WithMaxConcurrency(10)
///     .WithMaxQueueSize(20)
///     .OnRejected(() => logger.LogWarning("Request rejected - bulkhead full"));
///
/// var result = await bulkhead.ExecuteAsync(
///     async ct => await httpClient.GetResultAsync&lt;Data&gt;("/api/data", cancellationToken: ct));
/// </code>
/// </example>
public sealed record BulkheadPolicy : IAttemptPolicy<Error>
{
    internal int MaxConcurrency { get; init; } = 10;
    internal int MaxQueueSize { get; init; } = 0;
    internal Action<BulkheadRejectedError>? OnRejectedCallback { get; init; }
    internal BulkheadStateTracker StateTracker { get; init; } = new();

    /// <summary>
    /// Sets the maximum queue size for requests waiting for an available slot.
    /// When the queue is full, new requests are immediately rejected.
    /// </summary>
    /// <param name="maxQueueSize">The maximum number of queued requests (must be at least 0).</param>
    public BulkheadPolicy WithMaxQueueSize(int maxQueueSize)
    {
        if (maxQueueSize < 0)
            throw new ArgumentOutOfRangeException(nameof(maxQueueSize), "Must be at least 0.");

        return this with { MaxQueueSize = maxQueueSize };
    }

    /// <summary>
    /// Adds a callback invoked when a request is rejected due to the bulkhead being full,
    /// for logging or observability.
    /// </summary>
    /// <remarks>
    /// Callbacks are additive: calling this method (or the overload that receives the rejection error)
    /// more than once keeps every callback, and they run in the order they were added.
    /// If a callback throws, callbacks added after it are not invoked.
    /// </remarks>
    /// <param name="callback">A function to invoke when rejection occurs.</param>
    public BulkheadPolicy OnRejected(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return OnRejected(_ => callback());
    }

    /// <summary>
    /// Adds a callback invoked when a request is rejected due to the bulkhead being full,
    /// for logging or observability. Receives the <see cref="BulkheadRejectedError"/> that is returned to the caller.
    /// </summary>
    /// <remarks>
    /// Callbacks are additive: calling this method (or the parameterless overload)
    /// more than once keeps every callback, and they run in the order they were added.
    /// If a callback throws, callbacks added after it are not invoked.
    /// </remarks>
    /// <param name="callback">A function receiving the rejection error.</param>
    public BulkheadPolicy OnRejected(Action<BulkheadRejectedError> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return this with { OnRejectedCallback = OnRejectedCallback + callback };
    }

    /// <summary>
    /// Executes an async function through the bulkhead.
    /// Returns the function's result if a slot is available (or becomes available within the queue),
    /// or a <see cref="BulkheadRejectedError"/> if the bulkhead is full.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The operation must return <c>Result&lt;T, Error&gt;</c>, because the policy adds its own error.
    /// Widen a narrower error with <c>MapError&lt;Error&gt;(error =&gt; error)</c>.
    /// </para>
    /// <para>
    /// Caller cancellation is not a rejection. A token that is already cancelled, or that is cancelled while
    /// the call waits in the queue, throws <see cref="OperationCanceledException"/> without running the
    /// operation, invoking the rejection callbacks or recording a rejection.
    /// </para>
    /// </remarks>
    /// <param name="func">The async function to execute.</param>
    /// <param name="cancellationToken">Optional cancellation token to cancel the operation externally.</param>
    /// <exception cref="OperationCanceledException">The caller's token was cancelled before a slot was acquired.</exception>
    public async Task<Result<T, Error>> ExecuteAsync<T>(
        Func<CancellationToken, Task<Result<T, Error>>> func,
        CancellationToken cancellationToken = default)
    {
        using var activity = PolicyTelemetry.StartBulkhead();
        cancellationToken.ThrowIfCancellationRequested();

        // Try to acquire a slot
        if (!await StateTracker.TryAcquireAsync(MaxConcurrency, MaxQueueSize, cancellationToken))
            return Reject<T>(activity);

        try
        {
            return PolicyTelemetry.Complete(activity, await func(cancellationToken));
        }
        finally
        {
            StateTracker.Release();
        }
    }

    /// <summary>
    /// Executes an async function that returns a plain value (not wrapped in Result) through the bulkhead.
    /// Returns a Success result if a slot is available,
    /// or a Failure with <see cref="BulkheadRejectedError"/> if the bulkhead is full.
    /// </summary>
    /// <param name="func">The async function to execute.</param>
    /// <param name="cancellationToken">Optional cancellation token to cancel the operation externally.</param>
    public Task<Result<T, Error>> ExecuteAsync<T>(
        Func<CancellationToken, Task<T>> func,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync<T>(async ct => Result.Success<T, Error>(await func(ct)), cancellationToken);

    /// <summary>
    /// Not supported: an operation returning a narrower error type would otherwise be wrapped as a plain value.
    /// </summary>
    [Obsolete(NarrowErrorGuard.Message, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Task<Result<T, Error>> ExecuteAsync<T, TError>(
        Func<CancellationToken, Task<Result<T, TError>>> func,
        CancellationToken cancellationToken = default)
        where TError : Error =>
        throw NarrowErrorGuard.Rejected();

    private Result<T, Error> Reject<T>(Activity? activity)
    {
        var rejection = new BulkheadRejectedError
        {
            Message = "Request rejected. Maximum concurrency and queue size reached.",
            MaxConcurrency = MaxConcurrency,
            MaxQueueSize = MaxQueueSize
        };

        PolicyTelemetry.RecordBulkheadRejection();
        OnRejectedCallback?.Invoke(rejection);
        return PolicyTelemetry.Complete(activity, Result.Failure<T, Error>(rejection));
    }
}

/// <summary>
/// Mutable state tracker for a bulkhead, shared across all executions of a policy instance.
/// Thread safety is ensured via lock.
/// </summary>
internal sealed class BulkheadStateTracker
{
    private readonly Lock _lock = new();
    private int _currentConcurrency;
    private readonly Queue<TaskCompletionSource<bool>> _queue = new();

    internal async Task<bool> TryAcquireAsync(int maxConcurrency, int maxQueueSize, CancellationToken cancellationToken)
    {
        TaskCompletionSource<bool>? tcs = null;

        lock (_lock)
        {
            if (_currentConcurrency < maxConcurrency)
            {
                // Slot available
                _currentConcurrency++;
                return true;
            }

            // Check if we can queue
            if (_queue.Count >= maxQueueSize)
            {
                // Queue is full
                return false;
            }

            // Queue the request
            tcs = new TaskCompletionSource<bool>();
            _queue.Enqueue(tcs);
        }

        // Register cancellation
        using var registration = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));

        try
        {
            return await tcs.Task;
        }
        catch (OperationCanceledException)
        {
            // Remove from queue if still there; the caller's cancellation propagates, it is not a rejection.
            lock (_lock)
            {
                if (_queue.Contains(tcs))
                {
                    var tempQueue = new Queue<TaskCompletionSource<bool>>(_queue.Count);
                    while (_queue.Count > 0)
                    {
                        var item = _queue.Dequeue();
                        if (item != tcs)
                            tempQueue.Enqueue(item);
                    }
                    while (tempQueue.Count > 0)
                        _queue.Enqueue(tempQueue.Dequeue());
                }
            }
            throw;
        }
    }

    internal void Release()
    {
        lock (_lock)
        {
            _currentConcurrency--;

            // Try to dequeue and release a waiting task
            while (_queue.Count > 0)
            {
                var tcs = _queue.Dequeue();
                if (tcs.TrySetResult(true))
                {
                    _currentConcurrency++;
                    return;
                }
                // Task was cancelled, try next one
            }
        }
    }
}

/// <summary>
/// Entry point for building bulkhead policies.
/// </summary>
/// <example>
/// <code>
/// var bulkhead = Bulkhead.WithMaxConcurrency(5)
///     .WithMaxQueueSize(10);
/// </code>
/// </example>
public static class Bulkhead
{
    /// <summary>
    /// Creates a bulkhead policy with the specified maximum number of concurrent operations.
    /// </summary>
    /// <param name="maxConcurrency">The maximum number of concurrent operations (must be at least 1).</param>
    public static BulkheadPolicy WithMaxConcurrency(int maxConcurrency)
    {
        if (maxConcurrency < 1)
            throw new ArgumentOutOfRangeException(nameof(maxConcurrency), "Must be at least 1.");

        return new BulkheadPolicy { MaxConcurrency = maxConcurrency };
    }
}
