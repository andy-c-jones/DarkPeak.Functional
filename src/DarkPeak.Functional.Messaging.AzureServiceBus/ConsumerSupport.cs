using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging.AzureServiceBus;

/// <summary>What consumers, reply channels and dead-letter leases share with the transport that created them.</summary>
internal sealed class ServiceBusContext(
    ServiceBusClient client,
    ServiceBusTransportOptions options,
    TimeProvider time,
    ILogger logger,
    Func<string, ServiceBusSender> senders,
    CancellationToken lifetime)
{
    /// <summary>Gets the client everything is created from.</summary>
    public ServiceBusClient Client { get; } = client;

    /// <summary>Gets the transport's options.</summary>
    public ServiceBusTransportOptions Options { get; } = options;

    /// <summary>Gets the clock timers and timestamps use.</summary>
    public TimeProvider Time { get; } = time;

    /// <summary>Gets the logger.</summary>
    public ILogger Logger { get; } = logger;

    /// <summary>Gets a token that is cancelled when the transport is disposed.</summary>
    public CancellationToken Lifetime { get; } = lifetime;

    /// <summary>Gets the sender of a queue.</summary>
    /// <param name="queue">The queue name.</param>
    /// <returns>The cached sender.</returns>
    public ServiceBusSender SenderFor(string queue) => senders(queue);

    /// <summary>Closes a receiver, ignoring and logging what goes wrong: there is nothing left to do about it.</summary>
    /// <param name="receiver">The receiver, if one was created.</param>
    /// <param name="queue">The queue, for the log.</param>
    /// <returns>A task that completes once the receiver is closed.</returns>
    public async Task CloseAsync(ServiceBusReceiver? receiver, string queue)
    {
        if (receiver is null)
            return;

        try
        {
            await receiver.DisposeAsync();
        }
        catch (Exception exception)
        {
            Logger.LinkCloseFailed(queue, ServiceBusFailures.Reason(exception));
        }
    }
}

/// <summary>Counts the deliveries a pump has started and not yet finished, and lets it wait until there are none.</summary>
internal sealed class InFlight
{
    private readonly Lock _lock = new();
    private int _count;
    private TaskCompletionSource _idle = Completed();

    /// <summary>Gets how many deliveries are in flight.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
                return _count;
        }
    }

    /// <summary>Gets a task that completes when no delivery is in flight.</summary>
    public Task WhenIdle
    {
        get
        {
            lock (_lock)
                return _idle.Task;
        }
    }

    /// <summary>Records the start of a delivery.</summary>
    public void Enter()
    {
        lock (_lock)
        {
            if (_count++ == 0)
                _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>Records the end of a delivery.</summary>
    public void Exit()
    {
        TaskCompletionSource? idle = null;
        lock (_lock)
        {
            if (--_count == 0)
                idle = _idle;
        }

        idle?.TrySetResult();
    }

    private static TaskCompletionSource Completed()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }
}

/// <summary>
/// Lets a consumer be paused without waiting for anything: closing the gate hands out the source that cancels the receive in progress (through
/// <see cref="Token"/>) and makes the pump wait in <see cref="WaitUntilOpenAsync"/> until the gate opens again. The consumer changes its status and the
/// gate together under its own lock, so a gate that is closed always means a consumer that is paused or faulted.
/// </summary>
internal sealed class PauseGate
{
    private readonly Lock _lock = new();
    private CancellationTokenSource _closing = new();
    private TaskCompletionSource _opened = Completed();
    private bool _paused;

    /// <summary>Gets a value indicating whether the gate is closed.</summary>
    public bool IsPaused
    {
        get
        {
            lock (_lock)
                return _paused;
        }
    }

    /// <summary>Gets a token that is cancelled when the gate closes; after it reopens, a new token is handed out.</summary>
    public CancellationToken Token
    {
        get
        {
            lock (_lock)
                return _closing.Token;
        }
    }

    /// <summary>
    /// Closes the gate. Cancelling the returned source interrupts the receive in progress; the caller does that after it has released its own lock,
    /// because cancellation callbacks run on the cancelling thread.
    /// </summary>
    /// <returns>The source to cancel, or <c>null</c> when the gate was closed already.</returns>
    public CancellationTokenSource? Close()
    {
        lock (_lock)
        {
            if (_paused)
                return null;

            _paused = true;
            _opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _closing;
        }
    }

    /// <summary>Opens the gate.</summary>
    public void Open()
    {
        TaskCompletionSource opened;
        lock (_lock)
        {
            if (!_paused)
                return;

            _paused = false;
            _closing = new CancellationTokenSource();
            opened = _opened;
        }

        opened.TrySetResult();
    }

    /// <summary>Waits until the gate is open.</summary>
    /// <param name="cancellationToken">Cancels the wait, when the consumer stops.</param>
    /// <returns>A task that completes when deliveries may flow.</returns>
    public Task WaitUntilOpenAsync(CancellationToken cancellationToken)
    {
        Task opened;
        lock (_lock)
            opened = _opened.Task;

        return opened.IsCompleted ? Task.CompletedTask : opened.WaitAsync(cancellationToken);
    }

    private static TaskCompletionSource Completed()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }
}

/// <summary>The delay before the next attempt after a number of failures in a row.</summary>
internal static class Backoff
{
    /// <summary>Doubles from one second to a ceiling of thirty.</summary>
    /// <param name="failures">The number of failures in a row, 1 for the first.</param>
    /// <returns>How long to wait.</returns>
    public static TimeSpan After(int failures) => TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Clamp(failures - 1, 0, 5)));
}

/// <summary>
/// Keeps the lock on one received message alive and enforces <see cref="ServiceBusTransportOptions.MaxLockRenewalDuration"/>. A message lock is
/// renewed by the receiver that holds it, half its duration apart (less when the lock is long); when the lock is lost, or when the
/// limit is reached and the lock lapses, <see cref="OnLost"/> runs once so that the delivery is cancelled. A message of a session has no lock of its
/// own (the session lock covers it): there the watch only enforces the limit.
/// </summary>
internal sealed class LockWatch
{
    private static readonly TimeSpan RenewalBuffer = TimeSpan.FromSeconds(10);

    /// <summary>The lock duration assumed when the broker does not report one (30 seconds is the Service Bus default).</summary>
    public static readonly TimeSpan FallbackLockDuration = TimeSpan.FromSeconds(30);

    /// <summary>Gets the shared context.</summary>
    public required ServiceBusContext Context { get; init; }

    /// <summary>Gets the receiver that holds the lock.</summary>
    public required ServiceBusReceiver Receiver { get; init; }

    /// <summary>Gets the message.</summary>
    public required ServiceBusReceivedMessage Message { get; init; }

    /// <summary>Gets the queue, for the log.</summary>
    public required string Queue { get; init; }

    /// <summary>Gets the logical message id, for the log.</summary>
    public required string MessageId { get; init; }

    /// <summary>Gets the delivery attempt, for the log.</summary>
    public required int Attempt { get; init; }

    /// <summary>Gets when the message reached the pump; the lock duration and the limit are measured from here.</summary>
    public required DateTimeOffset ReceivedAt { get; init; }

    /// <summary>Gets what to do when the lock is gone (or lapses after the limit): cancel the delivery.</summary>
    public required Action OnLost { get; init; }

    /// <summary>Gets a value indicating whether the message has a lock of its own to renew; <c>false</c> for a message of a session.</summary>
    public bool RenewLock { get; init; } = true;

    /// <summary>Gets a value indicating whether a lost lock is logged here; a dead-letter lease logs its own, clearer line.</summary>
    public bool LogLoss { get; init; } = true;

    /// <summary>Gets or sets a value indicating whether settlement has begun; a renewal that races it fails harmlessly and is ignored.</summary>
    public volatile bool Settling;

    /// <summary>Gets a value indicating whether the lock was found lost (or lapsed after the limit).</summary>
    public volatile bool Lost;

    /// <summary>
    /// Says how often a lock of a given duration is renewed: half its duration apart, and at the latest ten seconds before it lapses.
    /// </summary>
    /// <param name="duration">The lock duration.</param>
    /// <returns>The time between renewals.</returns>
    public static TimeSpan RenewalInterval(TimeSpan duration) =>
        duration - TimeSpan.FromTicks(Math.Min(duration.Ticks / 2, RenewalBuffer.Ticks));

    /// <summary>Runs until <paramref name="stop"/> is cancelled or the lock is lost.</summary>
    /// <param name="stop">Cancelled when the delivery has been settled.</param>
    /// <returns>A task that completes when the watch ends.</returns>
    public async Task RunAsync(CancellationToken stop)
    {
        try
        {
            if (RenewLock)
                await RenewAsync(stop);
            else
                await EnforceLimitAsync(stop);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    // A message of a session is covered by the session lock, which the session's pump renews: only the limit applies, and it cancels the delivery.
    private async Task EnforceLimitAsync(CancellationToken stop)
    {
        var limit = Context.Options.MaxLockRenewalDuration;
        var remaining = ReceivedAt + limit - Context.Time.GetUtcNow();
        if (remaining > TimeSpan.Zero)
            await Task.Delay(remaining, Context.Time, stop);

        if (Settling)
            return;

        Context.Logger.DeliveryTimeLimitReached(MessageId, Queue, limit);
        OnLost();
    }

    private async Task RenewAsync(CancellationToken stop)
    {
        var time = Context.Time;
        var limit = Context.Options.MaxLockRenewalDuration;
        var cap = ReceivedAt + limit;
        var observed = Message.LockedUntil - ReceivedAt;
        var duration = observed > TimeSpan.Zero ? observed : FallbackLockDuration;
        var renewEvery = RenewalInterval(duration);
        var expires = ReceivedAt + duration;
        var nextRenewal = ReceivedAt + renewEvery;

        while (true)
        {
            var wait = nextRenewal - time.GetUtcNow();
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, time, stop);

            var now = time.GetUtcNow();
            if (now >= cap)
                break;

            try
            {
                await Receiver.RenewMessageLockAsync(Message, stop);
                expires = now + duration;
                nextRenewal = now + renewEvery;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                if (Settling)
                    return;

                if (ServiceBusFailures.IsLockLost(exception) || ServiceBusFailures.Classify(exception) == ConsumerFailure.Fatal || now >= expires)
                {
                    Lose();
                    return;
                }

                Context.Logger.LockRenewalFailed(MessageId, Queue, ServiceBusFailures.Reason(exception));
                nextRenewal = now + TimeSpan.FromTicks(Math.Max(TimeSpan.FromSeconds(1).Ticks, renewEvery.Ticks / 4));
            }
        }

        // The limit is reached: stop renewing, and cancel the delivery when the lock lapses.
        Context.Logger.LockRenewalLimitReached(MessageId, Queue, limit);
        var remaining = expires - time.GetUtcNow();
        if (remaining > TimeSpan.Zero)
            await Task.Delay(remaining, time, stop);

        if (!Settling)
            Lose();
    }

    private void Lose()
    {
        Lost = true;
        if (LogLoss)
            Context.Logger.MessageLockLost(MessageId, Attempt, Queue);

        OnLost();
    }
}
