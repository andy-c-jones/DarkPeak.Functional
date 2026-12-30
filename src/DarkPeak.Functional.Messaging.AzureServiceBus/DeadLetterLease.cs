using Azure.Messaging.ServiceBus;

namespace DarkPeak.Functional.Messaging.AzureServiceBus;

/// <summary>The dead letters one call took off a queue: they share a receiver, which is closed when the last of them has been settled or has lapsed.</summary>
internal sealed class DeadLetterGroup(ServiceBusReceiver receiver, string queue, ServiceBusContext context, int leases)
{
    private int _open = leases;

    /// <summary>Gets the receiver that holds the locks.</summary>
    public ServiceBusReceiver Receiver { get; } = receiver;

    /// <summary>Gets the source queue (not the dead-letter sub-queue).</summary>
    public string Queue { get; } = queue;

    /// <summary>Gets the shared context.</summary>
    public ServiceBusContext Context { get; } = context;

    /// <summary>Records that a lease has ended, and closes the receiver after the last one.</summary>
    /// <returns>A task that completes once the receiver is closed, when this was the last lease.</returns>
    public async Task LeaseEndedAsync()
    {
        if (Interlocked.Decrement(ref _open) == 0)
            await Context.CloseAsync(Receiver, Queue);
    }
}

/// <summary>
/// A dead letter taken off the dead-letter sub-queue under a lock, which is renewed (up to <see cref="ServiceBusTransportOptions.MaxLockRenewalDuration"/>)
/// until the lease is removed or released. It settles once: a second call, or a call after the lock lapsed, fails with a <see cref="ConflictError"/>.
/// </summary>
internal sealed class DeadLetterLease : IDeadLetterLease
{
    private const int Open = 0;
    private const int Settling = 1;
    private const int Done = 2;

    private static readonly Result<Unit, Error> Settled = Result.Success<Unit, Error>(Unit.Value);

    private readonly DeadLetterGroup _group;
    private readonly ServiceBusReceivedMessage _message;
    private readonly LockWatch _watch;
    private readonly CancellationTokenSource _stop;
    private readonly Task _watching;
    private volatile bool _lapsed;
    private int _state;

    public DeadLetterLease(DeadLetterGroup group, ServiceBusReceivedMessage message, DateTimeOffset receivedAt)
    {
        _group = group;
        _message = message;
        Message = ServiceBusMessageMapper.ToDeadLettered(message, group.Queue);
        _stop = CancellationTokenSource.CreateLinkedTokenSource(group.Context.Lifetime);
        _watch = new LockWatch
        {
            Context = group.Context,
            Receiver = group.Receiver,
            Message = message,
            Queue = group.Queue,
            MessageId = Message.Delivery.MessageId,
            Attempt = Message.Delivery.DeliveryAttempt,
            ReceivedAt = receivedAt,
            LogLoss = false,
            OnLost = Lapsed,
        };

        _watching = _watch.RunAsync(_stop.Token);
    }

    /// <inheritdoc />
    public DeadLetteredMessage Message { get; }

    /// <inheritdoc />
    public Task<Result<Unit, Error>> RemoveAsync(CancellationToken cancellationToken) => SettleAsync(remove: true, cancellationToken);

    /// <inheritdoc />
    public Task<Result<Unit, Error>> ReleaseAsync(CancellationToken cancellationToken) => SettleAsync(remove: false, cancellationToken);

    private async Task<Result<Unit, Error>> SettleAsync(bool remove, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _state, Settling, Open) != Open)
            return Failure();

        _watch.Settling = true;
        try
        {
            if (remove)
                await _group.Receiver.CompleteMessageAsync(_message, cancellationToken);
            else
                await _group.Receiver.AbandonMessageAsync(_message, null, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Reopen();
            throw;
        }
        catch (Exception exception) when (ServiceBusFailures.IsLockLost(exception))
        {
            _lapsed = true;
            _group.Context.Logger.DeadLetterLeaseLapsed(_group.Queue);
            await EndAsync();
            return Failure();
        }
        catch (Exception exception)
        {
            Reopen();
            return Result.Failure<Unit, Error>(ServiceBusFailures.ToConsumerError(exception, _group.Queue));
        }

        await EndAsync();
        return Settled;
    }

    private void Reopen()
    {
        _watch.Settling = false;
        Volatile.Write(ref _state, Open);
    }

    // The watch calls this when the lock is lost or lapses after the limit: the message is back in the dead-letter queue and the lease is over.
    private void Lapsed()
    {
        if (Interlocked.CompareExchange(ref _state, Done, Open) != Open)
            return;

        _lapsed = true;
        _group.Context.Logger.DeadLetterLeaseLapsed(_group.Queue);
        _ = EndAfterWatchAsync();
    }

    private async Task EndAfterWatchAsync()
    {
        await Task.Yield();
        await EndAsync();
    }

    private async Task EndAsync()
    {
        Volatile.Write(ref _state, Done);
        await _stop.CancelAsync();
        await _watching;
        _stop.Dispose();
        await _group.LeaseEndedAsync();
    }

    private Result<Unit, Error> Failure() => Result.Failure<Unit, Error>(new ConflictError
    {
        Message = _lapsed
            ? "The lease on the dead letter lapsed before it was settled; the message is back in the dead-letter queue."
            : "The dead letter has already been removed or released.",
        Code = _lapsed ? "LEASE_EXPIRED" : "LEASE_SETTLED",
        ConflictingResource = _group.Queue,
    });
}
