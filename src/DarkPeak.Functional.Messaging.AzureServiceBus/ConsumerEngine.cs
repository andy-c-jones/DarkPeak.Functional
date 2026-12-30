using Azure.Messaging.ServiceBus;

namespace DarkPeak.Functional.Messaging.AzureServiceBus;

/// <summary>One message on its way through a consumer: what the delivery needs to be run, renewed and settled.</summary>
internal sealed class DeliveryJob
{
    /// <summary>Gets the receiver that holds the message; it settles it.</summary>
    public required ServiceBusReceiver Receiver { get; init; }

    /// <summary>Gets the received message.</summary>
    public required ServiceBusReceivedMessage Message { get; init; }

    /// <summary>Gets the delivery handed to the processor.</summary>
    public required Delivery Delivery { get; init; }

    /// <summary>Gets when the message reached the pump.</summary>
    public required DateTimeOffset ReceivedAt { get; init; }

    /// <summary>Gets the in-flight set of the pump that started the delivery.</summary>
    public required InFlight Tracker { get; init; }

    /// <summary>Gets what frees the slots the delivery holds; it runs once the delivery has been settled.</summary>
    public required Action Release { get; init; }

    /// <summary>Gets a value indicating whether a <see cref="Redeliver"/> is a handback: on an ordered endpoint it never becomes a copy.</summary>
    public bool Ordered { get; init; }

    /// <summary>Gets a value indicating whether the message has a lock of its own to renew; <c>false</c> for a message of a session.</summary>
    public bool RenewMessageLock { get; init; } = true;

    /// <summary>Gets a token that is cancelled when the session lock is lost, which cancels the delivery and skips its settlement.</summary>
    public CancellationToken SessionLost { get; init; }

    /// <summary>Gets what runs when a handback begins, so that the session pump stops receiving until its deliveries in flight have settled.</summary>
    public Action? OnHandback { get; init; }

    /// <summary>Gets what runs when settling the message shows that the session lock is gone, so that the session is given up at once.</summary>
    public Action? OnLockLost { get; init; }

    /// <summary>
    /// Gets what runs when the message could not be settled for a reason other than a lost lock, so that it is not known whether the broker applied the
    /// settlement. An ordered endpoint gives the session up (after what is in flight has finished), so that no newer message is taken past the unsettled one.
    /// </summary>
    public Action? OnUnsettled { get; init; }
}

/// <summary>
/// The part of a consumer that does not depend on how messages are received: status, pause, resume and stop, the workers, and the life of a
/// delivery (run the processor, keep the lock, settle the disposition). The transport owns the pump; the runtime only ever sees a handle.
/// </summary>
internal abstract class ConsumerEngine : IConsumerHandle
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenSource _force = new();
    private readonly Action<ConsumerEngine>? _onClosed;
    private Task[] _workers = [];
    private ConsumerHandleStatus _status;
    private Task? _drain;

    protected ConsumerEngine(ServiceBusContext context, ConsumeEndpoint endpoint, DeliveryProcessor process, Action<ConsumerEngine>? onClosed)
    {
        Context = context;
        Endpoint = endpoint;
        Process = process;
        _onClosed = onClosed;
        Slots = new SemaphoreSlim(endpoint.MaxConcurrency, endpoint.MaxConcurrency);
        _status = new ConsumerHandleStatus(ConsumerState.Running, context.Time.GetUtcNow());
    }

    /// <inheritdoc />
    public ConsumerHandleStatus Status
    {
        get
        {
            lock (_gate)
                return _status;
        }
    }

    protected ServiceBusContext Context { get; }

    protected ConsumeEndpoint Endpoint { get; }

    protected DeliveryProcessor Process { get; }

    protected PauseGate Gate { get; } = new();

    /// <summary>Gets the slots that bound how many deliveries are in the processor at once.</summary>
    protected SemaphoreSlim Slots { get; }

    protected abstract int WorkerCount { get; }

    /// <summary>Receives and runs deliveries until <paramref name="stop"/> is cancelled, or until the consumer faults.</summary>
    /// <param name="index">The worker's index.</param>
    /// <param name="stop">Cancelled when the consumer stops.</param>
    /// <returns>A task that completes when the worker is done.</returns>
    protected abstract Task RunWorkerAsync(int index, CancellationToken stop);

    /// <summary>Starts the workers.</summary>
    public void Start()
    {
        Context.Logger.ConsumerStarted(
            Endpoint.Name, Endpoint.Queue, Endpoint.Ordered, Endpoint.MaxConcurrency, Math.Min(Endpoint.MaxInFlightPerKey, Endpoint.MaxConcurrency));
        lock (_gate)
            _workers = [.. Enumerable.Range(0, WorkerCount).Select(index => Task.Run(() => SuperviseAsync(index)))];
    }

    /// <inheritdoc />
    public Task PauseAsync(CancellationToken cancellationToken)
    {
        CancellationTokenSource? closing;
        lock (_gate)
        {
            if (_status.State is not (ConsumerState.Running or ConsumerState.Recovering))
                return Task.CompletedTask;

            _status = new ConsumerHandleStatus(ConsumerState.Paused, Context.Time.GetUtcNow(), _status.LastError);
            closing = Gate.Close();
        }

        closing?.Cancel();
        Context.Logger.ConsumerPaused(Endpoint.Name, Endpoint.Queue);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task ResumeAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_status.State is not (ConsumerState.Paused or ConsumerState.Faulted))
                return Task.CompletedTask;

            // The workers of a faulted consumer are still there, parked at the gate, so opening it is all a resume takes.
            _status = new ConsumerHandleStatus(ConsumerState.Running, Context.Time.GetUtcNow(), _status.LastError);
            Gate.Open();
        }

        Context.Logger.ConsumerResumed(Endpoint.Name, Endpoint.Queue);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var drained = BeginStop();
        try
        {
            await drained.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await ForceAsync(drained);
            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(Context.Options.ShutdownGracePeriod, Context.Time);
        try
        {
            await StopAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    protected void MarkRunning()
    {
        lock (_gate)
        {
            if (_status.State != ConsumerState.Recovering)
                return;

            _status = new ConsumerHandleStatus(ConsumerState.Running, Context.Time.GetUtcNow(), _status.LastError);
        }

        Context.Logger.ConsumerRecovered(Endpoint.Name, Endpoint.Queue);
    }

    protected void MarkRecovering(Error error)
    {
        lock (_gate)
        {
            _status = _status.State switch
            {
                ConsumerState.Running => new ConsumerHandleStatus(ConsumerState.Recovering, Context.Time.GetUtcNow(), error),
                ConsumerState.Recovering => _status with { LastError = error },
                _ => _status,
            };
        }
    }

    protected void Fault(Exception exception)
    {
        CancellationTokenSource? closing;
        lock (_gate)
        {
            if (_status.State is ConsumerState.Stopped or ConsumerState.Faulted)
                return;

            _status = new ConsumerHandleStatus(ConsumerState.Faulted, Context.Time.GetUtcNow(), ServiceBusFailures.ToConsumerError(exception, Endpoint.Queue));

            // A faulted consumer takes no more messages, however many workers it has: they wait at the gate until it is resumed.
            closing = Gate.Close();
        }

        closing?.Cancel();
        Context.Logger.ConsumerFaulted(Endpoint.Name, Endpoint.Queue, ServiceBusFailures.Reason(exception), exception.GetType().Name);
    }

    /// <summary>
    /// Reacts to a failure of the receive loop: back off and try again, or, for a fault only a person can fix, fault the consumer. A faulted consumer closes
    /// the gate, so the worker that carries on waits there until the consumer is resumed or stopped. A fault that began before the consumer was last
    /// resumed is not held against it: the resume stands for a fix, and this failure says nothing about that, so the worker tries again at once and a
    /// failure that is still there faults the consumer afresh.
    /// </summary>
    /// <param name="exception">What was thrown.</param>
    /// <param name="failures">How many failures in a row there have been, this one included.</param>
    /// <param name="epoch">The gate's token when the attempt that failed began; it changes whenever the gate reopens.</param>
    /// <param name="stop">Cancelled when the consumer stops.</param>
    /// <returns>A task that completes when the worker may go on.</returns>
    protected async Task RecoverAsync(Exception exception, int failures, CancellationToken epoch, CancellationToken stop)
    {
        switch (ServiceBusFailures.Classify(exception))
        {
            case ConsumerFailure.Fatal when epoch == Gate.Token:
                Fault(exception);
                break;
            case ConsumerFailure.Fatal:
                Context.Logger.ReceiveFailed(Endpoint.Queue, ServiceBusFailures.Reason(exception), exception.GetType().Name, TimeSpan.Zero);
                break;
            case ConsumerFailure.Contended or ConsumerFailure.SessionLost:
                await Task.Delay(TimeSpan.FromMilliseconds(250), Context.Time, stop);
                break;
            default:
                var delay = Backoff.After(failures);
                MarkRecovering(ServiceBusFailures.ToConsumerError(exception, Endpoint.Queue));
                Context.Logger.ReceiveFailed(Endpoint.Queue, ServiceBusFailures.Reason(exception), exception.GetType().Name, delay);
                await Task.Delay(delay, Context.Time, stop);
                break;
        }
    }

    /// <summary>Starts a delivery. On an ordered endpoint it runs inline up to its first await, so that deliveries enter the processor in the order they were received.</summary>
    /// <param name="job">The delivery.</param>
    /// <param name="inline"><c>true</c> to call the processor on the caller's thread before returning.</param>
    protected void StartDelivery(DeliveryJob job, bool inline)
    {
        job.Tracker.Enter();
        _ = inline ? RunDeliveryAsync(job) : Task.Run(() => RunDeliveryAsync(job));
    }

    /// <summary>Gives received messages back untouched because the consumer stopped taking deliveries after they arrived.</summary>
    /// <param name="receiver">The receiver that holds them.</param>
    /// <param name="messages">The messages.</param>
    /// <returns>A task whose result is <c>false</c> when the broker did not confirm that every message was given back.</returns>
    protected async Task<bool> HandBackAsync(ServiceBusReceiver receiver, IEnumerable<ServiceBusReceivedMessage> messages)
    {
        var allBack = true;
        foreach (var message in messages)
        {
            var id = ServiceBusMessageMapper.LogicalIdOf(message, Endpoint.Queue);
            try
            {
                await receiver.AbandonMessageAsync(message, null, CancellationToken.None);
                Context.Logger.HandedBackUnstarted(id, Endpoint.Queue);
            }
            catch (Exception exception)
            {
                Context.Logger.SettleFailed("abandon", id, Endpoint.Queue, ServiceBusFailures.Reason(exception));
                allBack = false;
            }
        }

        return allBack;
    }

    // A worker ends only when the consumer stops. One that fails in a way nothing can recover from faults the consumer, which closes the gate, and waits
    // there, so a resume only has to open the gate and never has to restart a worker that is still on its way out. The worker always runs at least once,
    // even when the consumer is stopped before it starts, because it is what closes the receiver a consumer was handed.
    private async Task SuperviseAsync(int index)
    {
        var stop = _stop.Token;
        while (true)
        {
            try
            {
                await RunWorkerAsync(index, stop);
                return;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                Fault(exception);
            }

            if (stop.IsCancellationRequested)
                return;

            try
            {
                await Gate.WaitUntilOpenAsync(stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private Task BeginStop()
    {
        lock (_gate)
            return _drain ??= DrainAsync();
    }

    private async Task DrainAsync()
    {
        await _stop.CancelAsync();
        Task[] workers;
        lock (_gate)
            workers = _workers;

        await Task.WhenAll(workers);
        MarkStopped();
    }

    private async Task ForceAsync(Task drained)
    {
        await _force.CancelAsync();
        await Task.WhenAny(drained, Task.Delay(Context.Options.ShutdownGracePeriod, Context.Time));
        if (!drained.IsCompleted)
        {
            Context.Logger.ShutdownTimedOut(Endpoint.Name, Endpoint.Queue, Context.Options.ShutdownGracePeriod);
            MarkStopped();
        }
    }

    private void MarkStopped()
    {
        lock (_gate)
        {
            if (_status.State == ConsumerState.Stopped)
                return;

            _status = new ConsumerHandleStatus(ConsumerState.Stopped, Context.Time.GetUtcNow(), _status.LastError);
        }

        Context.Logger.ConsumerStopped(Endpoint.Name, Endpoint.Queue);
        _onClosed?.Invoke(this);
    }

    private async Task RunDeliveryAsync(DeliveryJob job)
    {
        try
        {
            await ExecuteAsync(job);
        }
        catch (Exception exception)
        {
            // Only a defect gets here; the message stays locked and the broker redelivers it when the lock lapses.
            Context.Logger.HandlingFailed(exception.GetType().Name, job.Delivery.MessageId, Endpoint.Queue);
            job.OnUnsettled?.Invoke();
        }
        finally
        {
            job.Release();
            job.Tracker.Exit();
        }
    }

    private async Task ExecuteAsync(DeliveryJob job)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_force.Token, job.SessionLost);
        using var watchStop = new CancellationTokenSource();
        var watch = new LockWatch
        {
            Context = Context,
            Receiver = job.Receiver,
            Message = job.Message,
            Queue = Endpoint.Queue,
            MessageId = job.Delivery.MessageId,
            Attempt = job.Delivery.DeliveryAttempt,
            ReceivedAt = job.ReceivedAt,
            RenewLock = job.RenewMessageLock,
            OnLost = () => lifetime.Cancel(),
        };

        var watching = watch.RunAsync(watchStop.Token);
        try
        {
            var disposition = await RunProcessorAsync(job, lifetime.Token);
            await SettleAsync(job, watch, disposition, lifetime.Token);
        }
        finally
        {
            await watchStop.CancelAsync();
            await watching;
        }
    }

    private async Task<Disposition?> RunProcessorAsync(DeliveryJob job, CancellationToken token)
    {
        try
        {
            return await Process(job.Delivery, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new Redeliver(null);
        }
        catch (Exception exception)
        {
            // A processor that throws must not lose the message: hand it back, as a transport that never settled it would.
            Context.Logger.ProcessorThrew(exception.GetType().Name, job.Delivery.MessageId, job.Delivery.DeliveryAttempt, Endpoint.Queue);
            return new Redeliver(null);
        }
    }

    private async Task SettleAsync(DeliveryJob job, LockWatch watch, Disposition? disposition, CancellationToken token)
    {
        if (watch.Lost || job.SessionLost.IsCancellationRequested)
        {
            // The broker redelivers it anyway; settling would fail, and a scheduled copy would only make a duplicate of it.
            Context.Logger.SettlementSkipped(job.Delivery.MessageId, Endpoint.Queue);
            return;
        }

        watch.Settling = true;
        switch (disposition)
        {
            case Acknowledge:
                await CompleteAsync(job);
                break;
            case DeadLetter deadLetter:
                await DeadLetterAsync(job, deadLetter);
                break;
            case Redeliver redeliver:
                await RedeliverAsync(job, redeliver.Delay, token);
                break;
            default:
                await AbandonAsync(job);
                break;
        }
    }

    private async Task CompleteAsync(DeliveryJob job)
    {
        try
        {
            await job.Receiver.CompleteMessageAsync(job.Message, CancellationToken.None);
        }
        catch (Exception exception)
        {
            SettleFailed("complete", job, exception);
        }
    }

    private async Task AbandonAsync(DeliveryJob job)
    {
        try
        {
            await job.Receiver.AbandonMessageAsync(job.Message, null, CancellationToken.None);
            Context.Logger.HandedBack(job.Delivery.MessageId, Endpoint.Queue);
        }
        catch (Exception exception)
        {
            SettleFailed("abandon", job, exception);
        }
    }

    private async Task DeadLetterAsync(DeliveryJob job, DeadLetter deadLetter)
    {
        var record = ServiceBusMessageMapper.ToDeadLetterRecord(deadLetter, Endpoint.Queue, Context.Time.GetUtcNow());
        try
        {
            await job.Receiver.DeadLetterMessageAsync(job.Message, record.Properties, record.Reason, record.Description, CancellationToken.None);
        }
        catch (Exception exception)
        {
            Context.Logger.DeadLetterFailed(job.Delivery.MessageId, Endpoint.Queue, ServiceBusFailures.Reason(exception));
            NoteSettlementFailure(job, exception);
        }
    }

    private void SettleFailed(string action, DeliveryJob job, Exception exception)
    {
        Context.Logger.SettleFailed(action, job.Delivery.MessageId, Endpoint.Queue, ServiceBusFailures.Reason(exception));
        NoteSettlementFailure(job, exception);
    }

    // A lock that is gone means the broker has the message back already. Any other failure leaves it unknown whether the broker applied the settlement, and
    // on an ordered endpoint nothing newer may be taken meanwhile: the message may still be locked here, and the next receive would hand out the message
    // after it. The hook runs before the delivery frees its slot, so the pump cannot receive again in between.
    private static void NoteSettlementFailure(DeliveryJob job, Exception exception)
    {
        if (ServiceBusFailures.IsLockLost(exception))
            job.OnLockLost?.Invoke();
        else
            job.OnUnsettled?.Invoke();
    }

    private async Task RedeliverAsync(DeliveryJob job, TimeSpan? delay, CancellationToken token)
    {
        var wait = delay is { } requested && requested > TimeSpan.Zero ? requested : TimeSpan.Zero;
        if (job.Ordered)
        {
            // A handback keeps its place in the session: it is abandoned, never copied behind the messages that follow it.
            job.OnHandback?.Invoke();
            if (wait > TimeSpan.Zero)
                await HoldAsync(wait, token);

            await AbandonAsync(job);
            return;
        }

        if (wait == TimeSpan.Zero)
            await AbandonAsync(job);
        else
            await ScheduleCopyAsync(job, wait);
    }

    private async Task HoldAsync(TimeSpan wait, CancellationToken token)
    {
        try
        {
            await Task.Delay(wait, Context.Time, token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    // The copy is scheduled first and the original completed second: a crash between the two duplicates the message, it never loses it.
    // When the copy cannot be scheduled the original stays locked, and the broker returns it with its delivery count increased when the lock lapses.
    private async Task ScheduleCopyAsync(DeliveryJob job, TimeSpan delay)
    {
        var nextAttempt = job.Delivery.DeliveryAttempt + 1;
        try
        {
            var copy = ServiceBusMessageMapper.ToRetryCopy(job.Message, job.Delivery.MessageId, nextAttempt);
            await Context.SenderFor(Endpoint.Queue).ScheduleMessageAsync(copy, Context.Time.GetUtcNow() + delay, CancellationToken.None);
        }
        catch (Exception exception)
        {
            Context.Logger.RetryNotScheduled(job.Delivery.MessageId, Endpoint.Queue, ServiceBusFailures.Reason(exception));
            return;
        }

        Context.Logger.RetryScheduled(job.Delivery.MessageId, Endpoint.Queue, nextAttempt, delay);
        await CompleteAsync(job);
    }
}
